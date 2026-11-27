using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Estado duro de Raft (termino y voto) por particion, mas la encarnacion del host.
// Load devuelve lo staged si existe y, si no, lo durable: un voto staged sin commit ya es visible para una replica reconstruida.
public interface IRaftStateStore : IAsyncDisposable
{
    // Persistida y con fsync antes de devolverse; estrictamente creciente entre aperturas, empezando en 1.
    long NextIncarnation();

    HardState Load(int unit, int partition);

    void Stage(int unit, int partition, HardState state);

    bool HasStaged { get; }

    // Hace durable todo lo staged antes de la llamada; las llamadas concurrentes comparten flush.
    // Si falla, el almacen queda inutilizable (fail-stop): el llamador para el pump o hace fault del host; no reintenta en bucle.
    ValueTask CommitAsync(CancellationToken token);
}

internal static class RaftStateValidation
{
    public static void Validate(int unit, int partition, HardState state)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(unit);
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfNegative(state.CurrentTerm);
        ArgumentOutOfRangeException.ThrowIfNegative(state.VotedFor);
    }
}
