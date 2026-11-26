using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SourceCrafter.LiteSpeedLink.Generation;

// Contrato compartido entre los generadores de LiteSpeedLink y los parciales LSL. Cada lado compila su propia
// copia, asi que estos tipos no cruzan la frontera: solo viajan sus campos (LslCodec), y cada lado los reconstruye.
// Los simbolos de Roslyn solo son validos durante la pasada de generacion.

public enum PartialSide : byte { Host, Client }

public enum LslTransport : byte { Memory, Udp, Tcp, Quic, Uds }

public enum LslLifetime : byte { Singleton, Scoped, Transient }

public enum LslAsyncKind : byte { None, ValueTask, Task }

public enum OperationShape : byte { Unary, Void, Stream }

// Solo se anaden al final: reordenar o quitar valores exige subir ContractVersion (el aspecto cruza como int).
public enum HostAspect { Usings, Start, Dispatch, Members, Scope, RequestRead, BeforeCall, Resolution, Invocation, Response }

// Solo se anaden al final: reordenar o quitar valores exige subir ContractVersion (el aspecto cruza como int).
public enum ClientAspect { Connection, UnitAccessor, ConnectionChoice, CallShape, RequestWriter, ResponseReader }

/// <param name="FullName">Nombre completo, cualificado con <c>global::</c>.</param>
public readonly record struct TypeDescriptor(string FullName, ITypeSymbol? Symbol, TypeKind Kind, bool IsRecord, bool IsValueType, bool IsNullable);

/// <summary>Un registro DI del contenedor (toda la tabla, no solo las unidades).</summary>
/// <param name="MemberName">Miembro del contenedor que lo resuelve, o <c>null</c> si no se expone.</param>
public readonly record struct ServiceDescriptor(
    TypeDescriptor Export,
    TypeDescriptor Implementation,
    string Key,
    LslLifetime Lifetime,
    LslAsyncKind AsyncKind,
    string? MemberName,
    bool MemberIsMethodShaped);

/// <param name="Transport">Transporte efectivo, ya resuelto <c>Local</c>.</param>
/// <param name="ConnectionTypeFullName">Solo cliente: tipo del campo <c>__connection</c>.</param>
public readonly record struct ContainerDescriptor(
    PartialSide Side,
    string? Namespace,
    string ClassName,
    string FullName,
    INamedTypeSymbol Symbol,
    Compilation Compilation,
    AnalyzerConfigOptions GlobalOptions,
    LslTransport Transport,
    bool FromLocal,
    int Tls,
    int Check,
    string? ConnectionTypeFullName,
    ImmutableArray<ServiceDescriptor> Services);

/// <param name="Name">Nombre del contrato sin la <c>I</c> inicial.</param>
/// <param name="Service">Host: el registro de la unidad.</param>
/// <param name="PropertyName">Cliente: propiedad de la unidad.</param>
/// <param name="ClientClassName">Cliente: clase cliente anidada.</param>
public readonly record struct UnitDescriptor(TypeDescriptor Contract, string Name, ServiceDescriptor? Service, string? PropertyName, string? ClientClassName);

/// <param name="OnWire">Si este lado lo envia/lee.</param>
public readonly record struct ParameterDescriptor(string Name, TypeDescriptor Type, RefKind RefKind, bool OnWire);

public readonly record struct OperationDescriptor(
    UnitDescriptor Unit,
    long OpId,
    string MethodName,
    IMethodSymbol Method,
    ImmutableArray<ParameterDescriptor> Parameters,
    TypeDescriptor Return,
    OperationShape Shape,
    bool IsAwaitable);

/// <param name="Self">Acceso al contenedor en ese punto: <c>""</c>, <c>"__host."</c> o <c>"__provider."</c>; nunca el ambito.</param>
/// <param name="Token">Token de cancelacion en ambito, o <c>null</c> si no hay.</param>
/// <param name="Connection">Solo cliente: expresion de la conexion por defecto.</param>
/// <param name="Scope">Host: el ambito de la peticion (<c>"___scope."</c>), o <c>null</c> donde no existe.</param>
public readonly record struct EmissionContext(string Self, bool InLambda, bool CanAwait, bool IsAsyncVariant, string? Token, string? Connection, string? Scope);

/// <summary>
/// Traduccion de los descriptores a filas <c>object?[]</c> que solo contienen tipos BCL y de Roslyn (identidad
/// compartida). Los enums propios viajan como <c>byte</c>; los descriptores anidados, como filas anidadas.
/// </summary>
public static class LslCodec
{
    public static object?[] Encode(in TypeDescriptor t) => [t.FullName, t.Symbol, t.Kind, t.IsRecord, t.IsValueType, t.IsNullable];

