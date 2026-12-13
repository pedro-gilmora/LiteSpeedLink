using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SourceCrafter.DependencyInjection.Generation;
using SourceCrafter.LiteSpeedLink.Generation;
using SourceCrafter.LiteSpeedLink.Helpers;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;

#pragma warning disable CA1050
/// <summary>
/// Generador parcial de LiteSpeedLink.
///
/// <para>
/// Antes era un <c>IIncrementalGenerator</c> propio que volvia a parsear los atributos de
/// registro del contenedor para reconstruir la tabla de servicios. Eso duplicaba las reglas
/// del generador de DI -nombres de miembro, forma del miembro, inlinado, disposability- y
/// quedaba desincronizado en cuanto una de ellas cambiaba. Ahora el generador de DI entrega
/// esa tabla ya resuelta, con los simbolos vivos, y aqui solo queda emitir.
/// </para>
///
/// <para>
/// Se descubre por el nombre del ensamblado, que debe empezar por
/// <c>SourceCrafter.DependencyInjection.Partial</c> (ver <c>AssemblyName</c> en el csproj).
/// Es la base comun de <c>ServiceHostGenerator</c> (ServerGenerator) y <c>ServiceClientGenerator</c>
/// (ClientGenerator, con <c>CLIENT_PARTIAL</c>): el registro de DI desduplica por nombre de tipo, asi que
/// cada ensamblado necesita el suyo.
/// </para>
/// </summary>
public abstract partial class ServiceHandlersGenerator : ServiceProviderPartial
{
    private const string ServiceHostAttr = "SourceCrafter.LiteSpeedLink.ServiceHostAttribute";
    private const string ServiceClientAttr = "SourceCrafter.LiteSpeedLink.ServiceClientAttribute";
    private const string ServiceUnitAttr = "SourceCrafter.LiteSpeedLink.ServiceUnitAttribute<TService>";
    private const string HostedAttr = "SourceCrafter.DependencyInjection.Attributes.HostedAttribute<T>";
    private const string cancelTokenFullTypeName = "global::System.Threading.CancellationToken";

    /// <summary>
    /// Identificador estable de una operación. Debe producir el mismo valor en cliente y host,
    /// independientemente de la máquina, la cultura o el codepage ANSI por defecto.
    /// FNV-1a de 32 bits: viaja en 4 bytes (<c>Framing.OpIdSize</c>); el host comprueba colisiones en compilacion (SCLSL026).
    /// </summary>
    public static long GetServiceId(string input)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;

        foreach (var b in System.Text.Encoding.UTF8.GetBytes(input))
        {
            hash = unchecked((hash ^ b) * prime);
        }

