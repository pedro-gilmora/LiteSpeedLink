using System.Diagnostics.Metrics;
using System.Globalization;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>Mismos valores que <c>HealthStatus</c> de ASP.NET: se convierte con un cast.</summary>
public enum GrainsHealthStatus
{
    Unhealthy = 0,
    Degraded = 1,
    Healthy = 2,
}

/// <summary>Resultado de <see cref="GrainsNode.CheckHealth"/>.</summary>
public readonly record struct GrainsHealth(GrainsHealthStatus Status, string Description);

/// <summary>
/// Metricas de los nodos y clientes de grains del proceso, en el <see cref="System.Diagnostics.Metrics.Meter"/> <see cref="MeterName"/>
/// (OpenTelemetry: <c>AddMeter(GrainsMetrics.MeterName)</c>; <c>dotnet-counters monitor --counters SourceCrafter.LiteSpeedLink.Grains</c>).
/// Todos los instrumentos son observables: leen al recogerse los contadores que nodos y clientes ya llevan, sin coste en las llamadas ni
/// si nadie escucha. Cada medida lleva <c>lsl.grains.cluster</c> (huella de genesis, hex) y <c>lsl.grains.host</c> (indice del host) o
/// <c>lsl.grains.client</c> (numero del cliente en el proceso). Un nodo entra al arrancar y sale al cerrarse; un cliente, al crearse y al
/// liberarse.
/// </summary>
public static class GrainsMetrics
{
    public const string MeterName = "SourceCrafter.LiteSpeedLink.Grains";

    sealed record Node(GrainsNode Value, KeyValuePair<string, object?>[] Tags);

    sealed record Client(GrainsClient Value, KeyValuePair<string, object?>[] Tags);

    static readonly object Gate = new();
    // Copias al registrar o quitar (raro); la recogida lee el array vigente sin cerrojo.
    static Node[] _nodes = [];
    static Client[] _clients = [];
    static int _lastClient;

    static readonly Meter Meter = Create();

    static Meter Create()
    {
        var meter = new Meter(MeterName);
        meter.CreateObservableGauge("lsl.grains.partitions.led", () => Nodes(static n => n.LedPartitions), "{partition}", "Partitions whose local replica leads now.");
        meter.CreateObservableGauge("lsl.grains.replicas.live", () => Nodes(static n => n.LiveReplicas), "{replica}", "Live replicas on the host.");
        meter.CreateObservableGauge("lsl.grains.partitions.dead", () => Nodes(static n => n.DeadPartitions), "{partition}",
            "Partitions dead on the host after a replica failure loop (the other replicas serve them; restart the host).");
        meter.CreateObservableGauge("lsl.grains.host.faulted", () => Nodes(static n => n.Fault is null ? 0 : 1), null,
            "1 when the host stopped on a storage fault (fail-stop; restart it).");
        meter.CreateObservableGauge("lsl.grains.subscriptions", () => Nodes(static n => n.Subscriptions), "{subscription}", "Open event subscriptions.");
        meter.CreateObservableCounter("lsl.grains.replica.rebuilds", () => Nodes(static n => n.ReplicaRebuilds), "{replica}", "Replicas that failed and were replaced.");
        meter.CreateObservableCounter("lsl.grains.log.divergences", () => Nodes(static n => n.LogDivergences), "{entry}",
            "Log-mode replays that did not reproduce the leader (a handler is not deterministic).");
        meter.CreateObservableCounter("lsl.grains.calls.rejected", () => Nodes(static n => n.RejectedCalls), "{call}",
            "Calls rejected: another cluster, unknown unit or malformed body.");
        meter.CreateObservableCounter("lsl.grains.frames.rejected", RejectedFrames, "{frame}",
            "Raft frames discarded, by reason: malformed, foreign_cluster or unidentified (certificate of no host).");
        meter.CreateObservableCounter("lsl.grains.messages.dropped", () => Nodes(static n => n.DroppedMessages), "{message}",
            "Well-formed Raft messages discarded (unknown unit, foreign partition, sender or target mismatch).");
        meter.CreateObservableCounter("lsl.grains.peer.sends", PeerSends, "{frame}",
            "Raft frames to each peer, by outcome: sent, dropped (queue full), failed, timeout or oversize.");
        meter.CreateObservableCounter("lsl.grains.snapshots.exported", () => Nodes(static n => n.ExportedSnapshots), "{snapshot}", "Snapshots uploaded to external storage.");
        meter.CreateObservableCounter("lsl.grains.snapshots.export_failures", () => Nodes(static n => n.FailedExports), "{snapshot}",
            "Snapshot uploads that failed (retried on the next round).");
        meter.CreateObservableCounter("lsl.grains.topologies.rejected", TopologiesRejected, "{topology}",
            "Host lists from FollowAsync that did not follow the current one.");
        meter.CreateObservableCounter("lsl.grains.client.hosts_lost", () => Clients(static c => c.HostsLost), "{connection}", "Client connections to a host lost.");
        meter.CreateObservableCounter("lsl.grains.client.failovers", () => Clients(static c => c.Failovers), "{failover}",
            "Leader changes seen by the client's replicated routers.");
        return meter;
    }

