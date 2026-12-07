using Microsoft.Extensions.Logging;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

// Logs de nodos y clientes de grains: arranque, parada y cambios de lista en el momento; los problemas, sumados por segundo (sin coste en las
// llamadas: se leen los contadores que ya llevan las metricas). Solo con un logger en GrainsSetup.Logger o GrainsClient.Create.
internal static partial class GrainsLog
{
    [LoggerMessage(1, LogLevel.Information, "Grains node started: cluster {Cluster}, host {Self} of {Hosts}, epoch {Epoch}, {Units} unit(s).")]
    public static partial void Started(ILogger logger, string cluster, int self, int hosts, long epoch, int units);

    [LoggerMessage(2, LogLevel.Information, "Grains node stopping: host {Self} hands its leaderships over and closes.")]
    public static partial void Stopping(ILogger logger, int self);

    [LoggerMessage(3, LogLevel.Information, "Grains host list applied: epoch {Epoch}, {Hosts} host(s).")]
    public static partial void TopologyApplied(ILogger logger, long epoch, int hosts);

    [LoggerMessage(4, LogLevel.Critical, "Grains host stopped by a storage fault (fail-stop): check the disk under StatePath and restart the host.")]
    public static partial void Faulted(ILogger logger, Exception exception);

    [LoggerMessage(5, LogLevel.Error, "{Dead} grain partition(s) dead on this host after a replica failure loop; the other replicas serve them. Restart the host when convenient.")]
    public static partial void DeadPartitions(ILogger logger, int dead);

    [LoggerMessage(6, LogLevel.Warning, "{Count} grain replica(s) failed and were rebuilt in the last second.")]
    public static partial void ReplicaRebuilds(ILogger logger, long count);

    [LoggerMessage(7, LogLevel.Error, "{Count} Log-mode replay(s) did not reproduce the leader in the last second: a handler is not deterministic.")]
    public static partial void LogDivergences(ILogger logger, long count);

    [LoggerMessage(8, LogLevel.Warning, "Raft frames rejected in the last second: {Malformed} malformed, {Foreign} from another cluster or format, {Unidentified} from a certificate of no host.")]
    public static partial void RejectedFrames(ILogger logger, long malformed, long foreign, long unidentified);

    [LoggerMessage(9, LogLevel.Warning, "{Count} grain call(s) rejected in the last second (another cluster, unknown unit or malformed body).")]
    public static partial void RejectedCalls(ILogger logger, long count);

    [LoggerMessage(10, LogLevel.Warning, "{Count} host list(s) did not follow the current one and were ignored.")]
    public static partial void RejectedTopologies(ILogger logger, long count);

    [LoggerMessage(11, LogLevel.Warning, "{Count} grain snapshot upload(s) failed in the last second; they are retried.")]
    public static partial void ExportFailures(ILogger logger, long count);

    [LoggerMessage(12, LogLevel.Warning, "Raft frames to host {Peer} in the last second: {Failed} failed, {Timeouts} timed out, {Dropped} dropped (queue full).")]
    public static partial void PeerTrouble(ILogger logger, int peer, long failed, long timeouts, long dropped);

    [LoggerMessage(13, LogLevel.Warning, "Grains client lost {Count} host connection(s) in the last second.")]
    public static partial void HostsLost(ILogger logger, long count);

    [LoggerMessage(14, LogLevel.Information, "Grains client saw {Count} leader change(s) in the last second.")]
    public static partial void Failovers(ILogger logger, long count);

    // Diferencia con la lectura anterior (y la guarda).
    public static long Delta(long now, ref long last)
    {
        long delta = now - last;
        last = now;
        return delta;
    }
}
