using System.Collections.Generic;
using System.Linq;
using System.Text;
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
/// <item>El <c>GrainsClient</c> (conexiones del cluster) lo pone quien crea el cliente: <c>new Link(...) { Grains = grains }</c>. Es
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

    public override int Priority => 0;

    public override void WriteConnectionChoice(in OperationDescriptor op, CodeWriter w)
    {
        var method = op.Method;

        // El id de operacion no se escribe aqui: GrainCallSite/PlacedCallSite lo reciben de LSL en GetRaw(Async) y es el que viaja.
        if (op.Unit.Contract.Symbol is { } contract
            && models.TryGetValue(contract, out var model) && model is { IsValid: true }
            && model.Operations.FirstOrDefault(o => SymbolEqualityComparer.Default.Equals(o.Method, method)) is { } routed)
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
