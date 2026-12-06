using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// Unidades <c>[Grain]</c>:
/// <list type="bullet">
/// <item>Un host (<c>Replicas = 1</c>): un <c>GrainTable</c> por unidad en el contenedor; cada operacion entra en el turno de su clave
/// antes de la llamada (fuera del middleware y del reintento) y se resuelve con la instancia de esa clave.</item>
/// <item>Replicadas: un <c>GrainsNode</c> por contenedor (archivo <c>.grains</c>) con un handler por operacion, despachado por el id de
/// operacion de LSL. <c>StartGrainsAsync</c>/<c>StopGrainsAsync</c> (publicos, idempotentes) lo arrancan y paran; el <c>Start</c> del
/// host los llama por la costura de ciclo de vida (<c>AddStarter</c>/<c>AddStopper</c>: arranque antes de escuchar, parada antes de
/// liberar el contenedor). Sus operaciones LSL no se
/// sirven: el cliente generado las enruta al cluster.</item>
/// <item>Colocadas (<c>Replicas = 1</c> con <c>[GrainCluster]</c> en el contenedor): su <c>GrainTable</c> como en un host, y ademas el mismo
/// nodo las sirve por id de operacion, cada llamada en esa tabla; sus operaciones LSL se siguen sirviendo igual.</item>
/// </list>
/// El resto queda intacto.
/// </summary>
public sealed class GrainsHostWriter : LslHostWriter
{
    private const string Network = "global::SourceCrafter.LiteSpeedLink.Grains.Network.";
    private const string Cluster = "global::SourceCrafter.LiteSpeedLink.Grains.Cluster.";
    private const string Memory = "global::System.ReadOnlyMemory<byte>";

    // Una instancia por contenedor y pasada: la cache no necesita bloqueos.
    private readonly Dictionary<ITypeSymbol, GrainModel?> models = new(SymbolEqualityComparer.Default);

    // Ids de operacion que LSL da a cada operacion (OperationDescriptor.OpId, su FNV-1a de la firma, comprobado por SCLSL026). El
    // archivo .grains sale antes (OnContainer) y los referencia por constante; las constantes se escriben en WriteMembers, que LSL
    // emite despues de todas las operaciones.
    private readonly Dictionary<IMethodSymbol, long> opIds = new(SymbolEqualityComparer.Default);

    public override int Priority => 0;

    public override void WriteMembers(in ContainerDescriptor c, CodeWriter w)
    {
        base.WriteMembers(c, w);

        foreach (var model in Models(c))
        {
            if (model is { IsValid: true, IsReplicated: false })
                w.Line("private readonly global::SourceCrafter.LiteSpeedLink.GrainTable<" + model.KeyFullName + ", " + model.GrainFullName + "> "
                    + model.Field + " = new(" + model.IdleTimeoutMs + ", " + model.TurnTimeoutMs + ");");

            if (model is { IsValid: true, IsClustered: true })
                foreach (var op in model.Operations)
                {
                    // Sin el id de LSL no hay despacho correcto posible: lanza (SCLSL028) en vez de inventarlo.
                    if (!opIds.TryGetValue(op.Method, out var id))
                        throw new InvalidOperationException("LSL described no operation id for " + model.UnitName + "." + op.Method.Name + " before its members");

                    w.Line("private const int " + Handler(model, op) + "_Id = " + checked((int)id) + ";");
                }
        }
    }

    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        base.WriteBeforeCall(op, w);

        if (Valid(op, w) is not { IsReplicated: false } model) return;

        var key = op.Method.Parameters.First(GrainModel.IsKey).Name;
        var exclusive = !(model.Reentrant || GrainModel.IsInterleaved(op.Method));
        var host = w.Member("") is { Length: > 0 } self ? self.TrimEnd('.') : "this";
        // Persistente: la primera llamada de la activacion liga y lee su estado antes de entrar (archivo .persistence).
        var activate = model.IsPersistent ? ", static (__h, __k, __g) => __h." + model.Field + "_Activate(__k, __g)" : "";

