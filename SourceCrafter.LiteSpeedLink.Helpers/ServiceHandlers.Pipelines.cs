using Microsoft.CodeAnalysis;
using SourceCrafter.DependencyInjection.Generation;
using SourceCrafter.LiteSpeedLink.Generation;
using SourceCrafter.LiteSpeedLink.Helpers;

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

public partial class ServiceHandlersGenerator
{
    private const string PipelineNs = "SourceCrafter.LiteSpeedLink";

    private enum PipeKind : byte { Sync, Task, ValueTask }

    private sealed class Stage(INamedTypeSymbol pipeline, INamedTypeSymbol iface, ITypeSymbol @in, ITypeSymbol @out, PipeKind kind)
    {
        public ServiceInfo Service { get; set; } = null!;
        public INamedTypeSymbol Pipeline { get; } = pipeline;
        public INamedTypeSymbol Iface { get; } = iface;
        public ITypeSymbol In { get; } = @in;
        public ITypeSymbol Out { get; } = @out;
        public PipeKind Kind { get; } = kind;
    }

    private static readonly DiagnosticDescriptor
        NotAPipeline = new("SCLSL010", "Processor type is not a pipeline",
            "'{0}' must implement IPipeline, IAsyncPipeline or IAsyncValuePipeline", "LiteSpeedLink", DiagnosticSeverity.Error, true),
        PipelineMismatch = new("SCLSL011", "Pipeline chain type mismatch",
            "{0}: '{1}' can't flow into '{2}'", "LiteSpeedLink", DiagnosticSeverity.Error, true),
        PipelineUnsupported = new("SCLSL012", "Pipeline not supported here",
            "{0}", "LiteSpeedLink", DiagnosticSeverity.Error, true),
        PipelineNotRegistered = new("SCLSL013", "Pipeline is not registered",
            "'{0}' must be registered as a service of '{1}' (and exposed as a member)", "LiteSpeedLink", DiagnosticSeverity.Error, true),
        PipelineNotImplicit = new("SCLSL014", "Pipeline must be implemented implicitly",
            "'{0}' must implement a single pipeline interface with a public, implicit Process/ProcessAsync", "LiteSpeedLink", DiagnosticSeverity.Error, true);

    private static bool IsProcessorAttribute(AttributeData a, out string name)
    {
        name = a.AttributeClass is { IsGenericType: true } ac && ac.ContainingNamespace?.ToDisplayString() == PipelineNs
            ? ac.Name
            : "";

        return name is "ClientProcessorAttribute" or "ServerProcessorAttribute";
    }

    private static bool HasProcessors(ImmutableArray<AttributeData> attrs) => attrs.Any(a => IsProcessorAttribute(a, out _));

    /// <summary>Etapas que aplica un lado (host o cliente), en el orden declarado.</summary>
    private static List<Stage> GetStages(ImmutableArray<AttributeData> attrs, bool server, ServiceProviderInfo? container, PartialContribution contribution, Location? location)
    {
        List<Stage> stages = [];

        foreach (var attr in attrs)
        {
            if (!IsProcessorAttribute(attr, out var name)) continue;

            if (name.StartsWith(server ? "Client" : "Server")) continue;

            if (attr.AttributeClass!.TypeArguments[0] is not INamedTypeSymbol pipeline) continue;

            if (!TryGetStage(pipeline, out var stage))
            {
                contribution.ReportDiagnostic(Diagnostic.Create(NotAPipeline, location, pipeline.ToDisplayString()));
                continue;
            }

            if (!IsImplicit(stage))
            {
                contribution.ReportDiagnostic(Diagnostic.Create(PipelineNotImplicit, location, pipeline.ToDisplayString()));
                continue;
            }

            // Los del otro lado solo fijan tipos: no se resuelven aqui.
            if (container is null) { stages.Add(stage); continue; }

            if (FindService(container, pipeline) is not { } service)
            {
                contribution.ReportDiagnostic(Diagnostic.Create(PipelineNotRegistered, location, pipeline.ToDisplayString(), container.ContainerType.ToDisplayString()));
                continue;
            }

            stage.Service = service;
            stages.Add(stage);
        }

        return stages;
    }

    /// <summary>Se prefiere el registro por implementacion; si no, el expuesto como el propio tipo.</summary>
    private static ServiceInfo? FindService(ServiceProviderInfo container, INamedTypeSymbol type) =>
        container.Services.FirstOrDefault(s => s.MemberName != null && SymbolEqualityComparer.Default.Equals(s.ImplType, type))
            ?? container.Services.FirstOrDefault(s => s.MemberName != null && SymbolEqualityComparer.Default.Equals(s.ExportType, type));

