namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Transporte de tramas Raft entre hosts (una trama = un lote de <see cref="RaftWire"/>). Los indices son de host, no ids de nodo.
/// </summary>
public interface IRaftTransport
{
    // receive(fromHostIndex, frame): puede llamarse desde varios hilos a la vez; la trama solo es valida durante la llamada.
    void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive);

    // Lanza si falla. La trama solo es valida hasta que el ValueTask completa: el transporte copia si la retiene.
    ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token);
}
