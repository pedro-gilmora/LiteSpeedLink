using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// Cliente de unidades del cluster: replicadas (<c>[Grain(Replicas = 3 o 5)]</c> en el contrato), cuyas operaciones van al lider de la
/// particion de su clave por un <c>GrainRouter</c>, y colocadas (<c>Replicas = 1</c> con <c>[GrainCluster]</c> en el cliente), que van
/// al dueno de la clave por un <c>PlacedRouter</c>; nunca por la conexion de LSL.
/// <list type="bullet">
/// <item>Solo se intercepta la eleccion de conexion: la expresion pasa a ser un <c>GrainCallSite</c>/<c>PlacedCallSite</c> con la misma
/// forma que <c>GetRaw(Async)</c>, asi que la llamada sigue usando el escritor y el lector de LSL y conserva su camino directo (sin
/// <c>async</c>). Las demas operaciones y unidades quedan byte a byte igual; sin <c>[GrainCluster]</c>, una unidad de un host tambien.</item>
/// <item>El <c>GrainsClient</c> (conexiones del cluster) lo pone quien crea el cliente: <c>new Link { Grains = grains }</c> si todas sus
/// unidades van al cluster (sin host ni puerto de LSL), <c>new Link(...) { Grains = grains }</c> si tambien tiene unidades de LSL. Es
/// <c>required</c>, asi que olvidarlo no compila; las conexiones son de quien lo crea y las comparten todos sus clientes. Los routers
/// se crean al asignarlo y se liberan con el cliente.</item>
/// </list>
/// </summary>
public sealed class GrainsClientWriter : LslClientWriter
{
    private const string ServiceUnitAttribute = "SourceCrafter.LiteSpeedLink.ServiceUnitAttribute<TService>";
    private const string Network = "global::SourceCrafter.LiteSpeedLink.Grains.Network.";
    private const string Cluster = "global::SourceCrafter.LiteSpeedLink.Grains.Cluster.";

    // Una instancia por contenedor y pasada: la cache no necesita bloqueos.
    private readonly Dictionary<ITypeSymbol, GrainModel?> models = new(SymbolEqualityComparer.Default);

    // Todas las unidades del cliente van al cluster: la conexion de LSL no se usa nunca (ver WriteConnection).
    private bool clusterOnly;

    public override int Priority => 0;

    /// <summary>
    /// Cliente cuyas unidades van todas al cluster: se crea con <c>new Link { Grains = grains }</c>, sin host, puerto ni certificado de
    /// LSL. <c>__connection</c> sigue existiendo (las clases de unidad la reciben y el contenedor la libera), pero ninguna llamada la usa y
    /// ningun transporte abre nada antes de su primera llamada.
    /// </summary>
    public override void WriteConnection(in ContainerDescriptor c, CodeWriter w)
    {
        if (!clusterOnly)
        {
            w.Append(w.Lower);
            return;
        }

        const string None = "new global::System.Net.IPEndPoint(global::System.Net.IPAddress.None, 0)";

        w.Append("// Todas las unidades van al cluster (Grains): esta conexion no se abre nunca.\nprivate readonly ").Append(c.ConnectionTypeFullName!)
            .Append(" __connection = new(").Append(c.Transport switch
            {
                LslTransport.Tcp => None + ", tls: global::SourceCrafter.LiteSpeedLink.TlsMode.None",
                LslTransport.Udp => None,
                LslTransport.Quic => "new global::System.Net.Quic.QuicClientConnectionOptions()",
                _ => "\"\""
            }).Append(");");
    }

    public override void WriteConnectionChoice(in OperationDescriptor op, CodeWriter w)
    {
        // El id de operacion no se escribe aqui: GrainCallSite/PlacedCallSite lo reciben de LSL en GetRaw(Async) y es el que viaja.
        if (Routed(op) is ({ } model, { } routed))
            w.Append(routed.StreamEvent is { } eventType
                ? Network + "GrainStreamCallSite.Of<" + model.KeyFullName + ", " + model.Field + "_Key, " + Wire.Name(eventType) + ">("
                    + w.Member(model.Field) + ", " + w.Local(Wire.Identifier(routed.Key.Name)) + ", " + model.Field + "_Event.Read, " + w.Lower + ")"
                : model.IsPlaced
                ? Network + "PlacedCallSite.Of(" + w.Member(model.Field) + ", " + w.Local(Wire.Identifier(routed.Key.Name)) + ", " + w.Lower + ")"
                : routed.ReadStalenessMs >= 0
                ? Network + "GrainCallSite.OfRead(" + w.Member(model.Field) + ", " + w.Local(Wire.Identifier(routed.Key.Name)) + ", "
                    + routed.ReadStalenessMs + ", " + w.Lower + ")"
                : Network + "GrainCallSite.Of(" + w.Member(model.Field) + ", " + w.Local(Wire.Identifier(routed.Key.Name)) + ", "
                    + (routed.Durable ? "true" : "false") + ", " + w.Lower + ")");
        else
            base.WriteConnectionChoice(op, w);
    }