    /// <summary>Lectura del servicio; si su fabrica es async se espera (o se bloquea donde no se puede esperar).</summary>
    private static string Resolve(ServiceInfo s, string provider, bool canAwait)
    {
        var resolve = provider + s.MemberName + (s.MemberIsMethodShaped ? "()" : null);

        return s.AsyncKind is PartialAsyncKind.None ? resolve
            : canAwait ? "(await " + resolve + ".ConfigureAwait(false))" : resolve + ".GetAwaiter().GetResult()";
    }

    private sealed record Middleware(ServiceInfo Service, string Name, bool Sync, bool Async);

    private static readonly DiagnosticDescriptor
        MiddlewareInvalid = new("SCLSL020", "Invalid middleware", "{0}", "LiteSpeedLink", DiagnosticSeverity.Error, true),
        MiddlewareOnStream = new("SCLSL021", "Middleware ignored on streams",
            "'{0}' streams its result: [ClientMiddleware]/[ServerMiddleware] are ignored because they would wrap only the creation of the stream", "LiteSpeedLink", DiagnosticSeverity.Warning, true);

    private static bool IsMiddlewareAttribute(AttributeData a, bool server) =>
        a.AttributeClass is { IsGenericType: true } ac && ac.ContainingNamespace?.ToDisplayString() == PipelineNs
            && ac.Name == (server ? "ServerMiddlewareAttribute" : "ClientMiddlewareAttribute");

    /// <summary>La interfaz (o el propio tipo si es ella) con su metodo publico e implicito: llamada directa, sin cast.</summary>
    private static bool Exposes(ITypeSymbol? type, string iface)
    {
        if (type is null) return false;

        if (type.Name == iface && type.ContainingNamespace?.ToDisplayString() == PipelineNs) return true;

        return type.AllInterfaces.FirstOrDefault(i => i.Name == iface && i.ContainingNamespace?.ToDisplayString() == PipelineNs) is { } i
            && i.GetMembers().OfType<IMethodSymbol>().All(m =>
                type.FindImplementationForInterfaceMember(m) is IMethodSymbol { DeclaredAccessibility: Accessibility.Public, ExplicitInterfaceImplementations.Length: 0 });
    }

    /// <summary>
    /// [Client|ServerMiddleware&lt;T&gt;] del metodo en orden declarado (el primero, el mas externo), resueltos en el contenedor
    /// de ese lado. En streams no se aplican (SCLSL021, ver <see cref="ReportRetryDiagnostics"/>).
    /// </summary>
    private static List<Middleware> GetMiddlewares(IMethodSymbol method, bool server, ServiceProviderInfo container, PartialContribution contribution)
    {
        List<Middleware> list = [];

        if (IsStream(method.ReturnType)) return list;

        var location = method.Locations.FirstOrDefault();

        foreach (var attr in method.GetAttributes())
        {
            if (!IsMiddlewareAttribute(attr, server) || attr.AttributeClass!.TypeArguments[0] is not INamedTypeSymbol type) continue;

            if (FindService(container, type) is not { } service)
            {
                contribution.ReportDiagnostic(Diagnostic.Create(PipelineNotRegistered, location, type.ToDisplayString(), container.ContainerType.ToDisplayString()));
                continue;
            }

            bool sync = Exposes(service.ExportType, "IMiddleware"), async = Exposes(service.ExportType, "IAsyncMiddleware");

            if (!sync && !async)
            {
                contribution.ReportDiagnostic(Diagnostic.Create(MiddlewareInvalid, location,
                    $"'{type.ToDisplayString()}' must implement IMiddleware and/or IAsyncMiddleware publicly and implicitly"));
                continue;
            }

            list.Add(new(service, type.ToDisplayString(), sync, async));
        }

        return list;
    }

    /// <summary>Lecturas de los middlewares para una variante (sync/async); si alguno no la implementa, SCLSL020 y ninguno.</summary>
    private static List<string> MiddlewareChain(List<Middleware> mws, bool isAsync, string provider, IMethodSymbol method, PartialContribution contribution)
    {
        var missing = mws.Where(m => !(isAsync ? m.Async : m.Sync)).ToList();

        foreach (var m in missing)
            contribution.ReportDiagnostic(Diagnostic.Create(MiddlewareInvalid, method.Locations.FirstOrDefault(),
                $"'{m.Name}' must implement {(isAsync ? "IAsyncMiddleware" : "IMiddleware")} publicly and implicitly: '{method.Name}' has a {(isAsync ? "async" : "sync")} call"));

        return missing.Count > 0 ? [] : [.. mws.Select(m => Resolve(m.Service, provider, isAsync))];
    }