        w.Using("__grain", w.Await(w.Member(model.Field) + ".EnterAsync(" + w.Local(key) + ", " + host + ", static __h => __h." + model.MemberCall
            + activate + ", " + (exclusive ? "true" : "false") + ", " + w.Token + ")"), false);
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        switch (Valid(op, w))
        {
            case null: base.WriteResolution(op, w); break;
            case { IsReplicated: false } placed:
                // Colocada: la operacion LSL se sirve igual (misma tabla) y el nodo la sirve tambien por su id.
                if (placed.IsPlaced) opIds[op.Method] = op.OpId;
                w.Append(w.Local("__grain") + ".Grain");
                break;
            // El estado vive en el cluster: servirla aqui la ejecutaria sin turno ni replicacion.
            case { } model:
                opIds[op.Method] = op.OpId;
                w.Append("(default(" + model.GrainFullName + ") ?? throw new global::System.NotSupportedException(\"" + model.UnitName
                    + " is a replicated grain: call it through the generated client (GrainsClient).\"))");
                break;
        }
    }

    public override void OnContainer(in ContainerDescriptor container, PartialOutput output)
    {
        List<GrainModel> valid = [];
        HashSet<ITypeSymbol> seen = new(SymbolEqualityComparer.Default);

        foreach (var service in container.Services)
        {
            if (service.Export.Symbol is not { } contract || !GrainModel.IsUnit(contract) || !seen.Add(contract)) continue;

            if (Model(contract, service, container) is not { } model)
            {
                foreach (var d in GrainModel.DurableOutsideReplication(contract)) output.ReportDiagnostic(d);
                continue;
            }

            foreach (var d in model.Diagnostics) output.ReportDiagnostic(d);

            if (model.IsValid) valid.Add(model);
        }

        // Las que chocan quedan invalidas: tampoco arrancan el nodo ni se tocan sus operaciones.
        foreach (var d in GrainModel.CheckUnitIds(valid.Where(m => m.IsClustered), container.Symbol)) output.ReportDiagnostic(d);

        valid.RemoveAll(m => !m.IsValid);

        List<GrainModel> persistent = [];

        foreach (var model in valid.Where(m => !m.IsReplicated))
        {
            // Start: la tabla drena sus llamadas antes de liberar el contenedor (sus singletons siguen vivos); el liberador de DI
            // cubre los demas caminos (DisposeAsync es idempotente).
            output.AddStopper("provider." + model.Field + ".DisposeAsync()", true);
            output.AddDisposer(model.Field, true);
            if (model is { IsPersistent: true, KeyType: not null }) persistent.Add(model);
        }

        if (persistent.Count > 0)
            output.AddSource((container.Namespace is { Length: > 0 } pns ? pns + "." : "") + container.ClassName + ".persistence", Persistence(container, persistent));

        var clustered = valid.Where(m => m.IsClustered).ToList();

        if (clustered.Count == 0) return;

        output.AddSource((container.Namespace is { Length: > 0 } ns ? ns + "." : "") + container.ClassName + ".grains", Node(container, clustered));
        // Start arranca el nodo antes de escuchar (el host ya sirve al aceptar) y lo para antes de liberar el contenedor; un arranque
        // fallido lo para. Se anade despues de las tablas: se para antes que ellas (orden inverso).
        output.AddStarter("provider.StartGrainsAsync(cancelToken)");
        output.AddStopper("provider.StopGrainsAsync()", true);
    }

    /// <summary>El archivo <c>.grains</c>: el nodo, su arranque y parada, y por unidad sus codecs y un handler por operacion.</summary>
    private static string Node(in ContainerDescriptor c, List<GrainModel> units)
    {
        StringBuilder code = new();

        code.Append("// <auto-generated/>\n#nullable enable annotations\n\n");

        if (c.Namespace is { Length: > 0 } ns) code.Append("namespace ").Append(ns).Append(";\n\n");

        code.Append($$"""
            partial class {{c.ClassName}}
            {
                private {{Network}}GrainsNode? __grains_node;

                // Serializa arranque y parada: los dos son idempotentes y nunca se cruzan.
                private readonly global::System.Threading.SemaphoreSlim __grains_gate = new(1, 1);

                /// <summary>
                /// Topologia, certificados y opciones del nodo de grains del cluster de este host; se llama en cada arranque del nodo. Por
                /// ejemplo, <c>new(GrainsSettings, certificate, clusterCa)</c> con <c>[JsonSetting&lt;GrainsOptions&gt;("Grains")]</c> en el
                /// contenedor.
                /// <para>
                /// <c>Start</c> (y <c>AddLiteSpeedLink</c>) arranca el nodo con <see cref="StartGrainsAsync"/> antes de escuchar y lo para con
                /// <see cref="StopGrainsAsync"/> antes de liberar el contenedor. Un host servido por <c>ServeAsync</c> (Kestrel) no pasa por
                /// <c>Start</c>: llamar a los dos desde <c>IHostApplicationLifetime</c> (<c>ApplicationStarted</c> y <c>ApplicationStopping</c>).
                /// </para>
                /// </summary>
                private partial {{Network}}GrainsSetup ConfigureGrains();

                /// <summary>Diagnostico: el nodo en marcha, o null antes de arrancar y despues de pararse.</summary>
                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Advanced)]
                public {{Network}}GrainsNode? GrainsNode => global::System.Threading.Volatile.Read(ref __grains_node);

                /// <summary>Arranca el nodo de grains del cluster (<see cref="ConfigureGrains"/>); si ya esta en marcha no hace nada.</summary>
                public async global::System.Threading.Tasks.Task StartGrainsAsync(global::System.Threading.CancellationToken token = default)
                {
                    await __grains_gate.WaitAsync(token).ConfigureAwait(false);

                    try
                    {
                        if (__grains_node is not null) return;

                        var __setup = ConfigureGrains() ?? throw new global::System.InvalidOperationException("ConfigureGrains() returned null.");
                        var __node = {{Network}}GrainsNode.Create(__setup.Options, __setup.Certificate, __setup.ClusterCa, __setup.Raft, __setup.Host);

                        try
                        {

            """);

        foreach (var u in units)
        {
            if (u.IsPlaced)
            {
                // (id de operacion de LSL, handler): cada handler entra en la GrainTable de la unidad, como la operacion LSL.
                code.Append("                __node.AddPlacedUnit(").Append(u.UnitId).Append(",\n                [\n");

                foreach (var op in u.Operations)
                    code.Append("                    new(").Append(Handler(u, op)).Append("_Id, ").Append(Handler(u, op)).Append("),\n");

                code.Append("                ]);\n");
                continue;
            }

            code.Append("                __node.AddUnit<").Append(u.KeyFullName).Append(", ").Append(u.Field).Append("_Key, ").Append(u.StateFullName).Append(", ")
                .Append(u.Field).Append("_State>(").Append(u.UnitId).Append(", new() { Partitions = ").Append(u.Partitions).Append(", Replicas = ").Append(u.Replicas)
                .Append(u.MaxReplicas == 0 ? "" : ", MaxReplicas = " + u.MaxReplicas)
                .Append(", Durability = ").Append(u.DurabilityExpression)
                .Append(u.Replication == 1 ? ", Replication = global::SourceCrafter.LiteSpeedLink.GrainReplication.Log" : "")
                .Append(u.EventType is null ? "" : ", PublishesEvents = true")
                .Append(" }, new() { DedupRetentionMs = ").Append(DedupRetentionMs).Append(" },\n                [\n");

            // (id de operacion de LSL, handler, [Durable][, [ReadOnly] y su MaxStalenessMs]): el nodo despacha por id; uno desconocido responde Failed.
            foreach (var op in u.Operations)
            {
                code.Append("                    new(").Append(Handler(u, op)).Append("_Id, ");
                if (op.StreamEvent is not null) code.Append("static (_, _, _) => throw new global::System.NotSupportedException(), ");
                else code.Append(Handler(u, op)).Append(", ");
                code.Append(op.Durable ? "true" : "false");
                if (op.StreamEvent is not null) code.Append(", Stream: true");
                if (op.ReadStalenessMs >= 0) code.Append(", ReadOnly: true, MaxStalenessMs: ").Append(op.ReadStalenessMs);
                code.Append("),\n");
            }

            code.Append("                ]);\n");
        }

        code.Append($$"""
                            if (__setup.Snapshots is { } __snapshots)
                            {
                                if (__setup.RestoreSnapshots) await __node.RestoreSnapshotsAsync(__snapshots).ConfigureAwait(false);
                                if (__setup.SnapshotExportMs > 0) __node.ExportSnapshotsTo(__snapshots, global::System.TimeSpan.FromMilliseconds(__setup.SnapshotExportMs));
                            }

                            await __node.StartAsync(token).ConfigureAwait(false);
                        }
                        catch
                        {
                            await __node.DisposeAsync().ConfigureAwait(false);
                            throw;
                        }

                        global::System.Threading.Volatile.Write(ref __grains_node, __node);
                    }
                    finally
                    {
                        __grains_gate.Release();
                    }
                }

                /// <summary>Para el nodo y espera a que se cierre; solo entonces <see cref="GrainsNode"/> pasa a null. Sin nodo no hace nada.</summary>
                public async global::System.Threading.Tasks.Task StopGrainsAsync()
                {
                    await __grains_gate.WaitAsync().ConfigureAwait(false);

                    try
                    {
                        if (__grains_node is not { } __node) return;

                        try
                        {
                            await __node.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            global::System.Threading.Volatile.Write(ref __grains_node, null);
                        }
                    }
                    finally
                    {
                        __grains_gate.Release();
                    }
                }

            """);

        foreach (var u in units)
        {
            if (u.IsPlaced) Placed(code, u);
            else Unit(code, u);
        }

        return code.Append("}\n").ToString().Replace("\r\n", "\n");
    }

    /// <summary>Fijado en compilacion en host y cliente (<c>PartitionOptions</c>/<c>GrainRouterOptions</c>): deben coincidir.</summary>
    internal const int DedupRetentionMs = 600_000;

    /// <summary>
    /// El archivo <c>.persistence</c>: por grain persistente, los codecs de clave y estado y su <c>_Activate</c>, que liga a la instancia un
    /// <c>PersistentState</c> de su clave sobre el <c>IGrainStorage</c> resuelto en compilacion (la tabla lo lee antes de la primera llamada).
    /// </summary>
    private static string Persistence(in ContainerDescriptor c, List<GrainModel> units)
    {
        StringBuilder code = new();

        code.Append("// <auto-generated/>\n#nullable enable annotations\n\n");

        if (c.Namespace is { Length: > 0 } ns) code.Append("namespace ").Append(ns).Append(";\n\n");

        code.Append("partial class ").Append(c.ClassName).Append("\n{");

        foreach (var u in units)
        {
            Wire.KeyCodec(code, u.Field + "_Key", u.KeyType!);
            Wire.StateCodec(code, u.Field + "_State", u.StateFullName);

            // La unidad en el almacen es el nombre completo del contrato: estable entre hosts y unico aunque dos contratos se llamen igual.
            code.Append($$"""

                    private global::SourceCrafter.LiteSpeedLink.PersistentState {{u.Field}}_Activate({{Wire.Name(u.KeyType!)}} key, {{u.GrainFullName}} grain)
                    {
                        var __key = new global::System.Buffers.ArrayBufferWriter<byte>(16);
                        {{u.Field}}_Key.Write(__key, key);
                        var __state = new global::SourceCrafter.LiteSpeedLink.PersistentState<{{u.StateFullName}}, {{u.Field}}_State>({{u.StorageCall}}, {{Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(u.ContractName, true)}}, __key.WrittenMemory);
                        ((global::SourceCrafter.LiteSpeedLink.IPersistentGrain<{{u.StateFullName}}>)grain).State = __state;
                        return __state;
                    }

                """);
        }

        return code.Append("}\n").ToString().Replace("\r\n", "\n");
    }

    private static string Handler(GrainModel u, ReplicatedOp op) => u.Field + "_" + op.Method.Name + "_" + op.Index;

    /// <summary>
    /// Unidad colocada: por operacion, el lector de la peticion de LSL (todos los parametros del cable, clave incluida), el escritor del
    /// resultado y un handler que entra en la <c>GrainTable</c> de la unidad (la misma activacion, turno y estado persistido que la
    /// operacion LSL) y devuelve la respuesta de <c>PlacedReply</c>. Si el grain lanza, el nodo responde Failed con el mensaje.
    /// </summary>
    private static void Placed(StringBuilder code, GrainModel u)
    {
        foreach (var op in u.Operations)
        {
            if (op.StreamEvent is not null) continue;
            var name = Handler(u, op);
            var wire = op.Wire.ToList();
            var single = wire.Count == 1;

            code.Append("\n    private static ").Append(single ? Wire.Name(wire[0].Type) : "(" + string.Join(", ", wire.Select(p => Wire.Name(p.Type))) + ")")
                .Append(' ').Append(name).Append("_Args(global::System.ReadOnlySpan<byte> source)\n    {\n")
                .Append("        using var __s = ").Append(Wire.ReaderPool).Append(".Rent(null);\n")
                .Append("        var __r = new ").Append(Wire.Reader).Append("(source, __s);\n");

            for (var i = 0; i < wire.Count; i++) code.Append("        var __a").Append(i).Append(" = ").Append(Wire.Read(wire[i].Type)).Append(";\n");

            code.Append("        return ").Append(single ? "__a0" : "(" + string.Join(", ", wire.Select((_, i) => "__a" + i)) + ")").Append(";\n    }\n");

            if (op.Result is { } result)
                code.Append("\n    private static void ").Append(name).Append("_Out(").Append(Wire.BufferWriter).Append(" writer, ").Append(Wire.Name(result)).Append(" value)\n    {\n")
                    .Append("        using var __s = ").Append(Wire.WriterPool).Append(".Rent(null);\n")
                    .Append("        var __w = new ").Append(Wire.Writer).Append('<').Append(Wire.BufferWriter).Append(">(ref writer, __s);\n")
                    .Append("        ").Append(Wire.Write(result, "value")).Append("\n        __w.Flush();\n    }\n");

            string Arg(IParameterSymbol p) =>
                SymbolEqualityComparer.Default.Equals(p, op.Token) ? "default" : single ? "__a" : "__a.Item" + (wire.IndexOf(p) + 1);

            var invoke = "__grain.Grain." + Wire.Identifier(op.Method.Name) + "(" + string.Join(", ", op.Method.Parameters.Select(Arg)) + ")";
            var exclusive = !(u.Reentrant || GrainModel.IsInterleaved(op.Method));
            var activate = u.IsPersistent ? ", static (__h, __k, __g) => __h." + u.Field + "_Activate(__k, __g)" : "";

            if (op.Awaitable) invoke = "await " + invoke + ".ConfigureAwait(false)";

            // Sin token: la llamada no se cancela a medias (a lo sumo una vez); el turno vence con TurnTimeoutMs.
            code.Append("\n    [global::System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(global::System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]\n")
                .Append("    private async global::System.Threading.Tasks.ValueTask<byte[]> ").Append(name).Append("(global::System.ReadOnlyMemory<byte> __args)\n    {\n")
                .Append("        var __a = ").Append(name).Append("_Args(__args.Span);\n")
                .Append("        using var __grain = await ").Append(u.Field).Append(".EnterAsync(").Append(Arg(op.Key)).Append(", this, static __h => __h.").Append(u.MemberCall)
                .Append(activate).Append(", ").Append(exclusive ? "true" : "false").Append(", default).ConfigureAwait(false);\n");

            if (op.Result is not null)
                code.Append("        var __result = ").Append(invoke).Append(";\n        return ").Append(Network).Append("PlacedReply.Of(__result, static (__o, __v) => ")
                    .Append(name).Append("_Out(__o, __v));\n    }\n");
            else
                code.Append("        ").Append(invoke).Append(";\n        return ").Append(Network).Append("PlacedReply.Empty;\n    }\n");
        }
    }

    private static void Unit(StringBuilder code, GrainModel u)
    {
        var call = Cluster + "GrainCall<" + u.KeyFullName + ", " + u.StateFullName + ">";
        // Cast de clase (no de interfaz): el miembro del proveedor puede estar tipado como el contrato.
        var state = "global::SourceCrafter.LiteSpeedLink.Grain<" + u.StateFullName + ">";

        Wire.KeyCodec(code, u.Field + "_Key", u.KeyType!);
        Wire.StateCodec(code, u.Field + "_State", u.StateFullName);
        if (u.EventType is { } eventType) Wire.EventCodec(code, u.Field + "_Event", eventType);

        foreach (var op in u.Operations)
        {
            var name = Handler(u, op);
            var args = op.Wire.Where(p => !SymbolEqualityComparer.Default.Equals(p, op.Key)).ToList();
            var isAsync = op.Awaitable || u.Disposal == 2;

            // Los args son la peticion de LSL (todos los parametros del cable, clave incluida); la clave sale de la llamada.
            if (args.Count > 0)
            {
                var tuple = args.Count == 1 ? Wire.Name(args[0].Type) : "(" + string.Join(", ", args.Select(p => Wire.Name(p.Type))) + ")";

                code.Append("\n    private static ").Append(tuple).Append(' ').Append(name).Append("_Args(global::System.ReadOnlySpan<byte> source)\n    {\n")
                    .Append("        using var __s = ").Append(Wire.ReaderPool).Append(".Rent(null);\n")
                    .Append("        var __r = new ").Append(Wire.Reader).Append("(source, __s);\n");

                List<string> values = [];

                for (var i = 0; i < op.Wire.Count; i++)
                {
                    var p = op.Wire[i];

                    if (SymbolEqualityComparer.Default.Equals(p, op.Key)) code.Append("        _ = ").Append(Wire.Read(p.Type)).Append(";\n");
                    else
                    {
                        code.Append("        var __a").Append(i).Append(" = ").Append(Wire.Read(p.Type)).Append(";\n");
                        values.Add("__a" + i);
                    }
                }

                code.Append("        return ").Append(values.Count == 1 ? values[0] : "(" + string.Join(", ", values) + ")").Append(";\n    }\n");
            }

            if (op.Result is { } result)
                code.Append("\n    private static ").Append(Memory).Append(' ').Append(name).Append("_Result(").Append(Wire.Name(result)).Append(" value)\n    {\n")
                    .Append("        var __buffer = new global::System.Buffers.ArrayBufferWriter<byte>(64);\n")
                    .Append("        using (var __s = ").Append(Wire.WriterPool).Append(".Rent(null))\n        {\n")
                    .Append("            var __w = new ").Append(Wire.Writer).Append("<global::System.Buffers.ArrayBufferWriter<byte>>(ref __buffer, __s);\n")
                    .Append("            ").Append(Wire.Write(result, "value")).Append("\n            __w.Flush();\n        }\n\n")
                    .Append("        // Copia exacta: el resultado queda guardado en el estado de dedup hasta retirarse.\n")
                    .Append("        return __buffer.WrittenSpan.ToArray();\n    }\n");

            var arguments = string.Join(", ", op.Method.Parameters.Select(p =>
                SymbolEqualityComparer.Default.Equals(p, op.Key) ? "__call.Key"
                : SymbolEqualityComparer.Default.Equals(p, op.Token) ? "__token"
                : args.Count == 1 ? "__a"
                : "__a.Item" + (args.IndexOf(p) + 1)));
            var invoke = "__grain." + Wire.Identifier(op.Method.Name) + "(" + arguments + ")";

            if (op.Awaitable) invoke = "await " + invoke + ".ConfigureAwait(false)";

            code.Append("\n    private ").Append(isAsync ? "async " : null).Append("global::System.Threading.Tasks.ValueTask<").Append(Memory).Append("> ").Append(name)
                .Append('(').Append(call).Append(" __call, ").Append(Memory).Append(" __args, global::System.Threading.CancellationToken __token)\n    {\n");

            if (args.Count > 0) code.Append("        var __a = ").Append(name).Append("_Args(__args.Span);\n");

            // Una instancia por llamada: el estado es la activacion viva de la replica; la instancia solo aporta comportamiento y
            // dependencias, y cualquier campo suyo seria estado sin replicar.
            code.Append("        var __grain = ").Append(u.MemberCall).Append(";\n")
                .Append("        var __state = (").Append(state).Append(")__grain;\n")
                .Append("        __state.State = __call.State;\n")
                .Append("        __state.Context = __call;\n");

            var publishes = u.EventType is not null && op.ReadStalenessMs < 0;
            if (publishes)
                code.Append("        var __eventGrain = (global::SourceCrafter.LiteSpeedLink.Grain<").Append(u.StateFullName).Append(", ")
                    .Append(u.EventFullName).Append(">)__grain;\n")
                    .Append("        var __events = new global::System.Collections.Generic.List<").Append(u.EventFullName).Append(">();\n")
                    .Append("        __eventGrain.PublishedEvents = __events;\n");
            code.Append("\n        try\n        {\n");

            var done = isAsync ? "" : "new(";
            var doneEnd = isAsync ? "" : ")";

            if (op.Result is not null)
                code.Append("            var __result = ").Append(invoke).Append(";\n            return ").Append(done).Append("__call.Replaying ? default : ").Append(name).Append("_Result(__result)").Append(doneEnd).Append(";\n");
            else
                code.Append("            ").Append(invoke).Append(";\n            return default;\n");

            code.Append("        }\n        finally\n        {\n            __call.State = __state.State;\n");

            if (publishes)
            {
                code.Append("            __eventGrain.PublishedEvents = null;\n");
                if (u.Disposal != 0) code.Append("            try\n            {\n");
                code.Append("            if (!__call.Replaying)\n            foreach (var __event in __events)\n            {\n")
                    .Append("                var __buffer = new global::System.Buffers.ArrayBufferWriter<byte>();\n")
                    .Append("                ").Append(u.Field).Append("_Event.Write(__buffer, __event);\n")
                    .Append("                __call.AddEvent(__buffer.WrittenSpan.ToArray());\n")
                    .Append("            }\n");
                if (u.Disposal != 0) code.Append("            }\n            finally\n            {\n");
            }

            if (u.Disposal == 2) code.Append("            await ((global::System.IAsyncDisposable)__grain).DisposeAsync().ConfigureAwait(false);\n");
            else if (u.Disposal == 1) code.Append("            ((global::System.IDisposable)__grain).Dispose();\n");
            if (publishes && u.Disposal != 0) code.Append("            }\n");

            code.Append("        }\n    }\n");
        }
    }

    private GrainModel? Valid(in OperationDescriptor op, CodeWriter w) =>
        op.Unit is { Contract.Symbol: { } contract, Service: { } service } && Model(contract, service, w.Container) is { IsValid: true } model ? model : null;

    private GrainModel? Model(ITypeSymbol contract, in ServiceDescriptor service, in ContainerDescriptor container)
    {
        if (!models.TryGetValue(contract, out var model)) models[contract] = model = GrainModel.Create(contract, service, container);

        return model;
    }

    /// <summary>Los modelos de las unidades <c>[Grain]</c> del contenedor, uno por contrato.</summary>
    private IEnumerable<GrainModel> Models(ContainerDescriptor c)
    {
        HashSet<ITypeSymbol> seen = new(SymbolEqualityComparer.Default);

        foreach (var service in c.Services)
            if (service.Export.Symbol is { } contract && GrainModel.IsUnit(contract) && seen.Add(contract) && Model(contract, service, c) is { } model)
                yield return model;
    }
}