    // Parametros con parentesis equilibrados: un tipo tupla ("(int X, int Y)", "List<(int, string)>") lleva los suyos.
    private static readonly Regex DirectWriter = new(@"\A\s*private static void (__Req\d+)\((global::System\.Buffers\.IBufferWriter<byte> __out(?:, (?>[^()]+|\((?<d>)|\)(?<-d>))*(?(d)(?!)))?)\)");

    /// <summary>
    /// Replicadas (formato 1): la clave ya viaja en la cabecera del router (<c>GrainWire</c>) y decide la particion, asi que la peticion no la
    /// repite (8 B con <c>long</c>, la cadena entera con <c>string</c>; por llamada, por replica y en el log). Mismo nombre y firma que el
    /// escritor de LSL, asi que la llamada no cambia; el host generado lee los args sin ella. Si LSL emitiera otra forma, lanza (SCLSL028)
    /// antes que generar un cliente que no casa con el host.
    /// </summary>
    public override void WriteRequestWriter(in OperationDescriptor op, CodeWriter w)
    {
        if (Routed(op) is not ({ IsPlaced: false }, { StreamEvent: null } routed))
        {
            w.Append(w.Lower);
            return;
        }

        var lower = w.Lower;
        var match = DirectWriter.Match(lower);
        var wire = op.Parameters.Where(p => p.OnWire).Select(p => p.Name).ToArray();

        if (!match.Success || !wire.SequenceEqual(routed.Wire.Select(p => p.Name)))
            throw new System.InvalidOperationException("Grains: LSL's request writer of '" + op.MethodName + "' does not have the expected shape (direct, one parameter per wire value).");

        w.Append("private static void ").Append(match.Groups[1].Value).Append("(").Append(match.Groups[2].Value).Append(")\n{\n");

        if (routed.Wire.Count > 1)
        {
            w.Append("    using var __s = ").Append(Wire.WriterPool).Append(".Rent(null);\n")
                .Append("    var __w = new ").Append(Wire.Writer).Append("<").Append(Wire.BufferWriter).Append(">(ref __out, __s);\n");

            for (var i = 0; i < routed.Wire.Count; i++)
                if (!SymbolEqualityComparer.Default.Equals(routed.Wire[i], routed.Key))
                    w.Append("    ").Append(Wire.Write(routed.Wire[i].Type, "__p" + i)).Append("\n");

            w.Append("    __w.Flush();\n");
        }

        w.Append("}");
    }

    private (GrainModel Model, ReplicatedOp Op)? Routed(in OperationDescriptor op)
    {
        var method = op.Method;

        return op.Unit.Contract.Symbol is { } contract
            && models.TryGetValue(contract, out var model) && model is { IsValid: true }
            && model.Operations.FirstOrDefault(o => SymbolEqualityComparer.Default.Equals(o.Method, method)) is { } routed
            ? (model, routed)
            : null;
    }

    public override void OnContainer(in ContainerDescriptor container, PartialOutput output)
    {
        var contracts = container.Symbol.GetAttributes()
            .Where(a => a.AttributeClass is { IsGenericType: true } ac && ac.ConstructedFrom.ToDisplayString() == ServiceUnitAttribute)
            .Select(a => a.AttributeClass!.TypeArguments[0])
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)
            .ToArray();

        // Dos contratos del cluster con el mismo nombre corto (A.ICounter, B.ICounter): sus miembros llevan el nombre completo.
        var clustered = GrainModel.PlacesGrains(container.Symbol);
        var shortNames = contracts.Where(c => GrainModel.IsReplicatedContract(c) || clustered && GrainModel.IsGrainContract(c))
            .GroupBy(GrainModel.UnitNameOf).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        List<GrainModel> routed = [];