    private static bool TryGetStage(INamedTypeSymbol pipeline, out Stage stage)
    {
        foreach (var i in pipeline.AllInterfaces)
        {
            if (i.ContainingNamespace?.ToDisplayString() != PipelineNs) continue;

            PipeKind? kind = i.Name switch
            {
                "IPipeline" => PipeKind.Sync,
                "IAsyncPipeline" => PipeKind.Task,
                "IAsyncValuePipeline" => PipeKind.ValueTask,
                _ => null
            };

            if (kind is not { } k || i.TypeArguments is not { Length: 1 or 2 } args) continue;

            stage = new(pipeline, i, args[0], args[^1], k);
            return true;
        }

        stage = null!;
        return false;
    }

    /// <summary>Una sola interfaz de pipeline con su metodo publico e implicito: la llamada no necesita cast.</summary>
    private static bool IsImplicit(Stage stage)
    {
        if (stage.Pipeline.AllInterfaces.Count(i => i.ContainingNamespace?.ToDisplayString() == PipelineNs
                && i.Name is "IPipeline" or "IAsyncPipeline" or "IAsyncValuePipeline") != 1)
            return false;

        return stage.Iface.GetMembers().OfType<IMethodSymbol>().All(m =>
            stage.Pipeline.FindImplementationForInterfaceMember(m) is IMethodSymbol { DeclaredAccessibility: Accessibility.Public, ExplicitInterfaceImplementations.Length: 0 });
    }

    /// <summary>
    /// <c>out</c> no tiene entrada que procesar; <c>ref</c> vuelve por la misma variable, asi que sus etapas
    /// (solo de ida) no pueden cambiar el tipo.
    /// </summary>
    private static bool StagesFit(IParameterSymbol p, List<Stage> stages) => stages.Count == 0 || p.RefKind switch
    {
        RefKind.None or RefKind.In => true,
        RefKind.Out => false,
        _ => stages.All(s => SymbolEqualityComparer.Default.Equals(s.In, p.Type) && SymbolEqualityComparer.Default.Equals(s.Out, p.Type))
    };

    private static string RefStagesMessage(string method, IParameterSymbol p) =>
        method + "(" + p.Name + "): processors can't apply to 'out' and must preserve the type on 'ref'";

    private static string? Modifier(IParameterSymbol p) => p.RefKind switch
    {
        RefKind.In => "in ",
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        _ => null
    };

    /// <summary>Valida <c>start -> etapas -> end</c>
    private static bool ValidateChain(Compilation compilation, ITypeSymbol? start, List<Stage> stages, ITypeSymbol? end,
        string what, PartialContribution contribution, Location? location)
    {
        var ok = true;
        var current = start;

        foreach (var stage in stages)
        {
            ok &= Link(current, stage.In);
            current = stage.Out;
        }

        return ok & Link(current, end);

        bool Link(ITypeSymbol? from, ITypeSymbol? to)
        {
            if (from is null || to is null || compilation.HasImplicitConversion(from, to)) return true;

            contribution.ReportDiagnostic(Diagnostic.Create(PipelineMismatch, location, what, from.ToDisplayString(), to.ToDisplayString()));
            return false;
        }
    }

    /// <summary>Rechazo en cliente: llega al llamador como excepcion ({0} = nombre del pipeline).</summary>
    private const string ClientReject = "throw new global::SourceCrafter.LiteSpeedLink.PipelineRejectedException(global::SourceCrafter.LiteSpeedLink.ResponseStatus.Failed, \"{0}\");";

    /// <summary>Rechazo en host: early-return con Failed, sin throw ({0} = nombre del pipeline).</summary>
    private static string HostReject(bool canAwait) => canAwait
        ? "return await __context.FailAsync(\"Pipeline '{0}' returned Failed.\").ConfigureAwait(false);"
        : "return __context.Fail(\"Pipeline '{0}' returned Failed.\");";

    // ponytail: un pipeline Scoped
    private static string StageVar(string root, int n) => "__" + root.TrimStart('_') + "_" + n;

