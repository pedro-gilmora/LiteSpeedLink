using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SourceCrafter.DependencyInjection.Generation;
using SourceCrafter.LiteSpeedLink.Generation;
using SourceCrafter.LiteSpeedLink.Helpers;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

public sealed class ServiceHostGenerator : ServiceHandlersGenerator;

public partial class ServiceHandlersGenerator
{
    private const string IServiceUnit = "global::SourceCrafter.LiteSpeedLink.IServiceUnit";

    private static void GenerateServiceHost(
        ServiceProviderInfo container,
        PartialContribution contribution,
        int connectionType,
        bool isLocal,
        int tls,
        int check,
        int maxAmplification,
        AspectChain aspects,
        CancellationToken cancelToken)
    {
        var compilation = container.Compilation;
        var serviceHost = container.ContainerType;
        var model = container.SemanticModel;

        // LoggerFactory (Microsoft.Extensions.Logging), no ILogger: desde .NET 11 las Abstractions vienen en el marco compartido y ILogger
        // existe siempre, pero el codigo emitido crea la factoria y sus filtros.
        bool
            isMsLoggerInstalled = compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.LoggerFactory") != null,
            isMsConsoleLoggerInstalled = compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.ConsoleLoggerExtensions") != null;

        // La disposability efectiva del contenedor la calcula el generador de DI: aqui ya no
        // se deduce servicio a servicio.
        var containerDisposability = container.ContainerDisposability;

        var hostCode = new CodeBuilder();

        var containerLocation = serviceHost.Locations.FirstOrDefault();
        // Aspectos de contenedor: fuera de cualquier metodo (sin token ni await).
        EmissionContext containerContext = new("", false, false, false, null, null, null);

        string nsStr = serviceHost.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : "";

        string? typeName = serviceHost.TypeNameFormat;
        // Firma fijada en compilacion por [ServiceHost(Tls, Check)]: sin parametro, opcional (Tcp por defecto) u obligatorio.
        string? certNullability = CertificateNullability(connectionType, tls, check, client: false);
        string? certParam = certNullability is null
            ? null
            : ",\nglobal::System.Security.Cryptography.X509Certificates.X509Certificate2" + certNullability + " certificate";
        string? minTlsArg = MinTlsArg(serviceHost, ServiceHostAttr, connectionType, tls);
        // Udp: limite de amplificacion fijado en compilacion ([ServiceHost(Udp, MaxAmplification = N)], 3 por defecto; 0 = sin limite).
        string? udpArg = connectionType is 1 ? ", maxAmplification: " + maxAmplification : null;

        var (context, startMethod, returnType, disposableInterface, asyncKeyword, awaitKeyword, asyncSuffix) = connectionType switch
        {
            UdsConnection => ("global::SourceCrafter.LiteSpeedLink.RequestContext",
                  "StartUdsServer",
                  "global::System.Net.Sockets.Socket",
                  "global::System.IDisposable",
                  null,
                  null,
                  null),
            3 => ("global::SourceCrafter.LiteSpeedLink.RequestContext",
                  "StartQuicServerAsync",
                  "global::System.Threading.Tasks.ValueTask<global::System.Net.Quic.QuicListener>",
                  "global::System.IAsyncDisposable",
                  "async ",
                  "await ",
                  "Async"),
            2 => ("global::SourceCrafter.LiteSpeedLink.RequestContext",
                  "StartTcpServer",
                  "global::System.Net.Sockets.TcpListener",
                  "global::System.Disposable",
                  null,
                  null,
                  null),
            1 => ("global::SourceCrafter.LiteSpeedLink.UdpRequestContext",
                  "StartUdpServer",
                  "global::System.Net.Sockets.UdpClient",
                  "global::System.IDisposable",
                  null,
                  null,
                  null),
            _ => ("global::SourceCrafter.LiteSpeedLink.MemoryRequestContext",
                  "StartMemoryServerAsync",
                  "global::System.IDisposable",
                  "global::System.IDisposable",
                  null,
                  null,
                  null),
        };

        var handlerReturnType = "global::SourceCrafter.LiteSpeedLink.ResponseStatus";

        var handlerType = context.Replace("Context", "Handler");

        // WriteUsings: la cabecera (usings, namespace y atributos del tipo), hasta la declaracion de la clase. La directiva
        // #nullable y el salto que la sigue quedan fuera: el texto de un escritor empieza en su propia linea.
        hostCode.Append("#nullable enable annotations");

        if (isMsLoggerInstalled) hostCode.Line(); else hostCode.Blank();

        aspects.Write((int)HostAspect.Usings, hostCode, [], containerContext, code =>
        {
            if (isMsLoggerInstalled)
                code.Line("using global::Microsoft.Extensions.Logging;");

            if (nsStr.Length > 0)
                code.Blank().Line("namespace ").Append(nsStr).Append(';');

            code.Blank().Append(PlatformAttributes(connectionType).TrimStart());
        }, containerLocation);

        hostCode.Line("public partial class ").Append(typeName)
            .Append(connectionType is 2 ? " : global::SourceCrafter.LiteSpeedLink.IHostedLiteSpeedLink" : null).Open();

        if (isMsLoggerInstalled)
        {
            hostCode.Line("static readonly global::Microsoft.Extensions.Logging.ILoggerFactory ___loggerFactory = global::Microsoft.Extensions.Logging.LoggerFactory.Create(static builder =>")
                .Open()
                .Line("builder")
                .Indent()
                .Line(".AddFilter(\"Microsoft\", global::Microsoft.Extensions.Logging.LogLevel.Warning)")
                .Line(".AddFilter(\"System\", global::Microsoft.Extensions.Logging.LogLevel.Warning)")
                .Line(".AddFilter(\"").Append(serviceHost.GlobalNamespaced.Replace("global::", "")).Append("\", global::Microsoft.Extensions.Logging.LogLevel.Debug)");

            if (isMsConsoleLoggerInstalled) hostCode.Line(".AddConsole()");

            hostCode.Append(';').Unindent().Close(");");
        }

        // Local: misma firma (nombre) y misma superficie (IAsyncDisposable) en cualquier destino.
        if (isLocal) returnType = "global::System.IAsyncDisposable";

        var (endpointParam, endpointArg) = isLocal ? ("string name", "name") : connectionType is 0 ? ("string memoryRpcName", "memoryRpcName") : ("int port", "port");

        // WriteStart: los metodos Start (publicos) y __Start.
        hostCode.Blank();

        aspects.Write((int)HostAspect.Start, hostCode, [], containerContext, code =>
        {
            code.Blank().Line("public static ").Append(returnType).Append(" Start").Append(asyncSuffix).Append('(')
                .Indent().Line(endpointParam).Append(certParam).Append(',')
                .Line("global::System.Threading.CancellationToken cancelToken = default) => __Start").Append(asyncSuffix).Append("(new ").Append(typeName).Append("(), ").Append(endpointArg).Append(certParam is null ? null : ", certificate").Append(", cancelToken);")
                .Unindent();

            // Endpoint omitido: el de [JsonSetting<RemoteOptions|LocalOptions>] del contenedor (MsConfiguration).
            if (EndpointSettings(container, connectionType is 1 or 2 or 3) is { } settings)
                code.Blank().Line("public static ").Append(returnType).Append(" Start").Append(asyncSuffix).Append('(').Append(certNullability switch
                    {
                        null => null,
                        "?" => "global::System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = default, ",
                        _ => "global::System.Security.Cryptography.X509Certificates.X509Certificate2 certificate, "
                    }).Append("global::System.Threading.CancellationToken cancelToken = default)")
                    .Open()
                    .Line("var provider = new ").Append(typeName).Append("();")
                    .Line("return __Start").Append(asyncSuffix).Append("(provider, provider.").Append(settings).Append(connectionType is 1 or 2 or 3 ? ".Port" : ".Name").Append(certParam is null ? null : ", certificate").Append(", cancelToken);")
                    .Close();

            code.Blank().Line("private static ").Append(asyncKeyword).Append(returnType).Append(" __Start").Append(asyncSuffix).Append('(')
                .Indent().Line(typeName).Append(" provider,")
                .Line(endpointParam).Append(certParam).Append(',')
                .Line("global::System.Threading.CancellationToken cancelToken)").Unindent()
                .Open();

            // Ciclo de vida de los parciales (PartialOutput.AddStarter/AddStopper): sin ellos, la salida de siempre.
            var (starters, stoppers) = (aspects.Starters, aspects.Stoppers);
            bool lifecycle = starters.Count + stoppers.Count > 0;

            if (lifecycle)
            {
                code.Open("try");

                foreach (var starter in starters)
                    code.Line(awaitKeyword is null ? starter + ".GetAwaiter().GetResult();" : "await " + starter + ".ConfigureAwait(false);");

                code.Blank();
            }

            code.Line("return ").Append(awaitKeyword).Append(isLocal ? "new global::SourceCrafter.LiteSpeedLink.LocalHost(" : null).Append("global::SourceCrafter.LiteSpeedLink.Server.").Append(startMethod).Append('(')
                .Indent().Line(isLocal ? (connectionType is 0 ? "name" : LocalUdsPath) : endpointArg).Append(',')
                .Line(connectionType > 1 ? "new __Handler(provider)" : "provider.HandleRequestsAsync").Append(',');

            string? dispose = containerDisposability switch
            {
                PartialDisposability.AsyncDisposable => "provider.DisposeAsync().GetAwaiter().GetResult()",
                PartialDisposability.Disposable => "provider.Dispose()",
                _ => null
            };

            if (stoppers.Count == 0)
                code.Line(dispose is null ? "() => {}" : "() => " + dispose).Append(',');
            else
            {
                // onFinalize: los de antes de los servicios (inverso), la liberacion del contenedor aunque fallen, y los de despues (inverso).
                code.Line("() =>").Open();

                var before = stoppers.Where(s => s.BeforeServices).Reverse().ToList();
                var after = stoppers.Where(s => !s.BeforeServices).Reverse().ToList();
                bool tail = dispose is not null || after.Count > 0;

                if (before.Count > 0 && tail) code.Open("try");

                foreach (var (stopper, _) in before) code.Line(stopper).Append(".GetAwaiter().GetResult();");

                if (before.Count > 0 && tail) code.Close().Open("finally");

                if (dispose is not null) code.Line(dispose).Append(';');

                foreach (var (stopper, _) in after) code.Line(stopper).Append(".GetAwaiter().GetResult();");

                if (before.Count > 0 && tail) code.Close();

                code.Close(",");
            }

            // Tcp/Quic: TLS fijado en compilacion; Tcp sin TLS (None) no tiene parametro y pasa null.
            if (connectionType is 2 or 3) code.Line(certParam is null ? "null," : "certificate,");

            code.Line("cancelToken");

            if (connectionType is 2 or 3)
                code.Append(", tls: global::SourceCrafter.LiteSpeedLink.TlsMode.").Append(TlsModeNames[tls])
                    .Append(", check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.").Append(CheckNames[check]);

            if (minTlsArg is not null) code.Append(", ").Append(minTlsArg);

            code.Append(udpArg);

            code.Append(')').Append(isLocal ? ")" : null).Append(awaitKeyword != null ? ".ConfigureAwait(false)" : null).Append(';')
                .Unindent();

            if (lifecycle)
            {
                // Arranque fallido: deshace todo (inverso) y relanza; el contenedor no se libera, como sin parciales.
                code.Close().Open("catch");

                for (var i = stoppers.Count - 1; i >= 0; i--)
                    code.Line(awaitKeyword is null ? stoppers[i].Awaitable + ".GetAwaiter().GetResult();" : "await " + stoppers[i].Awaitable + ".ConfigureAwait(false);");

                code.Line("throw;").Close();
            }

            code.Close();
        }, containerLocation);

        if (connectionType > 1)
            hostCode.Blank().Line("private readonly struct __Handler(").Append(typeName).Append(" provider) : global::SourceCrafter.LiteSpeedLink.IRequestHandler")
                .Open()
                .Line("public global::System.Threading.Tasks.ValueTask<global::SourceCrafter.LiteSpeedLink.ResponseStatus> HandleAsync(long id, global::SourceCrafter.LiteSpeedLink.RequestContext ctx, global::System.Threading.CancellationToken token)")
                .Line("=> provider.HandleRequestsAsync(id, ctx, token);", 1)
                .Blank()
                .Line("public int MaxMessageSize(long id) => __MaxMessageSize(id);")
                .Close();

        // TCP: el mismo protocolo sobre conexiones aceptadas por otro servidor (p.ej. Kestrel), cuyos servicios
        // entran al contenedor con [Hosted<T>] (singleton de la app) o [Hosted<T>(Lifetime.Scoped)] (por peticion).
        if (connectionType is 2)
        {
            hostCode.Blank().Line("public global::System.Threading.Tasks.Task ServeAsync(global::System.IO.Pipelines.PipeReader reader, global::System.IO.Pipelines.PipeWriter writer, global::System.Threading.CancellationToken token = default, int partialFrameTimeoutMs = global::SourceCrafter.LiteSpeedLink.Server.PartialFrameTimeoutMs, int minDataRate = global::SourceCrafter.LiteSpeedLink.Server.MinDataRateBytesPerSecond, int dataRateGraceMs = global::SourceCrafter.LiteSpeedLink.Server.DataRateGraceMs, int maxMessageSize = global::SourceCrafter.LiteSpeedLink.Framing.MaxMessageSize, int idleTimeoutMs = global::SourceCrafter.LiteSpeedLink.Server.IdleTimeoutMs)")
                .Line("=> global::SourceCrafter.LiteSpeedLink.Server.ServePipeAsync(reader, writer, new __Handler(this), token, partialFrameTimeoutMs: partialFrameTimeoutMs, minDataRate: minDataRate, dataRateGraceMs: dataRateGraceMs, maxMessageSize: maxMessageSize, idleTimeoutMs: idleTimeoutMs);", 1);

            // Kestrel (UseLiteSpeedLink<THost>) lee el TLS fijado en compilacion de estas constantes.
            hostCode.Blank().Line("static global::SourceCrafter.LiteSpeedLink.TlsMode global::SourceCrafter.LiteSpeedLink.IHostedLiteSpeedLink.Tls => global::SourceCrafter.LiteSpeedLink.TlsMode.").Append(TlsModeNames[tls]).Append(';')
                .Line("static global::SourceCrafter.LiteSpeedLink.CertificateCheck global::SourceCrafter.LiteSpeedLink.IHostedLiteSpeedLink.Check => global::SourceCrafter.LiteSpeedLink.CertificateCheck.").Append(CheckNames[check]).Append(';');

            if (minTlsArg is not null)
                hostCode.Line("static global::SourceCrafter.LiteSpeedLink.TlsVersion global::SourceCrafter.LiteSpeedLink.IHostedLiteSpeedLink.MinTls => global::SourceCrafter.LiteSpeedLink.TlsVersion.Tls13;");
        }

        // Hospedable en cualquier IHost (paquete Hosting): solo si el proyecto lo referencia.
        bool hostable = compilation.GetTypeByMetadataName("SourceCrafter.LiteSpeedLink.IHostedEndpoint`1") is not null;

        // Con [Hosted<T>] lo emite el generador de DI; si el usuario lo declara, tampoco.
        if ((connectionType is 2 || hostable)
            && serviceHost.GetMembers("HostServices").Length == 0
            && !serviceHost.GetAttributes().Any(a => a.AttributeClass?.ConstructedFrom.ToDisplayString() == HostedAttr))
            hostCode.Blank().Line("public global::System.IServiceProvider? HostServices { get; init; }");

        if (hostable)
            AppendHostedEndpoint(hostCode, container, typeName!, connectionType, isLocal, certNullability, awaitKeyword is not null,
                [.. aspects.Stoppers.Where(s => s.BeforeServices).Reverse().Select(s => s.Awaitable)]);

        // Un metodo por operacion: async (pooled) solo si algo de su camino espera (ver EndOperation).
        var pooled = PooledBuilder(true);
        List<(long Id, string Signature, string Name, bool Sync)> operations = [];
        // [MaxMessageSize] por operacion: el servidor lo aplica antes de retener el cuerpo (TCP, UDS, QUIC).
        List<(long Id, int Size)> messageSizes = [];

        int providerTypeId = SymbolEqualityComparer.Default.GetHashCode(serviceHost);

        string
            fullContainerTypeName = serviceHost.GlobalNamespaced,
            nsMeta = serviceHost.ContainingNamespace.MetadataLongName,
            typeMeta = serviceHost.MetadataLongName,
            justTypeMeta = nsMeta.Length > 0 ? typeMeta.Replace(nsMeta, "") : typeMeta,
            hintName = nsStr.Length > 0 ? nsStr + "." + justTypeMeta : justTypeMeta;

        var services = IndexServices(container);

        CodeBuilder policyTypes = new();
        HashSet<string> emittedPolicies = [];

        foreach (var dependency in container.Services)
        {
            //     var attrCls = attr.AttributeClass!;

            //     var attrSyntax = attr.ApplicationSyntaxReference!.GetSyntax();

            //     if (!IsValidServiceAttribute(
            //             compilation.GetSemanticModel(attrSyntax.SyntaxTree),
            //             attr,
            //             null,
            //             out var finalType,
            //             out var implType,
            //             out var iFaceType,
            //             out var lifetime,
            //             out var key,
            //             out var isValid)
            //         || !isValid
            //         || finalType.GlobalNamespaced is not { } fullDependencyTypeName
            //         || Dependencies.GetDependency(compilationId, providerTypeId, $"[{lifetime}|{finalType.GlobalNamespaced}|{key}]", cancelToken) is not { } dependency) {

            //         if(attr.AttributeClass is { Name: "SingletonAttribute" or "ScopedAttribute" or "TransientAttribute" })
            //             hostCode.Append(@"
            // #error Couldn't find registered service for ").Append(attrSyntax).Append(@"

            // "); 
            //         continue; }

            var dependencyIsAsync = dependency.AsyncKind is not PartialAsyncKind.None;

            // El tipo expuesto ya viene resuelto en la propia fila: no hace falta el mapa
            // lateral que antes evitaba retener ISymbol.
            if (dependency.ExportType is not { } exportType) continue;

            // Solo los contratos (IServiceUnit) son operaciones remotas; pipelines y demas dependencias se consumen desde los handlers.
            if (!exportType.AllInterfaces.Any(i => i.GlobalNamespaced == IServiceUnit)) continue;

            if (exportType is INamedTypeSymbol contract) CollectMaxMessageSizes(contract, messageSizes, contribution);

            foreach (var member in exportType.GetMembers())
            {
                if (!(member is IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } method))
                {
                    continue;
                }

                string
                    methodName = method.NameOnly,
                    globalizedMethodName = method.GlobalNamespaced;

                var serviceId = GetServiceId(globalizedMethodName);

                // Descriptor de la operacion para los escritores de parciales LSL: solo se construye si alguno intercepta.
                object?[]? opRow = null;
                object?[] OpRow() => opRow ??= LslCodec.Encode(DescribeOperation(DescribeUnit(exportType, dependency, null, null), method, serviceId,
                    p => p.RefKind != RefKind.Out && p.Type.GlobalNamespaced != cancelTokenFullTypeName
                        && !p.GetAttributes().Any(a => TryResolveAnnotatedParameter(services, a, p, out _))
                        && !(isMsLoggerInstalled && p.Type is INamedTypeSymbol { IsGenericType: true }
                            && p.Type.GlobalNonGenericNamespace == "global::Microsoft.Extensions.Logging.ILogger")));

                var methodLocation = method.Locations.FirstOrDefault();

                IReadOnlyList<string> WriteOp(HostAspect aspect, CodeBuilder target, in EmissionContext ctx, Action<CodeBuilder> lower) =>
                    aspects.Write((int)aspect, target, aspects.Intercepts((int)aspect) ? OpRow() : [], ctx, lower, methodLocation);

                // Aspectos en el cuerpo del manejador: siempre se puede esperar (EndOperation lo vuelve async). Sin ambito hasta crearlo.
                EmissionContext handlerBody = new("", false, true, false, "__token", null, null);



                //System.Console.WriteLine(@""Server received call to: ").Append(globalizedMethodName).Append(@"
    
                //    ServiceId: ").Append(serviceId).Append(@""");

                var opSuffix = serviceId < 0 ? "M" + (-serviceId) : serviceId.ToString();
                var opName = "__" + methodName + "_" + opSuffix;

                hostCode.Blank().Line(pooled);

                int signatureStart = hostCode.Length - pooled.Length;

                hostCode.Line("private async global::System.Threading.Tasks.ValueTask<").Append(handlerReturnType).Append('>');

                int signatureEnd = hostCode.Length;

                hostCode.Append(' ').Append(opName).Append('(').Append(context).Append(" __context, global::System.Threading.CancellationToken __token)").Open();

                var provider = "";
                // Con middlewares la llamada va en una lambda static: los miembros del host se leen de __host (capturado en el estado).
                var self = "";

                bool scoped = dependency.Lifetime is PartialLifetime.Scoped;

                if (scoped && dependency.IsCached) provider = "___scope.";

                // Tras crear el ambito: Resolve lee de el los servicios scoped (Self sigue siendo el contenedor).
                var inScope = handlerBody with { Scope = provider.Length > 0 ? provider : null };

                // WriteScope: la creacion del ambito (en todas las operaciones; vacio si el servicio no es scoped).
                WriteOp(HostAspect.Scope, hostCode, handlerBody, code =>
                {
                    if (!scoped) return;

                    if (containerDisposability is PartialDisposability.AsyncDisposable)
                    {
                        code.Append("await using ");
                    }
                    else if (containerDisposability is PartialDisposability.Disposable)
                    {
                        code.Append("using ");
                    }

                    if (dependency.IsCached)
                        code.Append("var ___scope = CreateScope();").Blank();
                });

                bool isAwaitable = method.ReturnType.TryGetAsyncType(out var awaitedType, out var awaitedHasRet, out _);

                bool
                    hasEmptyParams = method.Parameters.IsDefaultOrEmpty,
                    returnsType = isAwaitable ? awaitedHasRet : !method.ReturnsVoid,
                    useMetadata = returnsType || !hasEmptyParams;

                // Escriben en el builder que reciben: un aspecto interceptado los renderiza en el suyo (profundidad 0).
                Action<CodeBuilder>?
                    invokeParams = null,
                    resultExpression = null,
                    requestDeconstruct = null;

                Action? requestTypes = null;

                int requestParamsCount = 0, outCount = 0;
                List<ITypeSymbol> requestWireTypes = [];
                List<(IParameterSymbol Param, ITypeSymbol Type)> keyRoots = [];

                bool separateParams = false,
                    separateRequestParams = false,
                    separateResponseParams = false,
                    separateRequestTypes = false,
                    cancelTokenIsSet = false;

                var serverPost = GetStages(method.GetReturnTypeAttributes(), true, container, contribution, methodLocation);
                Action? applyPreStages = null;

                // Procesar un stream seria desempaquetar y reempaquetar cada elemento: no se aplica (igual que en el cliente).
                if (serverPost.Count > 0 && IsStream(method.ReturnType))
                {
                    contribution.ReportDiagnostic(Diagnostic.Create(PipelineUnsupported, methodLocation,
                        methodName + ": return processors aren't applied to streamed results (per-item unpack/repack)"));
                    serverPost.Clear();
                }

                if (returnsType)
                {
                    ValidateChain(compilation, awaitedType, serverPost, null, methodName + " server response", contribution, methodLocation);

                    outCount++;
                    resultExpression += code =>
                    {
                        code.Append(serverPost.Count > 0 ? StageVar("___result", serverPost.Count - 1) : "___result");

                        separateResponseParams = true;
                    };
                }

                if (!hasEmptyParams)
                {
                    foreach (var param in method.Parameters)
                    {
                        var paramType = param.Type.GlobalNamespaced;

                        foreach (var paramAttr in param.GetAttributes())
                        {
                            // El lifetime y la clave se leen del atributo; el resto -nombre del
                            // miembro, forma, asincronia- lo pone la tabla que ya resolvio el
                            // generador de DI, que es la unica autoridad sobre esos nombres.
                            if (!TryResolveAnnotatedParameter(services, paramAttr, param, out var paramDependency))
                                continue; //check next attribute

                            invokeParams += code =>
                                {
                                    if (Exchange(ref separateParams)) code.Append(", ");

                                    AppendResolution(code, paramDependency, self);
                                };

                            goto NEXT_PARAM;
                        }

                        switch (param.Type.GlobalNonGenericNamespace)
                        {
                            case "global::Microsoft.Extensions.Logging.ILogger"
                                when isMsLoggerInstalled && param.Type is INamedTypeSymbol { IsGenericType: true, TypeArguments: [{ } genericLogger] }:

                                invokeParams += code =>
                                {
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append("___loggerFactory.CreateLogger<").Append(genericLogger.GlobalNamespaced).Append(">()");
                                };

                                continue;

                            case cancelTokenFullTypeName
                                when !cancelTokenIsSet:

                                cancelTokenIsSet = true;

                                invokeParams += code =>
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append("__token");

                                continue;
                        }

                        requestParamsCount++;

                        var serverPre = GetStages(param.GetAttributes(), true, container, contribution, methodLocation);

                        if (!StagesFit(param, serverPre))
                        {
                            contribution.ReportDiagnostic(Diagnostic.Create(PipelineUnsupported, methodLocation, RefStagesMessage(methodName, param)));
                            serverPre.Clear();
                        }

                        if (param.RefKind != RefKind.Out)
                        {
                            var wireName = serverPre.Count > 0 ? "__w_" + param.Name : param.Name;
                            var wireType = serverPre.Count > 0 ? serverPre[0].In.GlobalNamespaced : paramType;
                            requestWireTypes.Add(serverPre.Count > 0 ? serverPre[0].In : param.Type);
                            keyRoots.Add((param, param.Type));

                            if (serverPre.Count > 0)
                            {
                                ValidateChain(compilation, null, serverPre, param.Type, methodName + "(" + param.Name + ") server request", contribution, methodLocation);

                                applyPreStages += () => ApplyStages(hostCode, wireName, serverPre, true, provider, HostReject(connectionType > 0), param.Name);
                            }

                            //Register params to deconstruct request from deserialization
                            requestDeconstruct += code =>
                                (Exchange(ref separateRequestParams) ? code.Append(", ") : code).Append(wireName);

                            //Register types for request deserialization
                            requestTypes += () =>
                                (Exchange(ref separateRequestTypes) ? hostCode.Append(", ") : hostCode).Append(wireType);
                        }


                        //Register params usage and in/out/ref tuple types
                        switch (param.RefKind)
                        {
                            case RefKind.In:

                                invokeParams += code =>
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append("in ").Append(param.Name);

                                break;

                            case RefKind.Ref or RefKind.RefReadOnly or RefKind.RefReadOnlyParameter:

                                outCount++;

                                invokeParams += code =>
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append("ref ").Append(param.Name);

                                resultExpression += code =>
                                {
                                    (Exchange(ref separateResponseParams)
                                        ? code.Append(", ")
                                        : code)
                                    .Append(param.Name);
                                };

                                break;
                            case RefKind.Out:

                                outCount++;

                                requestParamsCount--;

                                invokeParams += code =>
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append("out var ").Append(param.Name);

                                resultExpression += code =>
                                {
                                    (Exchange(ref separateResponseParams)
                                        ? code.Append(", ")
                                        : code)
                                    .Append(param.Name);
                                };

                                break;
                            default:

                                invokeParams += code =>
                                    (Exchange(ref separateParams) ? code.Append(", ") : code)
                                        .Append(param.Name);

                                break;
                        }
                        ;

                    NEXT_PARAM:;
                    }
                }

                var serverCache = GetCache(method, true, contribution);
                // Sin [CacheKey] la clave son los bytes de la peticion; con el, la clave tipada tras leer los argumentos.
                var serverKey = serverCache is null ? null : GetCacheKey(method, keyRoots, compilation, false, contribution);
                if (serverKey is null) serverCache = null;
                bool typedKey = serverKey is { Explicit: true };
                (string Cache, string KeyBytes, long Op, int DurationMs)? l2 = null;

                if (serverCache is { } sc)
                {
                    var manager = typedKey
                        ? "global::SourceCrafter.LiteSpeedLink.CacheManager<" + serverKey!.Type + ", global::System.ReadOnlyMemory<byte>>"
                        : "global::SourceCrafter.LiteSpeedLink.ServerCacheManager";

                    // Por metodo, creado al primer uso (thread-safe): sin coste de memoria para operaciones nunca llamadas.
                    policyTypes.PrependLine(2, "private ").Append(manager).Append(" __cache").Append(opSuffix).Append(';')
                        .Blank().Line("private ").Append(manager).Append(" __Cache").Append(opSuffix).Append(" =>")
                        .Line("global::System.Threading.LazyInitializer.EnsureInitialized(ref __cache", 1).Append(opSuffix)
                        .Append(", static () => new ").Append(manager).Append('(').Append(sc.DurationMs).Append(", ").Append(sc.Capacity).Append("));");

                    EmitWriter(policyTypes, "__Res" + opSuffix,
                        [serverPost.Count > 0 ? serverPost[serverPost.Count - 1].Out : isAwaitable ? awaitedType! : method.ReturnType]);

                    // L2: el IDistributedCache del contenedor; sin el, error y queda solo L1. Con [CacheKey], la clave de L2 son
                    // los bytes de la clave tipada (misma identidad que L1); sin el, los de la peticion.
                    if (sc.Distributed)
                    {
                        var l2Type = compilation.GetTypeByMetadataName("Microsoft.Extensions.Caching.Distributed.IDistributedCache");
                        // [Hosted<IDistributedCache>] no expone miembro: el contenedor implementa IHostedProvider<T> (solo para tipos declarados).
                        string? l2Cache = l2Type is null ? null
                            : FindService(container, l2Type) is { } l2Service ? Resolve(l2Service, "", true)
                            : serviceHost.GetAttributes().Any(a => a.AttributeClass is { IsGenericType: true } ac && ac.ConstructedFrom.ToDisplayString() == HostedAttr
                                && SymbolEqualityComparer.Default.Equals(ac.TypeArguments[0], l2Type))
                                ? "(((global::SourceCrafter.DependencyInjection.IHostedProvider<global::Microsoft.Extensions.Caching.Distributed.IDistributedCache>)this).GetHostedService() ?? throw new global::System.InvalidOperationException(\"IDistributedCache is not available in HostServices.\"))"
                            : null;

                        if (l2Cache is not null)
                        {
                            if (typedKey) EmitWriter(policyTypes, "__L2Key" + opSuffix, [.. serverKey!.Leaves.Select(l => l.Type)]);

                            l2 = (l2Cache,
                                typedKey ? "__L2Key" + opSuffix + "(" + string.Join(", ", serverKey!.Leaves.Select(l => l.Expr)) + ")" : "__context.Body",
                                serviceId, sc.DurationMs);
                        }
                        else
                            contribution.ReportDiagnostic(Diagnostic.Create(DistributedCacheMissing, method.Locations.FirstOrDefault(), method.Name, serviceHost.ToDisplayString()));
                    }
                }

                // Con param processors (p.ej. autorizacion) la consulta va despues: un acierto no puede saltarselos.
                if (serverCache != null && applyPreStages == null && !typedKey) OpenServerCache(hostCode, opSuffix, "__context.Body", l2);

                // WriteRequestRead: la sentencia que deserializa la peticion y su lector __ReqX (en todas las operaciones;
                // vacio sin parametros en la peticion). Reemplazarla sin base quita los dos.
                WriteOp(HostAspect.RequestRead, hostCode, inScope, code =>
                {
                    if (requestParamsCount <= 0 || requestTypes == null || requestDeconstruct is not { } deconstruct) return;

                    var readerName = "__Req" + opSuffix;

                    EmitReader(policyTypes, readerName, requestWireTypes);

                    code.Append("var ").Parens(() => deconstruct(code), requestParamsCount > 1)
                        .Append(" = ").Append(readerName).Append("(__context.Body.Span);").Blank();
                });

                applyPreStages?.Invoke();

                if (serverCache != null && (applyPreStages != null || typedKey)) OpenServerCache(hostCode, opSuffix, typedKey ? serverKey!.Expr : "__context.Body", l2);

                // WriteBeforeCall: tras ambito, lectura, processors y consulta de cache; antes del middleware y fuera del reintento.
                // En el cuerpo del manejador siempre se puede esperar (EndOperation lo vuelve async); no cambia mwAsync.
                if (aspects.Intercepts((int)HostAspect.BeforeCall))
                {
                    int beforeCall = hostCode.Line().Length;

                    WriteOp(HostAspect.BeforeCall, hostCode, inScope, static _ => { });

                    if (hostCode.Length > beforeCall) hostCode.Blank();
                }

                // [Blocking]: con los argumentos ya leidos, el resto del handler (middleware, llamada y respuesta) sale del lector de la
                // conexion al thread pool, asi una operacion que bloquea su hilo no frena las demas peticiones de la conexion. Memory ya
                // encola cada peticion en el thread pool: alli no hace falta (y el await volveria async todo el despacho del host).
                // ponytail: cada llamada [Blocking] en curso ocupa un hilo del pool (como mucho las admitidas por conexion); el pool crece
                // despacio por encima de su minimo.
                if (connectionType != 0 && method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == BlockingAttr))
                    hostCode.Line("await global::System.Threading.Tasks.Task.Yield();").Blank();

                var serverRetry = GetRetry(method, true);
                ReportRetryDiagnostics(method, contribution);
                ReportCacheKeyIgnored(method, contribution);
                var mws = GetMiddlewares(method, true, container, contribution);
                // Sync si nada de la llamada espera ni pausa y todos tienen IMiddleware: no contagia async al handler de Memory.
                bool mwAsync = isAwaitable || dependencyIsAsync || serverRetry is { IntervalMs: > 0 } || mws.Any(m => !m.Sync || m.Service.AsyncKind is not PartialAsyncKind.None);
                List<string>? chain = mws.Count > 0 ? MiddlewareChain(mws, mwAsync, provider, method, contribution) : null;
                if (chain is { Count: > 0 }) self = "__host.";
                int callStart = hostCode.Length;
                bool callInLambda = chain is { Count: > 0 }, callCanAwait = mwAsync || chain is null;
                // La capa de LSL lee la unidad scoped del ambito; los escritores reciben Self (contenedor) y Scope por separado.
                var resolutionSelf = provider.Length > 0 ? provider : self;
                EmissionContext callContext = new(self, callInLambda, callCanAwait, false, "__token", null, inScope.Scope);
                IReadOnlyList<string> resolutionCaptures = [];

                // WriteInvocation: la llamada entera (await, resolucion, metodo y argumentos) donde se construye su texto, dentro
                // de la lambda del middleware si hay cadena (sus capturas se anaden a las de la lambda).
                IReadOnlyList<string> invocationCaptures = WriteOp(HostAspect.Invocation, hostCode, callContext,
                    invocation =>
                    {
                        if (isAwaitable) invocation.Append("await ");

                        // WriteResolution: la expresion entera, con el (await ...) si la unidad se resuelve async.
                        resolutionCaptures = WriteOp(HostAspect.Resolution, invocation, callContext,
                            code =>
                            {
                                if (dependencyIsAsync) code.Append("(await ");

                                AppendResolution(code, dependency, resolutionSelf);

                                if (dependencyIsAsync) code.Append(".ConfigureAwait(false))");
                            });

                        invocation.Append('.').Append(methodName).Parens(() => invokeParams?.Invoke(invocation)).Append(isAwaitable ? ".ConfigureAwait(false)" : null);
                    });

                // Se escribe en hostCode solo para capturar el texto: la sangria de inicio de linea no es parte de la llamada.
                var call = hostCode.ToString(callStart, hostCode.Length - callStart).TrimStart();
                hostCode.Length = callStart;

                if (chain is { Count: > 0 })
                {
                    List<(string, string)> captures = call.Contains("__host.") ? [("this", "__host")] : [];
                    if (provider.Length > 0) captures.Add((provider.TrimEnd('.'), provider.TrimEnd('.')));

                    var refs = method.Parameters.Where(p => p.RefKind is not RefKind.Out && p.Type.GlobalNamespaced != cancelTokenFullTypeName
                        && !p.GetAttributes().Any(a => TryResolveAnnotatedParameter(services, a, p, out _))
                        && p.Type.GlobalNonGenericNamespace != "global::Microsoft.Extensions.Logging.ILogger");
                    captures.AddRange(refs.Select(p => (p.Name, p.Name)));

                    foreach (var name in resolutionCaptures.Concat(invocationCaptures))
                        if ((name == "__host" ? ("this", "__host") : (name, name)) is var capture && !captures.Contains(capture)) captures.Add(capture);

                    EmitCall(hostCode, serverRetry, call, returnsType ? "___result" : null, "__token", mwAsync,
                        (isAwaitable ? awaitedType! : method.ReturnType).GlobalNamespaced, chain, captures,
                        [.. method.Parameters.Where(p => p.RefKind is RefKind.Out or RefKind.Ref).Select(p => (p.Name, p.Type.GlobalNamespaced, p.RefKind is RefKind.Out))]);
                }
                else
                {
                if (serverRetry != null)
                {
                    // Los out se declaran fuera del bucle: un 'out var' dentro del try no seria visible al responder.
                    foreach (var p in method.Parameters.Where(p => p.RefKind == RefKind.Out))
                        hostCode.Append(p.Type.GlobalNamespaced).Append(' ').Append(p.Name).Append(';').Line();

                    call = call.Replace("out var ", "out ");
                }

                // Solo la invocacion al handler se reintenta: los server processors ya corrieron una vez.
                EmitCall(hostCode, serverRetry, call, returnsType ? "___result" : null, "__token", true,
                    (isAwaitable ? awaitedType! : method.ReturnType).GlobalNamespaced);
                }

                hostCode.Blank();

                if (returnsType && serverPost.Count > 0)
                    ApplyStages(hostCode, "___result", serverPost, true, provider, HostReject(connectionType > 0));

                if (serverCache != null)
                    CloseServerCache(hostCode, opSuffix, serverPost.Count > 0 ? StageVar("___result", serverPost.Count - 1) : "___result", l2);

                bool isStream = connectionType != 1 && returnsType && IsStream(method.ReturnType),
                    // Memory responde escribiendo en memoria compartida (sync); solo su stream async se espera.
                    awaitReply = connectionType > 0 || isStream && ((INamedTypeSymbol)method.ReturnType).Name == "IAsyncEnumerable";

                // WriteResponse: la sentencia que responde (con [ServerCache], los bytes guardados) y el tipo de politica de su stream.
                WriteOp(HostAspect.Response, hostCode, inScope, code =>
                {
                    if (serverCache != null)
                    {
                        code.Line("return ").Append(connectionType > 0 ? "await __context.ReturnRawAsync(__cached).ConfigureAwait(false);" : "__context.ReturnRaw(__cached);");
                        return;
                    }

                    code.Append("return ").Append(awaitReply ? "await " : null).Append(connectionType == 0 ? isStream ? "__context.Yield(" : "__context.Return(" : isStream ? "__context.EnumerateAsync(" : "__context.ReturnAsync(");

                    if (isStream)
                    {
                        if (connectionType > 1 && method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "SourceCrafter.LiteSpeedLink.StreamAttribute") is { } streamAttr)
                        {
                            int batch = 0, delay = 0;
                            foreach (var arg in streamAttr.NamedArguments)
                            {
                                if (arg.Key == "Batch") batch = (int)arg.Value.Value!;
                                else if (arg.Key == "MaxDelayMs") delay = (int)arg.Value.Value!;
                            }

                            // Politica como tipo: el JIT pliega Items/MaxDelayTicks y elimina las ramas muertas.
                            string policy = batch <= 0 ? "global::SourceCrafter.LiteSpeedLink.Unbatched" : "__Policy_B" + batch + "_D" + Math.Max(delay, 0);

                            if (batch > 0 && emittedPolicies.Add(policy))
                                policyTypes.PrependLine(2, "private readonly struct ").Append(policy).Append(" : global::SourceCrafter.LiteSpeedLink.IStreamPolicy")
                                    .Open()
                                    .Line("public static int Items => ").Append(batch).Append(';')
                                    .Line("public static long MaxDelayTicks => ").Append(delay <= 0 ? "long.MaxValue" : "global::System.Diagnostics.Stopwatch.Frequency * " + delay + " / 1000").Append(';')
                                    .Close();

                            code.Length -= 1;
                            code.Append('<').Append(((INamedTypeSymbol)method.ReturnType).TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append(", ").Append(policy).Append(">(");
                        }

                        code.Append("___result");
                    }
                    else if (outCount > 0)
                    {
                        code.Parens(() => resultExpression?.Invoke(code), outCount > 1);
                    }
                    else
                    {
                        code.Append("false");
                    }

                    code.Append(awaitReply ? ").ConfigureAwait(false);" : ");");
                });

                hostCode.Close();

                operations.Add((serviceId, globalizedMethodName, opName, EndOperation(hostCode, signatureStart, signatureEnd, handlerReturnType, connectionType == 0)));
            }
        }

        // Despachador sin async ni try: las excepciones las convierte en Failed el servidor (Server.*), que ya rodea la llamada.
        // Memory sin ninguna operacion que espere responde sync (StartMemoryServer); si no, las sync se envuelven en new(...).
        bool syncMemory = connectionType == 0 && operations.All(o => o.Sync);
        string? wrapOpen = syncMemory ? null : "new(", wrapClose = syncMemory ? null : ")";

        // opId de 4 bytes: dos operaciones (o una y la marca de stream multiplexado) con el mismo hash se rechazan aqui, no en ejecucion.
        Dictionary<long, string> seenIds = new() { [MuxMarker] = "(QUIC multiplexed stream marker)" };
        foreach (var (id, signature, _, _) in operations)
            if (seenIds.TryGetValue(id, out var other) && other != signature)
                contribution.ReportDiagnostic(Diagnostic.Create(OperationIdCollision, serviceHost.Locations.FirstOrDefault(), other, signature, id));
            else
                seenIds[id] = signature;

        // WriteDispatch: el switch por opId.
        hostCode.Blank();

        aspects.Write((int)HostAspect.Dispatch, hostCode, [], containerContext, code =>
        {
            code.Line("private ").Append(syncMemory ? handlerReturnType : "global::System.Threading.Tasks.ValueTask<" + handlerReturnType + ">")
                .Append(" HandleRequestsAsync(long id, ").Append(context).Append(" __context, global::System.Threading.CancellationToken __token) => id switch")
                .Open();

            foreach (var (id, signature, name, sync) in operations)
                code.Line().Append(id).Append(" => ").Append(sync ? wrapOpen : null).Append(name).Append("(__context, __token)").Append(sync ? wrapClose : null)
                    .Append(", //Id for: [").Append(signature).Append(']');

            code.Line("_ => ").Append(connectionType is 0 ? wrapOpen + "__context.NotFound()" + wrapClose : "__context.NotFoundAsync()")
                .Close(";");
        }, containerLocation);

        if (connectionType > 1)
            hostCode.Blank().Line("private static int __MaxMessageSize(long id) => ").Append(MaxMessageSizeBody(messageSizes)).Append(';');

        hostCode.Append(policyTypes);

        // WriteMembers: miembros extra del contenedor, una vez, antes de cerrar la clase (LSL no escribe ninguno).
        if (aspects.Intercepts((int)HostAspect.Members)) hostCode.Line();

        aspects.Write((int)HostAspect.Members, hostCode, [], containerContext, static _ => { }, containerLocation);

        hostCode.Close();

        if (syncMemory)
            hostCode.Replace("Server.StartMemoryServerAsync(", "Server.StartMemoryServer(");

        contribution.AddSource(hintName + ".host", hostCode.ToString());
    }

    /// <summary>
    /// [ServerCache]: acierto -> bytes guardados; fallo -> single-flight (un solo handler por peticion identica en curso,
    /// el resto espera sus bytes). Ningun lock abarca el await del handler.
    /// </summary>
    /// Deja abierto el cuerpo del try (dos bloques), que <see cref="CloseServerCache"/> cierra junto con el case.
    /// Con <paramref name="l2"/> el lider consulta antes el segundo nivel y abre un bloque mas: el handler solo corre si falla.
    private static void OpenServerCache(CodeBuilder code, string suffix, string key, (string Cache, string KeyBytes, long Op, int DurationMs)? l2)
    {
        code.Line("var __cache = __Cache").Append(suffix).Append(';')
            .Line("var __cacheKey = ").Append(key).Append(';')
            .Blank()
            .Open("if (!__cache.TryGet(__cacheKey, out var __cached))")
            .Line("if (!__cache.TryLead(__cacheKey, out var __flight))")
            .Line("__cached = await __flight.Task.WaitAsync(__token).ConfigureAwait(false);", 1)
            .Open("else try");

        if (l2 is not { } d) return;

        code.Line("var __l2Key = global::SourceCrafter.LiteSpeedLink.DistributedServerCache.Key(").Append(d.Op).Append(", ").Append(d.KeyBytes).Append(");")
            .Line("var __l2 = await global::SourceCrafter.LiteSpeedLink.DistributedServerCache.GetAsync(").Append(d.Cache).Append(", __l2Key, __token).ConfigureAwait(false);")
            .Blank()
            .Open("if (__l2 is null)");
    }

    /// <summary>
    /// <c>THost.Endpoint</c> para <c>AddLiteSpeedLink</c> en cualquier <c>IHost</c>. Lo que el transporte y el TLS exigen es <c>required</c>
    /// (puerto o nombre, certificado), asi que falta en compilacion; con <c>[JsonSetting]</c> el endpoint es opcional y en ejecucion se
    /// toma de la configuracion de la app (si esta cargada) y si no del contenedor. El struct no hereda en el contenedor de DI.
    /// <paramref name="drain"/>: los stoppers de parciales que van antes de liberar los servicios (p. ej. las llamadas de grains en curso),
    /// en el orden en que se esperan. Con ellos, el <c>StopAsync</c> de la app los espera tras dejar de escuchar: el <c>onFinalize</c> del
    /// servidor tambien los lanza, pero en segundo plano y sin que nadie lo espere.
    /// </summary>
    private static void AppendHostedEndpoint(CodeBuilder code, ServiceProviderInfo container, string typeName, int connectionType, bool isLocal, string? certNullability, bool isAsync,
        IReadOnlyList<string> drain)
    {
        bool remote = connectionType is 1 or 2 or 3;
        string? settings = EndpointSettings(container, remote, out var section);
        string member = remote ? "Port" : "Name";
        bool drains = drain.Count > 0;

        if (drains)
        {
            code.Blank().Line("private static async global::System.Threading.Tasks.ValueTask __Drain(").Append(typeName).Append(" provider)").Open();

            foreach (var stopper in drain) code.Line("await ").Append(stopper).Append(".ConfigureAwait(false);");

            code.Close();
        }

        code.Blank().Line("/// <summary>Endpoint de este host para <c>services.AddLiteSpeedLink(new ").Append(typeName).Append(".Endpoint { ... })</c> (paquete Hosting).</summary>")
            .Line("public readonly struct Endpoint : global::SourceCrafter.LiteSpeedLink.IHostedEndpoint<").Append(typeName).Append('>')
            .Open()
            .Line("public ").Append(settings is null ? "required " : null).Append(remote ? "int" : "string").Append(settings is null ? null : "?").Append(' ').Append(member).Append(" { get; init; }");

        if (certNullability is not null)
            code.Line("public ").Append(certNullability is "" ? "required " : null).Append("global::System.Security.Cryptography.X509Certificates.X509Certificate2").Append(certNullability).Append(" Certificate { get; init; }");

        code.Blank().Line("public ").Append(typeName).Append(" Create(global::System.IServiceProvider services) => new() { HostServices = services };")
            .Blank().Line("public ").Append(isAsync ? "async " : null).Append("global::System.Threading.Tasks.ValueTask<global::System.IAsyncDisposable> StartAsync(").Append(typeName).Append(" host, global::System.Threading.CancellationToken token)")
            .Line("=> ", 1).Append(isAsync ? null : "new(").Append(drains ? "new global::SourceCrafter.LiteSpeedLink.DrainingHost(" : null).Append(isAsync ? "await " : null)
            .Append(isLocal || isAsync ? null : "new global::SourceCrafter.LiteSpeedLink.LocalHost(").Append("__Start").Append(isAsync ? "Async" : null).Append("(host, ");

        if (settings is null) code.Append(member);
        else code.Append(member).Append(" ?? global::SourceCrafter.LiteSpeedLink.HostSettings.").Append(member).Append("(host.HostServices, \"").Append(section).Append("\") ?? host.").Append(settings).Append('.').Append(member);

        // required no impide asignar null: el host no arranca sin el certificado que su TLS exige.
        if (certNullability is not null)
            code.Append(certNullability is ""
                ? ", Certificate ?? throw new global::System.InvalidOperationException(\"" + typeName + ".Endpoint.Certificate is required by its TLS mode.\")"
                : ", Certificate");

        code.Append(", token)")
            .Append(isAsync ? ".ConfigureAwait(false)" : null)
            .Append(isLocal || isAsync ? null : ")")
            .Append(drains ? ", () => __Drain(host))" : null)
            .Append(isAsync ? null : ")").Append(';')
            .Close();
    }

    /// <summary>
    /// Cierra el metodo de una operacion: en Memory, si su cuerpo no espera nada, pasa a sync (sus return ya son
    /// ResponseStatus) y el despachador no paga maquina de estados por ella. Devuelve si quedo sync.
    /// </summary>
    // ponytail: se detecta por el texto emitido ("await "); los nombres que se emiten (metodos/pipelines) no lo contienen.
    private static bool EndOperation(CodeBuilder code, int signatureStart, int signatureEnd, string returnType, bool canSync)
    {
        if (!canSync || code.ToString(signatureEnd, code.Length - signatureEnd).IndexOf("await ", StringComparison.Ordinal) >= 0)
            return false;

        code.Remove(signatureStart, signatureEnd - signatureStart).Insert(signatureStart, "private " + returnType);
        return true;
    }

    /// <summary>Guarda los bytes tras los return processors; fallo o rechazo no se cachean (Fail es idempotente). La respuesta la escribe WriteResponse.</summary>
    /// Con <paramref name="l2"/> los guarda tambien en el segundo nivel (esperado: otra instancia ya los ve) o toma los de su acierto.
    private static void CloseServerCache(CodeBuilder code, string suffix, string result, (string Cache, string KeyBytes, long Op, int DurationMs)? l2)
    {
        code.TrimEnd().Blank()
            .Line("__cached = __Res").Append(suffix).Append('(').Append(result).Append(");");

        if (l2 is { } d)
            code.Line("await global::SourceCrafter.LiteSpeedLink.DistributedServerCache.SetAsync(").Append(d.Cache).Append(", __l2Key, __cached, ").Append(d.DurationMs).Append(", __token).ConfigureAwait(false);")
                .Close()
                .Line("else __cached = __l2;")
                .Blank();

        code.Line("__cache.Complete(__cacheKey, __flight, __cached);")
            .Close()
            .Line("catch (global::System.Exception __cacheError)")
            .Open().Line("__cache.Fail(__cacheKey, __flight, __cacheError);").Line("throw;").Close()
            .Line("finally")
            .Open().Line("__cache.Fail(__cacheKey, __flight, null);").Close()
            .Close()
            .Blank();
    }

    /// <summary>
    /// Emite la lectura de un servicio a traves del miembro que el generador de DI le asigno.
    ///
    /// <para>
    /// El contenedor decide por su cuenta si el resolver sale como propiedad o como metodo, asi
    /// que los parentesis se ponen segun <c>MemberIsMethodShaped</c> y no por el lifetime: un
    /// transient sincrono es una propiedad, y escribirle <c>()</c> no compilaba.
    /// </para>
    /// </summary>
    private static void AppendResolution(CodeBuilder code, ServiceInfo service, string provider = "")
    {
        code.Append(provider).Append(service.MemberName);

        if (service.MemberIsMethodShaped) code.Append("()");
    }

    /// <summary>
    /// Empareja un parametro anotado con su registro, leyendo del atributo solo el lifetime y la
    /// clave. Todo lo demas lo aporta la tabla ya resuelta por el generador de DI.
    /// </summary>
    private static bool TryResolveAnnotatedParameter(
        Dictionary<(PartialLifetime, string, string), ServiceInfo> services,
        AttributeData paramAttr,
        IParameterSymbol param,
        out ServiceInfo service)
    {
        service = null!;

        if (paramAttr.AttributeClass?.ToDisplayString() is not { } attrName) return false;

        var lifetime = attrName switch
        {
            "SourceCrafter.DependencyInjection.Attributes.SingletonAttribute" => PartialLifetime.Singleton,
            "SourceCrafter.DependencyInjection.Attributes.ScopedAttribute" => PartialLifetime.Scoped,
            "SourceCrafter.DependencyInjection.Attributes.TransientAttribute" => PartialLifetime.Transient,
            _ => (PartialLifetime?)null
        };

        if (lifetime is not { } resolvedLifetime) return false;

        var key = paramAttr.ConstructorArguments is [{ Value: string declaredKey }, ..]
            ? declaredKey
            : "";

        var exportTypeFullName = param.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        // Un parametro sin clave explicita puede estar desambiguado por su propio nombre, que es
        // la misma regla que aplica el generador de DI (SCDI17).
        return services.TryGetValue((resolvedLifetime, exportTypeFullName, key), out service!)
            || (key.Length is 0
                && services.TryGetValue((resolvedLifetime, exportTypeFullName, param.Name), out service!));
    }

    internal const string
            BaseAttributesNS = "SourceCrafter.DependencyInjection.Attributes",
            GlobalBaseAttributeNS = $"global::{BaseAttributesNS}",
            ServiceContainerFullTypeName = $"{BaseAttributesNS}.ServiceContainerAttribute",
            CancelTokenFQMetaName = "System.Threading.CancellationToken",
            EnumFQMetaName = "global::System.Enum",
            KeyParamName = "key",
            NameFormatParamName = "nameFormat",
            SourceParamName = "source",
            ImplParamName = "impl",
            IfaceParamName = "iface",
            SingletonAttr = $"{GlobalBaseAttributeNS}.SingletonAttribute",
            ScopedAttr = $"{GlobalBaseAttributeNS}.ScopedAttribute",
            TransientAttr = $"{GlobalBaseAttributeNS}.TransientAttribute",
            DependencyAttr = $"{GlobalBaseAttributeNS}.DependencyAttribute",
            ServiceContainerAttr = $"global::{ServiceContainerFullTypeName}";

}