        foreach (var contract in contracts)
        {
            var name = GrainModel.UnitNameOf(contract);
            var alias = shortNames.Contains(name)
                ? new string(contract.ToDisplayString().Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray())
                : name;

            models[contract] = GrainModel.ForClient(contract, container.Compilation, alias, container.Symbol, out var error);

            if (error is not null) output.ReportDiagnostic(error);

            if (models[contract] is { } model) routed.Add(model);
        }

        foreach (var d in GrainModel.CheckUnitIds(routed, container.Symbol)) output.ReportDiagnostic(d);

        // Las que chocan quedan invalidas (WriteConnectionChoice tampoco las enruta).
        routed.RemoveAll(m => !m.IsValid);

        // Cada operacion de una unidad valida lleva clave (LSLGR001): si todas las unidades estan enrutadas, ninguna llamada usa LSL.
        clusterOnly = routed.Count > 0 && routed.Count == contracts.Length;

        if (routed.Count == 0) return;

        // Los routers colocados no tienen nada que liberar (sin timer ni sesion).
        foreach (var model in routed.Where(m => m.IsReplicated)) output.AddDisposer(model.Field, true);

        output.AddSource((container.Namespace is { Length: > 0 } ns ? ns + "." : "") + container.ClassName + ".grains", Routers(container, routed));
    }

    private static string Routers(in ContainerDescriptor c, List<GrainModel> units)
    {
        StringBuilder code = new();

        code.Append("// <auto-generated/>\n#nullable enable annotations\n\n");

        if (c.Namespace is { Length: > 0 } ns) code.Append("namespace ").Append(ns).Append(";\n\n");

        code.Append("partial class ").Append(c.ClassName).Append("\n{\n    private ").Append(Network).Append("GrainsClient __grains = null!;\n");

        foreach (var u in units)
            code.Append("\n    private ").Append(u.IsPlaced ? Network + "PlacedRouter<" : Cluster + "GrainRouter<")
                .Append(u.KeyFullName).Append(", ").Append(u.Field).Append("_Key> ").Append(u.Field).Append(" = null!;\n");

        code.Append($$"""

                /// <summary>
                /// Conexiones del cluster para las unidades replicadas y colocadas: obligatorio al crear el cliente (<c>new ...(...) { Grains = grains }</c>).
                /// Es de quien lo crea, que lo libera despues de sus clientes; los routers de este cliente se crean aqui y se liberan con el.
                /// </summary>
                public required {{Network}}GrainsClient Grains
                {
                    get => __grains;
                    init
                    {
                        global::System.ArgumentNullException.ThrowIfNull(value);
                        __grains = value;

            """);

        foreach (var u in units)
        {
            if (u.IsPlaced)
                code.Append("            ").Append(u.Field).Append(" = value.Placed<").Append(u.KeyFullName).Append(", ").Append(u.Field).Append("_Key>(").Append(u.UnitId)
                    .Append(", ").Append(u.Partitions).Append(");\n");
            else
                code.Append("            ").Append(u.Field).Append(" = value.Router<").Append(u.KeyFullName).Append(", ").Append(u.Field).Append("_Key>(").Append(u.UnitId)
                    .Append(", ").Append(u.Partitions).Append(", ").Append(u.Replicas).Append(", new() { DedupRetentionMs = ").Append(GrainsHostWriter.DedupRetentionMs).Append(" });\n");
        }

        code.Append("        }\n    }\n");

        foreach (var u in units)
        {
            if (u.IsReplicated)
                code.Append($$"""

                        /// <summary>Cambio de lider de una particion de {{u.ContractName}} (ver <c>GrainRouter.Failover</c>).</summary>
                        public event global::System.Action<{{Cluster}}GrainFailover>? {{u.Alias}}Failover
                        {
                            add => {{u.Field}}.Failover += value;
                            remove => {{u.Field}}.Failover -= value;
                        }

                    """);

            Wire.KeyCodec(code, u.Field + "_Key", u.KeyType!);
            if (u.StreamEventType is { } eventType) Wire.EventCodec(code, u.Field + "_Event", eventType);
        }

        return code.Append("}\n").ToString().Replace("\r\n", "\n");
    }
}