    /// <summary>
    /// Una sentencia <c>if (etapa is not (Success, TOut x)) reject</c> por etapa, de dentro afuera.
    /// La ultima variable se llama <paramref name="last"/> (o <c>StageVar(root, n)</c>).
    /// </summary>
    // ponytail: patron con el tipo declarado: un TOut referencia null con Success tambien se rechaza.
    // Nullable<T> no admite patron de tipo (CS8116): ahi se usa 'var'.
    private static void ApplyStages(CodeBuilder code, string expr, List<Stage> stages, bool canAwait, string provider, string reject, string? last = null)
    {
        var root = expr;

        for (var n = 0; n < stages.Count; n++)
        {
            var s = stages[n];
            var resolve = Resolve(s.Service, provider, canAwait);

            var call = s.Kind is PipeKind.Sync
                ? resolve + ".Process(" + expr + ")"
                : canAwait
                    ? "await " + resolve + ".ProcessAsync(" + expr + ").ConfigureAwait(false)"
                    : resolve + ".ProcessAsync(" + expr + ").GetAwaiter().GetResult()";

            expr = n == stages.Count - 1 && last != null ? last : StageVar(root, n);

            var type = s.Out.OriginalDefinition.SpecialType is SpecialType.System_Nullable_T
                ? "var"
                : s.Out.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            code.Line("if (").Append(call).Append(" is not (global::SourceCrafter.LiteSpeedLink.ResponseStatus.Success, ").Append(type).Append(' ').Append(expr).Append("))")
                .Indent().Line(string.Format(reject, s.Pipeline.Name)).Unindent();
        }

        if (stages.Count > 0) code.Blank();
    }

