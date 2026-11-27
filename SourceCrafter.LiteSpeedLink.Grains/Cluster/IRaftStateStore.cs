using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Estado duro de Raft (termino y voto) por particion, mas la encarnacion del host.
// Load devuelve lo ultimo confirmado: lo staged sin CommitAsync no sobrevive a un reinicio.
public interface IRaftStateStore : IAsyncDisposable
{
    // Persistida y con fsync antes de devolverse; estrictamente creciente entre aperturas, empezando en 1.
    long NextIncarnation();

    HardState Load(int unit, int partition);

    void Stage(int unit, int partition, HardState state);

    bool HasStaged { get; }

    // Hace durable todo lo staged antes de la llamada; las llamadas concurrentes comparten flush.
    ValueTask CommitAsync(CancellationToken token);
}
