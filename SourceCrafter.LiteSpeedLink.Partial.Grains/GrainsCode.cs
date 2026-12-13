using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// MemoryPack decidido en compilacion, con la misma regla que el raw de LSL (<c>ServiceHandlers.Raw.cs</c>, <c>GetWireKind</c>): los
/// bloques secuenciales son byte a byte iguales a la tupla serializada, asi que lo que escribe el cliente de LSL lo lee el host generado
/// aqui y al reves. Sin reflexion (Native AOT).
/// </summary>
internal static class Wire
{
    public enum Kind : byte { Unmanaged, String, Packable, Value }

    public const string Writer = "global::MemoryPack.MemoryPackWriter";
    public const string WriterPool = "global::MemoryPack.MemoryPackWriterOptionalStatePool";
    public const string Reader = "global::MemoryPack.MemoryPackReader";
    public const string ReaderPool = "global::MemoryPack.MemoryPackReaderOptionalStatePool";
    public const string BufferWriter = "global::System.Buffers.IBufferWriter<byte>";

    public static Kind KindOf(ITypeSymbol t) => t switch
    {
        { SpecialType: SpecialType.System_String } => Kind.String,
        { TypeKind: TypeKind.Enum } => Kind.Unmanaged,
        { SpecialType: >= SpecialType.System_Boolean and <= SpecialType.System_Double } => Kind.Unmanaged,
        // Un [MemoryPackUnion] abstracto o interfaz no implementa IMemoryPackable<T> (WritePackable no compila): su formateador va por
        // WriteValue, con los mismos bytes.
        { IsAbstract: true } => Kind.Value,
        _ => t.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "MemoryPack.MemoryPackableAttribute") ? Kind.Packable : Kind.Value
    };

    /// <summary>
    /// Casos de una union de C# 15 (<c>union E(A, B)</c> o un tipo con <c>[Union]</c>): los constructores publicos de un parametro, en orden de
    /// declaracion. Null si no es una union. Se reconoce por el atributo o por <c>IUnion</c> (con cualquier version de Roslyn).
    /// </summary>
    public static ITypeSymbol[]? UnionCases(ITypeSymbol t)
    {
        if (t is not INamedTypeSymbol named
            || !(named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.UnionAttribute")
                || named.AllInterfaces.Any(i => i.ToDisplayString() == "System.Runtime.CompilerServices.IUnion")))
            return null;

        var cases = named.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 1)
            .Select(c => c.Parameters[0].Type)
            .ToArray();
        return cases.Length is > 0 and <= 256 ? cases : null;
    }

    /// <summary>
    /// Codec de los eventos de un grain (spec 6.9), decidido en compilacion: una union de C# va como <c>[indice de caso][caso]</c> (MemoryPack no
    /// las conoce); cualquier otro tipo, como un argumento.
    /// </summary>
    public static void EventCodec(StringBuilder code, string name, ITypeSymbol type)
    {
        var full = Name(type);
        string write, read;
        if (UnionCases(type) is { } cases)
        {
            var w = new StringBuilder("switch (value.Value)\n            {\n");
            var r = new StringBuilder("__r.ReadUnmanaged<byte>() switch\n            {\n");
            for (var i = 0; i < cases.Length; i++)
            {
                w.Append("                case ").Append(Name(cases[i])).Append(" __u: __w.WriteUnmanaged((byte)").Append(i).Append("); ")
                    .Append(Write(cases[i], "__u")).Append(" break;\n");
                r.Append("                ").Append(i).Append(" => new ").Append(full).Append('(').Append(Read(cases[i])).Append("),\n");
            }

            write = w.Append("                default: throw new global::System.IO.InvalidDataException(\"A grain event union without a case.\");\n            }").ToString();
            read = r.Append("                _ => throw new global::System.IO.InvalidDataException(\"Unknown grain event union case.\")\n            }").ToString();
        }
        else
        {
            write = Write(type, "value");
            read = Read(type);
        }

        code.Append($$"""

            internal readonly struct {{name}}
            {
                public static void Write({{BufferWriter}} writer, {{full}} value)
                {
                    using var __s = {{WriterPool}}.Rent(null);
                    var __w = new {{Writer}}<{{BufferWriter}}>(ref writer, __s);
                    {{write}}
                    __w.Flush();
                }

                public static {{full}} Read(global::System.ReadOnlySpan<byte> source)
                {
                    using var __s = {{ReaderPool}}.Rent(null);
                    var __r = new {{Reader}}(source, __s);
                    return {{read}};
                }
            }

        """);
    }

    public static string Name(ITypeSymbol t) =>
        (t.IsReferenceType ? t.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : t).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public static string Write(ITypeSymbol t, string value) => KindOf(t) switch
    {
        Kind.Unmanaged => "__w.WriteUnmanaged(" + value + ");",
        Kind.String => "__w.WriteString(" + value + ");",
        Kind.Packable => "__w.WritePackable(" + value + ");",
        _ => "__w.WriteValue(" + value + ");"
    };

    public static string Read(ITypeSymbol t) => KindOf(t) switch
    {
        Kind.Unmanaged => "__r.ReadUnmanaged<" + Name(t) + ">()",
        Kind.String => "__r.ReadString()!",
        Kind.Packable => "__r.ReadPackable<" + Name(t) + ">()!",
        _ => "__r.ReadValue<" + Name(t) + ">()!"
    };

    public static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    /// <summary>
    /// <c>IStateCodec</c> del estado de un grain (replicado o persistente): MemoryPack decidido en compilacion, sin reflexion.
    /// </summary>
    public static void StateCodec(StringBuilder code, string name, string state) => code.Append($$"""

            private readonly struct {{name}} : global::SourceCrafter.LiteSpeedLink.Grains.Cluster.IStateCodec<{{state}}>
            {
                public static {{state}} Create() => new();

                public static void Write({{BufferWriter}} writer, {{state}} state)
                {
                    using var __s = {{WriterPool}}.Rent(null);
                    var __w = new {{Writer}}<{{BufferWriter}}>(ref writer, __s);
                    __w.WritePackable(state);
                    __w.Flush();
                }

                public static {{state}} Read(global::System.ReadOnlySpan<byte> source)
                {
                    using var __s = {{ReaderPool}}.Rent(null);
                    var __r = new {{Reader}}(source, __s);
                    return __r.ReadPackable<{{state}}>()!;
                }
            }

        """);

    /// <summary>
    /// <c>IKeyCodec</c> de la clave: sus bytes de MemoryPack, que ademas deciden la particion (hash estable). Host y cliente lo generan
    /// igual desde el mismo contrato.
    /// </summary>
    public static void KeyCodec(StringBuilder code, string name, ITypeSymbol key)
    {
        var type = Name(key);

        code.Append($$"""

                private readonly struct {{name}} : global::SourceCrafter.LiteSpeedLink.Replication.IKeyCodec<{{type}}>
                {
                    public static void Write({{BufferWriter}} writer, {{type}} key)
                    {
                        using var __s = {{WriterPool}}.Rent(null);
                        var __w = new {{Writer}}<{{BufferWriter}}>(ref writer, __s);
                        {{Write(key, "key")}}
                        __w.Flush();
                    }

                    public static {{type}} Read(ref global::System.ReadOnlySpan<byte> source)
                    {
                        using var __s = {{ReaderPool}}.Rent(null);
                        var __r = new {{Reader}}(source, __s);
                        var key = {{Read(key)}};
                        source = source.Slice(__r.Consumed);
                        return key;
                    }
                }

            """);
    }
}
