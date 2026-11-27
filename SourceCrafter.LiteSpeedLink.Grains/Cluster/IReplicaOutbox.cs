using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Salida de una replica, llamada desde su executor. En cada drenaje, <see cref="Stage"/> llega antes que cualquier
/// <see cref="Send"/> de ese drenaje: quien envia debe hacer durable lo staged antes de sacar los mensajes del host.
/// </summary>
public interface IReplicaOutbox
{
    void Stage(int unit, int partition, HardState state);

    // toNodeId es el id de nodo Raft (indice de host + 1).
    void Send(int toNodeId, int unit, int partition, RaftMessage message);
}