    public static TypeDescriptor DecodeTypeDescriptor(object?[] r) =>
        new((string)r[0]!, (ITypeSymbol?)r[1], (TypeKind)r[2]!, (bool)r[3]!, (bool)r[4]!, (bool)r[5]!);

    public static object?[] Encode(in ServiceDescriptor s) =>
        [Encode(s.Export), Encode(s.Implementation), s.Key, (byte)s.Lifetime, (byte)s.AsyncKind, s.MemberName, s.MemberIsMethodShaped];

    public static ServiceDescriptor DecodeServiceDescriptor(object?[] r) =>
        new(DecodeTypeDescriptor((object?[])r[0]!), DecodeTypeDescriptor((object?[])r[1]!), (string)r[2]!,
            (LslLifetime)(byte)r[3]!, (LslAsyncKind)(byte)r[4]!, (string?)r[5], (bool)r[6]!);

    public static object?[] Encode(in ContainerDescriptor c)
    {
        var services = c.Services.IsDefault ? [] : new object?[c.Services.Length];

        for (var i = 0; i < services.Length; i++) services[i] = Encode(c.Services[i]);

        return [(byte)c.Side, c.Namespace, c.ClassName, c.FullName, c.Symbol, c.Compilation, c.GlobalOptions, (byte)c.Transport,
            c.FromLocal, c.Tls, c.Check, c.ConnectionTypeFullName, services];
    }

    public static ContainerDescriptor DecodeContainerDescriptor(object?[] r)
    {
        var rows = (object?[])r[12]!;
        var services = ImmutableArray.CreateBuilder<ServiceDescriptor>(rows.Length);

        foreach (var row in rows) services.Add(DecodeServiceDescriptor((object?[])row!));

        return new((PartialSide)(byte)r[0]!, (string?)r[1], (string)r[2]!, (string)r[3]!, (INamedTypeSymbol)r[4]!, (Compilation)r[5]!,
            (AnalyzerConfigOptions)r[6]!, (LslTransport)(byte)r[7]!, (bool)r[8]!, (int)r[9]!, (int)r[10]!, (string?)r[11],
            services.MoveToImmutable());
    }

    public static object?[] Encode(in UnitDescriptor u) =>
        [Encode(u.Contract), u.Name, u.Service is { } s ? Encode(s) : null, u.PropertyName, u.ClientClassName];

    public static UnitDescriptor DecodeUnitDescriptor(object?[] r) =>
        new(DecodeTypeDescriptor((object?[])r[0]!), (string)r[1]!, r[2] is object?[] s ? DecodeServiceDescriptor(s) : null,
            (string?)r[3], (string?)r[4]);

    public static object?[] Encode(in ParameterDescriptor p) => [p.Name, Encode(p.Type), p.RefKind, p.OnWire];

    public static ParameterDescriptor DecodeParameterDescriptor(object?[] r) =>
        new((string)r[0]!, DecodeTypeDescriptor((object?[])r[1]!), (RefKind)r[2]!, (bool)r[3]!);

    public static object?[] Encode(in OperationDescriptor o)
    {
        var parameters = o.Parameters.IsDefault ? [] : new object?[o.Parameters.Length];

        for (var i = 0; i < parameters.Length; i++) parameters[i] = Encode(o.Parameters[i]);

        return [Encode(o.Unit), o.OpId, o.MethodName, o.Method, parameters, Encode(o.Return), (byte)o.Shape, o.IsAwaitable];
    }

    public static OperationDescriptor DecodeOperationDescriptor(object?[] r)
    {
        var rows = (object?[])r[4]!;
        var parameters = ImmutableArray.CreateBuilder<ParameterDescriptor>(rows.Length);

        foreach (var row in rows) parameters.Add(DecodeParameterDescriptor((object?[])row!));

        return new(DecodeUnitDescriptor((object?[])r[0]!), (long)r[1]!, (string)r[2]!, (IMethodSymbol)r[3]!, parameters.MoveToImmutable(),
            DecodeTypeDescriptor((object?[])r[5]!), (OperationShape)(byte)r[6]!, (bool)r[7]!);
    }

    public static object?[] Encode(in EmissionContext e) => [e.Self, e.InLambda, e.CanAwait, e.IsAsyncVariant, e.Token, e.Connection, e.Scope];

    public static EmissionContext DecodeEmissionContext(object?[] r) =>
        new((string)r[0]!, (bool)r[1]!, (bool)r[2]!, (bool)r[3]!, (string?)r[4], (string?)r[5], (string?)r[6]);
}
