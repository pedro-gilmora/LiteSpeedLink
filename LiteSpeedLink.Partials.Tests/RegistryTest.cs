using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SourceCrafter.LiteSpeedLink.Generation;

namespace LiteSpeedLink.Partials.Tests;

/// <summary>Descubrimiento de escritores: el mismo parcial cargado dos veces (copia en sombra de Roslyn) corre una sola vez.</summary>
public class RegistryTest
{
    [Fact]
    public void LoadedTwice_RunsOnce()
    {
        // El arnes carga TestA en el contexto por defecto; aqui se carga una copia en otro contexto, como haria Roslyn.
        _ = PartialHarness.Run("");
        var original = PartialHarness.Meta("LslPartial:SourceCrafter.LiteSpeedLink.Partial.TestA");
        var dir = Path.Combine(AppContext.BaseDirectory, "TestPartialACopy");
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, Path.GetFileName(original));
        File.Copy(original, copy, overwrite: true);
        var loaded = new AssemblyLoadContext("TestPartialACopy").LoadFromAssemblyPath(copy);

        Assert.True(AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Count(a => a.GetName().Name == loaded.GetName().Name) >= 2);

        var r = PartialHarness.Run("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;
            using PartialProbe;

            namespace Probe;

            public interface IContract : IServiceUnit
            {
                [MarkA] int Add(int a, int b);
            }

            public sealed class Impl : IContract
            {
                public int Add(int a, int b) => a + b;
            }

            [ServiceHost]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        Assert.True(r.Errors.Count == 0, string.Join("\n", r.Errors));
        Assert.Single(Regex.Matches(r.Host, @"Counters\.Enter\("));
    }

    // Clasificacion aislada: un escritor roto en un parcial cargado contaminaria cada contenedor del proceso.
    [Fact]
    public void Classify_NonPublicWriter_IsFailure()
    {
        Assert.Equal(PartialSide.Host, LslPartialRegistry.Classify(typeof(PublicWriter), out var failure));
        Assert.Null(failure);
        Assert.Equal(PartialSide.Client, LslPartialRegistry.Classify(typeof(NestedPublicWriter), out failure));
        Assert.Null(failure);
        Assert.Null(LslPartialRegistry.Classify(typeof(InternalWriter), out failure));
        Assert.Equal("it isn't public", failure);
        Assert.Null(LslPartialRegistry.Classify(typeof(RegistryTest), out failure));
        Assert.Null(failure);
    }

    [Fact]
    public void Bind_Override_CountsAndNewHiding_Fails()
    {
        Assert.True(WriterBinding.Bind(typeof(OverridingWriter), PartialSide.Host).Overrides((int)HostAspect.BeforeCall));
        Assert.False(WriterBinding.Bind(typeof(OverridingWriter), PartialSide.Host).Overrides((int)HostAspect.Resolution));

        var e = Assert.Throws<InvalidOperationException>(() => WriterBinding.Bind(typeof(HidingWriter), PartialSide.Host));
        Assert.Equal("hides WriteBeforeCall with new instead of override", e.Message);
    }

    [Fact]
    public void TypeLoadFailure_IsReported()
    {
        var missing = Compile("MissingBase", "public class Base;");
        var dependent = Compile("NeedsMissingBase", "public class Derived : Base;", MetadataReference.CreateFromImage(missing));
        var context = new AssemblyLoadContext("NeedsMissingBase", isCollectible: true);

        try
        {
            LslPartialRegistry.LoadableTypes(context.LoadFromStream(new MemoryStream(dependent)), out var failure);

            Assert.Contains("MissingBase", failure);
        }
        finally
        {
            context.Unload();
        }
    }

    private static byte[] Compile(string name, string source, params MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location), .. references], new(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return image.ToArray();
    }

    public sealed class NestedPublicWriter : LslClientWriter;
}

public sealed class PublicWriter : LslHostWriter;

public sealed class OverridingWriter : LslHostWriter
{
    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w) => base.WriteBeforeCall(op, w);
}

// El generador llama al virtual: un metodo 'new' nunca correria.
public sealed class HidingWriter : LslHostWriter
{
    public new void WriteBeforeCall(in OperationDescriptor op, CodeWriter w) { }
}

internal sealed class InternalWriter : LslHostWriter;