    internal static void Add(GrainsNode node)
    {
        var tags = new KeyValuePair<string, object?>[] { new("lsl.grains.cluster", Hex(node.ClusterId)), new("lsl.grains.host", node.SelfIndex) };
        lock (Gate)
        {
            if (Array.Exists(_nodes, n => n.Value == node)) return;
            Volatile.Write(ref _nodes, [.. _nodes, new Node(node, tags)]);
        }
    }

    internal static void Remove(GrainsNode node)
    {
        lock (Gate) Volatile.Write(ref _nodes, Array.FindAll(_nodes, n => n.Value != node));
    }

    internal static void Add(GrainsClient client)
    {
        lock (Gate)
        {
            var tags = new KeyValuePair<string, object?>[] { new("lsl.grains.cluster", Hex(client.ClusterId)), new("lsl.grains.client", ++_lastClient) };
            Volatile.Write(ref _clients, [.. _clients, new Client(client, tags)]);
        }
    }

    internal static void Remove(GrainsClient client)
    {
        lock (Gate) Volatile.Write(ref _clients, Array.FindAll(_clients, c => c.Value != client));
    }

    static string Hex(long cluster) => ((ulong)cluster).ToString("x16", CultureInfo.InvariantCulture);

    static KeyValuePair<string, object?>[] With(KeyValuePair<string, object?>[] tags, params KeyValuePair<string, object?>[] more) => [.. tags, .. more];

    static KeyValuePair<string, object?> Tag(string key, object value) => new(key, value);

    static IEnumerable<Measurement<T>> Nodes<T>(Func<GrainsNode, T> value) where T : struct
    {
        foreach (Node node in Volatile.Read(ref _nodes)) yield return new(value(node.Value), node.Tags);
    }

    static IEnumerable<Measurement<long>> Clients(Func<GrainsClient, long> value)
    {
        foreach (Client client in Volatile.Read(ref _clients)) yield return new(value(client.Value), client.Tags);
    }

    static IEnumerable<Measurement<long>> RejectedFrames()
    {
        foreach (Node node in Volatile.Read(ref _nodes))
        {
            yield return new(node.Value.MalformedFrames, With(node.Tags, Tag("reason", "malformed")));
            yield return new(node.Value.EpochMismatchFrames, With(node.Tags, Tag("reason", "foreign_cluster")));
            yield return new(node.Value.UnidentifiedFrames, With(node.Tags, Tag("reason", "unidentified")));
        }
    }

    static IEnumerable<Measurement<long>> PeerSends()
    {
        foreach (Node node in Volatile.Read(ref _nodes))
        {
            int hosts = node.Value.Topology.Count;
            for (int peer = 0; peer < hosts; peer++)
            {
                if (peer == node.Value.SelfIndex) continue;
                PeerSendStats stats = node.Value.PeerStats(peer);
                KeyValuePair<string, object?> to = Tag("lsl.grains.peer", peer);
                yield return new(stats.Sent, With(node.Tags, to, Tag("outcome", "sent")));
                yield return new(stats.Dropped, With(node.Tags, to, Tag("outcome", "dropped")));
                yield return new(stats.Failed, With(node.Tags, to, Tag("outcome", "failed")));
                yield return new(stats.Timeouts, With(node.Tags, to, Tag("outcome", "timeout")));
                yield return new(stats.OversizeFrames, With(node.Tags, to, Tag("outcome", "oversize")));
            }
        }
    }

    static IEnumerable<Measurement<long>> TopologiesRejected()
    {
        foreach (Node node in Volatile.Read(ref _nodes)) yield return new(node.Value.RejectedTopologies, node.Tags);
        foreach (Client client in Volatile.Read(ref _clients)) yield return new(client.Value.RejectedTopologies, client.Tags);
    }
}