        return unchecked((int)hash);
    }

    // Espejo de Server.MuxMarker (Server/Client): primeros 4 bytes de un stream QUIC multiplexado; ninguna operacion puede usarlo.
    private const long MuxMarker = int.MinValue;

    private static readonly DiagnosticDescriptor OperationIdCollision = new(
        "SCLSL026",
        "Operation id collision",
        "'{0}' and '{1}' hash to the same operation id ({2}): rename one of them",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    static bool Exchange(ref bool value)
    {
        return ((value, _) = (true, value)).Item2;
    }

    internal static readonly DiagnosticDescriptor WriterThrew = new(
        "SCLSL028",
        "LSL partial writer failed",
        "'{0}' threw in {1} for {2}: {3}",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor WriterNotBound = new(
        "SCLSL029",
        "LSL partial writer can't be bound",
        "'{0}' derives from an LSL writer base but can't be constructed or bound: {1}",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    public override void AnalyzeContainer(
        ServiceProviderInfo container,
        PartialContribution contribution,
        CancellationToken cancelToken)
    {
#if DEBUG_SG
        Debugger.Launch();
#endif
        try
        {
            // El contenedor es el propio host o cliente: el atributo se lee de su simbolo, no
            // de un SyntaxProvider aparte. Esto tambien elimina la comprobacion de unicidad
            // (LITSPLNK001): un contenedor no puede declararse dos veces.

#if CLIENT_PARTIAL

            if (TryGetConnectionType(container.ContainerType, ServiceClientAttr, out var clientConnection, out var tls, out var check, out _, out _))
            {
                var isLocal = ResolveLocal(container, ref clientConnection);
                if (clientConnection == 3 && tls == TlsNone)
                    contribution.ReportDiagnostic(Diagnostic.Create(QuicWithoutTls, container.ContainerType.Locations.FirstOrDefault(), container.ContainerType.Name));
                else
                {
                    var aspects = AspectChain.Create(container.GlobalOptions,
                        () => DescribeContainer(container, PartialSide.Client, clientConnection, isLocal, tls, check), contribution);
                    GenerateServiceClient(container, contribution, clientConnection, isLocal, tls, check, aspects, cancelToken);
                }
            }
#else
            if (TryGetConnectionType(container.ContainerType, ServiceHostAttr, out var hostConnection, out var tls, out var check, out var maxAmplification, out var allowUntrustedPeers))
            {
                var isLocal = ResolveLocal(container, ref hostConnection);
                if (hostConnection == 3 && tls == TlsNone)
                    contribution.ReportDiagnostic(Diagnostic.Create(QuicWithoutTls, container.ContainerType.Locations.FirstOrDefault(), container.ContainerType.Name));
                else if (hostConnection == 1 && maxAmplification < 0)
                    contribution.ReportDiagnostic(Diagnostic.Create(InvalidMaxAmplification, container.ContainerType.Locations.FirstOrDefault(), container.ContainerType.Name, maxAmplification));
                else
                {
                    if (!allowUntrustedPeers && AcceptsUnauthenticatedPeers(hostConnection, tls))
                        contribution.ReportDiagnostic(Diagnostic.Create(UnauthenticatedPeers, container.ContainerType.Locations.FirstOrDefault(), container.ContainerType.Name, ConnectionNames[hostConnection]));
                    else if (hostConnection == 2 && tls == TlsDefault)
                        contribution.ReportDiagnostic(Diagnostic.Create(RawTcpHost, container.ContainerType.Locations.FirstOrDefault(), container.ContainerType.Name));

                    GenerateServiceHost(container, contribution, hostConnection, isLocal, tls, check, maxAmplification,
                        AspectChain.Create(container.GlobalOptions,
                            () => DescribeContainer(container, PartialSide.Host, hostConnection, isLocal, tls, check), contribution), cancelToken);
                }
            }
#endif
        }
        catch (Exception e)
        {
            contribution.ReportDiagnostic(
                Diagnostic.Create(new DiagnosticDescriptor(
                    id: "SCLSL000",
                    "An error has ocurred while generating endpoints",
                    "Unexpected exception trying to build the containers",
                    "SourceCrafter.Generation",
                    DiagnosticSeverity.Error,
                    true,
                    e.ToString()), null));
        }
    }

    /// <summary><c>ServiceConnectionType.Local</c>.</summary>
    private const int LocalConnection = 4;

    /// <summary>Transporte efectivo de <c>Local</c> fuera de Windows; no es un valor publico del enum.</summary>
    private const int UdsConnection = 5;

    /// <summary>Ruta del socket UDS de <c>Local</c>; host y cliente la derivan igual del mismo nombre (directorio privado del usuario).</summary>
    private const string LocalUdsPath = "global::SourceCrafter.LiteSpeedLink.LocalSocket.GetPath(name)";

    /// <summary>
    /// <c>[SupportedOSPlatform]</c>/<c>[RequiresPreviewFeatures]</c> del transporte efectivo, emitidos en la clase generada para que el
    /// usuario no tenga que anotar su contenedor.
    /// </summary>
    private static string PlatformAttributes(int connectionType) => connectionType switch
    {
        0 => @"
[global::System.Runtime.Versioning.SupportedOSPlatform(""windows"")]",
        3 => @"
[global::System.Runtime.Versioning.SupportedOSPlatform(""windows"")]
[global::System.Runtime.Versioning.SupportedOSPlatform(""linux"")]
[global::System.Runtime.Versioning.SupportedOSPlatform(""macos"")]
[global::System.Runtime.Versioning.RequiresPreviewFeatures]",
        _ => ""
    };

    /// <summary>
    /// <c>Local</c> se decide aqui, en compilacion: Memory (RpcBuffer) si el destino es Windows, UDS en otro caso.
    /// El destino sale de <c>RuntimeIdentifier</c> o de un <c>TargetFramework</c> con plataforma; si las
    /// opciones globales no lo fijan, del SO donde compila (<see cref="System.Runtime.InteropServices.RuntimeInformation"/>).
    /// </summary>
    private static bool ResolveLocal(ServiceProviderInfo container, ref int connectionType)
    {
        if (connectionType != LocalConnection) return false;

        connectionType = TargetsWindows(container.GlobalOptions) ? 0 : UdsConnection;
        return true;
    }

    internal static bool TargetsWindows(Microsoft.CodeAnalysis.Diagnostics.AnalyzerConfigOptions options)
    {
        if (options.TryGetValue("build_property.RuntimeIdentifier", out var rid) && rid.Length > 0)
            return rid.StartsWith("win", StringComparison.OrdinalIgnoreCase);

        if (options.TryGetValue("build_property.TargetFramework", out var tfm) && tfm.IndexOf('-') >= 0)
            return tfm.Contains("-windows", StringComparison.OrdinalIgnoreCase);

        return System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows);
    }

    private const string JsonSettingAttr = "SourceCrafter.DependencyInjection.MsConfiguration.Metadata.JsonSettingAttribute<T>";
    private const string JsonConfigAttr = "SourceCrafter.DependencyInjection.MsConfiguration.Metadata.JsonConfigurationAttribute";

    /// <summary>
    /// Miembro que MsConfiguration genera en el contenedor para <c>[JsonSetting&lt;RemoteOptions|LocalOptions&gt;]</c>,
    /// o <c>null</c> si no lo emitira (sin setting, sin <c>JsonConfiguration</c> con su <c>configKey</c> o sin
    /// <c>Microsoft.Extensions.Configuration</c>). Nombre con las mismas reglas: <c>nameFormat</c> con <c>key</c> en Pascal.
    /// </summary>
    private static string? EndpointSettings(ServiceProviderInfo container, bool remote) => EndpointSettings(container, remote, out _);

    /// <param name="section">Ruta de la seccion (<c>[JsonSetting&lt;T&gt;("Endpoint")]</c>): el host hospedado la busca tambien en la configuracion de la app.</param>
    private static string? EndpointSettings(ServiceProviderInfo container, bool remote, out string section)
    {
        section = "";

        if (container.Compilation.GetTypeByMetadataName("Microsoft.Extensions.Configuration.IConfiguration") is null) return null;

        var type = container.ContainerType;
        var optionsType = remote ? "SourceCrafter.LiteSpeedLink.RemoteOptions" : "SourceCrafter.LiteSpeedLink.LocalOptions";

        foreach (var attr in type.GetAttributes())
        {
            if (attr.AttributeClass is not { IsGenericType: true } ac
                || ac.ConstructedFrom.ToDisplayString() != JsonSettingAttr
                || ac.TypeArguments[0].ToDisplayString() != optionsType
                || attr.ConstructorArguments is not [{ Value: string { Length: > 0 } path }, _, { Value: var key }, { Value: string nameFormat }, { Value: var configKey }, ..])
                continue;

            var cfgKey = (configKey?.ToString() ?? "").Trim();
            section = path;

            return type.ContainingAssembly.GetAttributes().Concat(type.GetAttributes()).Any(a =>
                    a.AttributeClass?.ToDisplayString() == JsonConfigAttr
                    && a.ConstructorArguments is [{ Value: string { Length: > 0 } }, { Value: var k }, ..]
                    && (k?.ToString() ?? "").Trim() == cfgKey)
                ? nameFormat.Replace("{0}", (key?.ToString() ?? "").Pascalize()).RemoveDuplicates()
                : null;
        }

        return null;
    }

    private static bool TryGetConnectionType(
        INamedTypeSymbol containerType,
        string attributeMetadataName,
        out int connectionType,
        out int tls,
        out int check,
        out int maxAmplification,
        out bool allowUntrustedPeers)
    {
        foreach (var attr in containerType.GetAttributes())
        {
            if (attr.AttributeClass?.ToDisplayString() != attributeMetadataName) continue;

            connectionType = (int?)attr.ConstructorArguments.FirstOrDefault().Value ?? 0;
            (tls, check, maxAmplification, allowUntrustedPeers) = (0, 0, DefaultMaxAmplification, false);

            foreach (var arg in attr.NamedArguments)
            {
                if (arg.Key == "Tls" && arg.Value.Value is int t) tls = t;
                else if (arg.Key == "Check" && arg.Value.Value is int c) check = c;
                else if (arg.Key == "MaxAmplification" && arg.Value.Value is int a) maxAmplification = a;
                else if (arg.Key == "AllowUntrustedPeers" && arg.Value.Value is bool u) allowUntrustedPeers = u;
            }

            return true;
        }

        (connectionType, tls, check, maxAmplification, allowUntrustedPeers) = (0, 0, 0, 0, false);
        return false;
    }

    // Espejo de ServiceHostAttribute.MaxAmplification (Abstractions): el de QUIC antes de validar la direccion (RFC 9000 8.1, RFC 9175 2.4).
    private const int DefaultMaxAmplification = 3;

    private static readonly DiagnosticDescriptor InvalidMaxAmplification = new(
        "SCLSL025",
        "Invalid MaxAmplification",
        "'{0}' has MaxAmplification = {1}: it must be 0 (no limit, trusted networks only) or a positive factor",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    // Espejo de SourceCrafter.LiteSpeedLink.TlsMode/CertificateCheck (Abstractions): el generador no la referencia.
    private const int TlsDefault = 0, TlsNone = 1, TlsServer = 2, TlsMutual = 3, CheckPinned = 0, CheckChain = 1;
    private static readonly string[] TlsModeNames = ["Default", "None", "Server", "Mutual"];
    private static readonly string[] CheckNames = ["Pinned", "Chain", "ChainOrPinned"];
    // Espejo de SourceCrafter.LiteSpeedLink.ClientContinuations (Abstractions); PerRead (1) es el valor por defecto.
    private static readonly string[] ContinuationNames = ["Async", "PerRead", "Inline"];

    /// <summary>
    /// <c>MinTls = TlsVersion.Tls13</c> (1, espejo de Abstractions) en Tcp con TLS: el argumento que lo fija. Tls12 (por defecto) no se emite:
    /// salida intacta. Quic ya es solo TLS 1.3.
    /// </summary>
    private static string? MinTlsArg(INamedTypeSymbol container, string attributeMetadataName, int connectionType, int tls)
        => connectionType == 2 && tls != TlsNone
            && container.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == attributeMetadataName) is { } attr
            && attr.NamedArguments.FirstOrDefault(n => n.Key == "MinTls").Value.Value is 1
            ? "minTls: global::SourceCrafter.LiteSpeedLink.TlsVersion.Tls13"
            : null;

    /// <summary>
    /// Firma del certificado fijada en compilacion: <c>null</c> = sin parametro; <c>"?"</c> = opcional (Tcp por defecto: sin el, sin TLS);
    /// <c>""</c> = obligatorio. Solo cuenta para Tcp (2) y Quic (3).
    /// </summary>
    private static string? CertificateNullability(int connectionType, int tls, int check, bool client)
    {
        if (connectionType is not (2 or 3) || tls == TlsNone) return null;

        // Cliente que solo valida la cadena del host: no presenta certificado ni necesita pin.
        if (client && tls == TlsServer && check == CheckChain) return null;

        return connectionType == 2 && tls == TlsDefault ? "?" : "";
    }

    private static readonly DiagnosticDescriptor QuicWithoutTls = new(
        "SCLSL022",
        "QUIC always uses TLS",
        "'{0}' uses QUIC with Tls = TlsMode.None: QUIC always encrypts, use Server or Mutual",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    private const string MaxMessageSizeAttr = "SourceCrafter.LiteSpeedLink.MaxMessageSizeAttribute";
    private const string BlockingAttr = "SourceCrafter.LiteSpeedLink.BlockingAttribute";

    private static readonly DiagnosticDescriptor RawTcpHost = new(
        "SCLSL024",
        "TCP host may run without TLS",
        "'{0}' is a TCP host with Tls = TlsMode.Default: started without a certificate it accepts raw (unencrypted), unauthenticated connections. Set Tls = TlsMode.Mutual (or Server) to require TLS, or Tls = TlsMode.None to accept raw connections explicitly.",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Warning,
        true);

    // Indices de ServiceConnectionType (Abstractions): Memory, Udp, Tcp, Quic.
    private static readonly string[] ConnectionNames = ["Memory", "Udp", "Tcp", "Quic"];

    /// <summary>
    /// Red sin TLS mutuo garantizado en compilacion: Udp (sin TLS), Tcp salvo <c>Mutual</c> (por defecto va sin TLS si no hay certificado) y Quic con <c>Server</c>
    /// (su <c>Default</c> es mutuo). Memory/Local no salen de la maquina.
    /// </summary>
    private static bool AcceptsUnauthenticatedPeers(int connectionType, int tls) => connectionType switch
    {
        1 => true,
        2 => tls != TlsMutual,
        3 => tls == TlsServer,
        _ => false
    };

    private static readonly DiagnosticDescriptor UnauthenticatedPeers = new(
        "SCLSL027",
        "Network host accepts unauthenticated peers",
        "'{0}' is a {1} host that accepts peers without mutual TLS, and their bytes are deserialized with MemoryPack, which is only safe for trusted data. Set Tls = TlsMode.Mutual (Tcp/Quic), or AllowUntrustedPeers = true if every peer that can reach it is trusted (private network, local tests).",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    // Espejo de Framing.MaxMessageSize (Core): tope del protocolo menos corrId y opId.
    private const int MaxMessageSizeLimit = 16 * 1024 * 1024 - 4 - 4;

    private static readonly DiagnosticDescriptor InvalidMaxMessageSize = new(
        "SCLSL023",
        "Invalid MaxMessageSize",
        "[MaxMessageSize({0})] on '{1}' must be between 1 and {2} bytes (the protocol limit)",
        "SourceCrafter.LiteSpeedLink",
        DiagnosticSeverity.Error,
        true);

    /// <summary><c>[MaxMessageSize]</c> de las operaciones de <paramref name="contract"/>, con su id; los invalidos dan SCLSL023.</summary>
    private static void CollectMaxMessageSizes(INamedTypeSymbol contract, List<(long Id, int Size)> sizes, PartialContribution contribution)
    {
        foreach (var member in contract.GetMembers())
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } method) continue;

            foreach (var attr in method.GetAttributes())
            {
                if (attr.AttributeClass?.ToDisplayString() != MaxMessageSizeAttr || attr.ConstructorArguments is not [{ Value: int bytes }]) continue;

                if (bytes is > 0 and <= MaxMessageSizeLimit) sizes.Add((GetServiceId(method.GlobalNamespaced), bytes));
                else contribution.ReportDiagnostic(Diagnostic.Create(InvalidMaxMessageSize,
                    attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? method.Locations.FirstOrDefault(), bytes, method.Name, MaxMessageSizeLimit));
            }
        }
    }

    /// <summary>Cuerpo de <c>__MaxMessageSize(long id)</c>: el limite por defecto o un switch con los de <c>[MaxMessageSize]</c>, en compilacion.</summary>
    private static string MaxMessageSizeBody(List<(long Id, int Size)> sizes)
    {
        const string Default = "global::SourceCrafter.LiteSpeedLink.Framing.DefaultMaxMessageSize";

        if (sizes.Count == 0) return Default;

        var body = new System.Text.StringBuilder("id switch { ");
        foreach (var (id, size) in sizes) body.Append(id).Append(" => ").Append(size).Append(", ");
        return body.Append("_ => ").Append(Default).Append(" }").ToString();
    }

    /// <summary>
    /// Indexa los servicios por <c>(lifetime, tipo expuesto, clave)</c>, que es como los
    /// referencian los parametros anotados de un metodo de servicio.
    /// </summary>
    private static Dictionary<(PartialLifetime, string, string), ServiceInfo> IndexServices(
        ServiceProviderInfo container)
    {
        Dictionary<(PartialLifetime, string, string), ServiceInfo> map = [];

        foreach (var service in container.Services)
        {
            map[(service.Lifetime, service.ExportTypeFullName, service.Key)] = service;
        }

        return map;
    }

    /// <summary>Descriptor del contenedor para los escritores de los parciales LSL (transporte ya resuelto si era <c>Local</c>).</summary>
    private static ContainerDescriptor DescribeContainer(ServiceProviderInfo container, PartialSide side, int connectionType, bool isLocal, int tls, int check)
    {
        var transport = connectionType switch
        {
            1 => LslTransport.Udp,
            2 => LslTransport.Tcp,
            3 => LslTransport.Quic,
            UdsConnection => LslTransport.Uds,
            _ => LslTransport.Memory
        };

        var services = ImmutableArray.CreateBuilder<ServiceDescriptor>(container.Services.Count);

        foreach (var service in container.Services) services.Add(DescribeService(service));

        return new(side, container.Namespace, container.ClassName, container.ContainerFullTypeName, container.ContainerType, container.Compilation,
            container.GlobalOptions, transport, isLocal, tls, check,
            side is PartialSide.Client ? "global::SourceCrafter.LiteSpeedLink.Client." + transport + "Connection" : null,
            services.MoveToImmutable());
    }

    private static ServiceDescriptor DescribeService(ServiceInfo service) =>
        new(DescribeType(service.ExportTypeFullName, service.ExportType), DescribeType(service.ImplTypeFullName, service.ImplType), service.Key,
            (LslLifetime)(byte)service.Lifetime, (LslAsyncKind)(byte)service.AsyncKind, service.MemberName, service.MemberIsMethodShaped);

    private static TypeDescriptor DescribeType(ITypeSymbol type) => DescribeType(type.GlobalNamespaced, type);

    private static TypeDescriptor DescribeType(string fullName, ITypeSymbol? type) =>
        new(fullName, type, type?.TypeKind ?? TypeKind.Unknown, type?.IsRecord ?? false, type?.IsValueType ?? false,
            type is { NullableAnnotation: NullableAnnotation.Annotated } or INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T });

    /// <summary>Unidad de un contrato; <paramref name="name"/> es el del contrato sin la <c>I</c> inicial.</summary>
    private static UnitDescriptor DescribeUnit(ITypeSymbol contract, ServiceInfo? service, string? propertyName, string? clientClassName)
    {
        var name = contract.Name is ['I', var second, ..] && char.IsUpper(second) ? contract.Name.Substring(1) : contract.Name;

        return new(DescribeType(contract), name, service is null ? null : DescribeService(service), propertyName, clientClassName);
    }

    /// <param name="onWire">Si este lado envia/lee el parametro, con la misma regla que ya aplica su generador.</param>
    private static OperationDescriptor DescribeOperation(in UnitDescriptor unit, IMethodSymbol method, long opId, Func<IParameterSymbol, bool> onWire)
    {
        bool isAwaitable = method.ReturnType.TryGetAsyncType(out var awaitedType, out var awaitedHasRet, out _),
            returnsType = isAwaitable ? awaitedHasRet : !method.ReturnsVoid;

        var parameters = ImmutableArray.CreateBuilder<ParameterDescriptor>(method.Parameters.Length);

        foreach (var p in method.Parameters) parameters.Add(new(p.Name, DescribeType(p.Type), p.RefKind, onWire(p)));

        return new(unit, opId, method.NameOnly, method, parameters.MoveToImmutable(),
            DescribeType(isAwaitable && awaitedHasRet ? awaitedType : method.ReturnType),
            IsStream(method.ReturnType) ? OperationShape.Stream : returnsType ? OperationShape.Unary : OperationShape.Void,
            isAwaitable);
    }
}