    /// <summary>
    /// Cliente de un metodo con procesadores. La firma publica la fijan la primera etapa de cada
    /// parametro y la ultima del retorno; si difiere del contrato, este se implementa de forma
    /// explicita lanzando <c>InvalidOperationException</c>.
    /// </summary>
    private static bool TryGenerateProcessedClientMethod(
        CodeBuilder code, CodeBuilder helpers, ServiceProviderInfo container, INamedTypeSymbol iFace, IMethodSymbol method, PartialContribution contribution, ClientOp op, ref int rawIndex)
    {
        if (!HasProcessors(method.GetReturnTypeAttributes()) && !method.Parameters.Any(p => HasProcessors(p.GetAttributes())))
            return false;

        var compilation = container.Compilation;
        var location = method.Locations.FirstOrDefault();
        var isTask = method.ReturnType.TryGetAsyncType(out var retType, out var hasRet, out var isValueTask);
        hasRet = isTask ? hasRet : !method.ReturnsVoid;

        string
            name = method.Name,
            asyncName = name.EndsWith("Async") ? name : name + "Async",
            contractParams = string.Join(", ", method.Parameters.Select(p => Modifier(p) + p.Type.GlobalNamespaced + " " + p.Name)),
            contractArgs = string.Join(", ", method.Parameters.Select(p => p.Name)),
            explicitHead = "\n\n    " + method.ReturnType.GlobalNamespaced + " " + iFace.GlobalNamespaced + "." + name + "(" + contractParams + ")";

        // ponytail: procesar un stream seria desempaquetar y reempaquetar cada elemento; SCLSL012 hasta que un caso lo pague.
        if (hasRet && retType.GlobalNonGenericNamespace is "global::System.Collections.Generic.IAsyncEnumerable" or "global::System.Collections.Generic.IEnumerable")
        {
            contribution.ReportDiagnostic(Diagnostic.Create(PipelineUnsupported, location,
                $"{method.Name}: processors aren't applied to streamed results (per-item unpack/repack)"));

            code.Append(explicitHead).Append(" => throw new global::System.InvalidOperationException(\"Processors not supported on ").Append(name).Append("\");");
            return true;
        }

        string? tokenName = null;
        List<(IParameterSymbol Param, ITypeSymbol ClientType, ITypeSymbol Wire, List<Stage> Stages)> inputs = [];
        // Vuelven en la respuesta tras el retorno, en orden de declaracion (como el host).
        List<IParameterSymbol> outs = [];

        foreach (var p in method.Parameters)
        {
            if (tokenName is null && p.RefKind is RefKind.None && p.Type.GlobalNamespaced == cancelTokenFullTypeName) { tokenName = p.Name; continue; }

            if (p.RefKind is RefKind.Out or RefKind.Ref) outs.Add(p);

            var attrs = p.GetAttributes();
            var clientStages = GetStages(attrs, false, container, contribution, location);
            var serverStages = GetStages(attrs, true, null, contribution, location);

            if (!StagesFit(p, clientStages) || !StagesFit(p, serverStages))
            {
                contribution.ReportDiagnostic(Diagnostic.Create(PipelineUnsupported, location, RefStagesMessage(name, p)));
                clientStages.Clear();
                serverStages.Clear();
            }

            if (p.RefKind is RefKind.Out) continue;
            var wire = serverStages.Count > 0 ? serverStages[0].In : p.Type;

            ValidateChain(compilation, null, clientStages, wire, name + "(" + p.Name + ") client -> server", contribution, location);

            inputs.Add((p, clientStages.Count > 0 ? clientStages[0].In : wire, wire, clientStages));
        }

        var retAttrs = method.GetReturnTypeAttributes();
        var serverPost = GetStages(retAttrs, true, null, contribution, location);
        var clientPost = GetStages(retAttrs, false, container, contribution, location);

        if (!hasRet && (serverPost.Count > 0 || clientPost.Count > 0))
            contribution.ReportDiagnostic(Diagnostic.Create(PipelineUnsupported, location, name + ": return processors need a return value"));

        var wireRet = serverPost.Count > 0 ? serverPost[^1].Out : retType;
        var finalRet = clientPost.Count > 0 ? clientPost[^1].Out : wireRet;

        ValidateChain(compilation, wireRet, clientPost, null, name + " server -> client response", contribution, location);

        bool matches = inputs.All(i => SymbolEqualityComparer.Default.Equals(i.ClientType, i.Param.Type))
            && (!hasRet || SymbolEqualityComparer.Default.Equals(finalRet, retType));

        var serviceId = GetServiceId(method.GlobalNamespaced);
        // async no admite in/ref/out (CS1988): ref pasa por valor, out se omite y ambos vuelven en la tupla.
        string ClientParams(bool sync) => string.Join(", ", method.Parameters.Where(p => sync || p.RefKind is not RefKind.Out).Select(p => (sync ? Modifier(p) : null) +
            (inputs.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.Param, p)).ClientType ?? p.Type).GlobalNamespaced + " " + p.Name));
        var clientParams = ClientParams(false);
        int n = rawIndex++;
        string? finalType = hasRet ? finalRet.GlobalNamespaced : null;
        List<ITypeSymbol> responseTypes = [.. hasRet ? [wireRet] : Enumerable.Empty<ITypeSymbol>(), .. outs.Select(p => p.Type)];
        string? asyncType = outs.Count == 0 ? finalType : TupleOf([.. hasRet ? [finalRet] : Enumerable.Empty<ITypeSymbol>(), .. outs.Select(p => p.Type)]);
        bool reads = responseTypes.Count > 0;
        List<string> reqNames = [.. inputs.Select(Wire)];
        string
            resName = "__Res" + n,
            reqArgs = inputs.Count > 0 ? DirectRequest("__Req" + n, reqNames) : NoRequest;
        bool materialize = false;

        if (reads) op.WriteHelper(ClientAspect.ResponseReader, helpers, c => EmitReader(c, resName, responseTypes, 0));

        static string Wire((IParameterSymbol Param, ITypeSymbol ClientType, ITypeSymbol Wire, List<Stage> Stages) i) => i.Stages.Count > 0 ? StageVar(i.Param.Name, i.Stages.Count - 1) : i.Param.Name;

        var retry = GetRetry(method, false);

        // Clave = argumentos originales (antes de los processors); valor = resultado final (tras los return processors).
        string? cacheKey = null;

        if (GetCache(method, false, contribution) is { } cache
            && GetCacheKey(method, [.. inputs.Select(i => (i.Param, i.ClientType))], compilation, true, contribution) is { } key)
        {
            // Sin param processors la peticion son los argumentos originales: con clave por bytes se reutiliza.
            bool reuse = key.Bytes && inputs.All(i => i.Stages.Count == 0);
            cacheKey = DeclareClientCache(helpers, n, cache, key, finalType!, reuse ? (inputs.Count > 0 ? "__Req" + n + "(" + string.Join(", ", reqNames) + ")" : "default") : null);
            if (reuse) (reqArgs, materialize) = ("__cacheKey, " + BytesWriter, true);
        }

        if (inputs.Count > 0) op.WriteHelper(ClientAspect.RequestWriter, helpers, c => EmitWriter(c, "__Req" + n, [.. inputs.Select(i => i.Wire)], direct: !materialize, breaks: 0));

        var mws = GetMiddlewares(method, false, container, contribution);
        List<(string, string)> captures = [("__connection", "__connection"), .. reqNames.Select(r => (r, r)), .. materialize ? [("__cacheKey", "__cacheKey")] : Enumerable.Empty<(string, string)>()];

        void Body(bool isAsync, string? token)
        {
            var chain = MiddlewareChain(mws, isAsync, "__provider.", method, contribution);
            List<(string, string)> variantCaptures = [.. captures];
            string conn = op.Connection(isAsync, chain.Count > 0, isAsync, token, variantCaptures);

            code.Open();
            op.Write(ClientAspect.CallShape, code, op.Context(isAsync, false, isAsync, token), body =>
            {
                if (cacheKey != null) OpenClientCache(body, n, cacheKey, token, isAsync);

                foreach (var i in inputs.Where(i => i.Stages.Count > 0))
                    ApplyStages(body, i.Param.Name, i.Stages, isAsync, "__provider.", ClientReject);

                // Solo la llamada al transporte se reintenta: los processors de parametros ya corrieron una vez.
                EmitCall(body, retry, (isAsync ? "await " : null) + conn + ".GetRaw" + (isAsync ? "Async" : null) + "(" + serviceId + ", " + reqArgs + ", " + RawReaderArg(reads ? resName : null)
                    + (token != null ? ", " + token : null) + (isAsync ? ").ConfigureAwait(false)" : ")"), reads ? "__res" : null, token, isAsync, reads ? TupleOf(responseTypes) : "bool",
                    chain, variantCaptures);

                // sync: out/ref van directo a los parametros del llamador; async: a locales que vuelven en la tupla.
                if (reads)
                    Unpack(body.Blank(), [.. hasRet ? ["var __r"] : Enumerable.Empty<string>(), .. outs.Select((p, k) => isAsync ? "var __o" + k : p.Name)]);

                List<string> rets = [];

                if (hasRet)
                {
                    ApplyStages(body.Blank(), "__r", clientPost, isAsync, "__provider.", ClientReject);
                    rets.Add(clientPost.Count > 0 ? StageVar("__r", clientPost.Count - 1) : "__r");
                }

                if (isAsync) rets.AddRange(outs.Select((_, k) => "__o" + k));

                if (cacheKey != null) CloseClientCache(body, rets[0]);
                else if (rets.Count > 0)
                    body.Blank().Line("return ").Append(rets.Count == 1 ? rets[0] : "(" + string.Join(", ", rets) + ")").Append(';');
            });
            code.Close();
        }

        // Los miembros del cliente van un nivel dentro de su clase.
        code.Indent().PrependLine(2, PooledBuilder(asyncType is not null)).Line("public async global::System.Threading.Tasks.ValueTask").Append(asyncType is null ? null : "<" + asyncType + ">")
            .Append(' ').Append(asyncName).Append('(').Append(clientParams);

        if (tokenName is null)
            code.Append(clientParams.Length > 0 ? ", " : null).Append(cancelTokenFullTypeName).Append(" @__token = default");

        code.Append(')');
        Body(true, tokenName ?? "@__token");

        if (!isTask)
        {
            code.PrependLine(2, "public ").Append(finalType ?? "void").Append(' ').Append(name).Append('(').Append(ClientParams(true)).Append(')');
            Body(false, tokenName);
        }

        code.Unindent();

        var mismatch = $"{iFace.Name}.{name} server contract ({string.Join(", ", inputs.Select(i => i.Param.Type.ToDisplayString()))}) -> {(hasRet ? retType.ToDisplayString() : "void")} differs from the client pipelines ({string.Join(", ", inputs.Select(i => i.ClientType.ToDisplayString()))}) -> {(hasRet ? finalRet.ToDisplayString() : "void")}; call {(isTask ? asyncName : name)}({string.Join(", ", inputs.Select(i => i.ClientType.ToDisplayString()))}) instead.";

        if (!matches)
            code.Append(explicitHead).Append(" => throw new global::System.InvalidOperationException(\"").Append(mismatch.Replace("\"", "\\\"")).Append("\");");
        else if (isTask)
            code.Append(explicitHead).Append(" => ").Append(asyncName).Append('(').Append(contractArgs).Append(')').Append(isValueTask ? null : ".AsTask()").Append(';');
        // sync + firma igual: el metodo publico ya implementa el contrato de forma implicita.

        return true;
    }
}
