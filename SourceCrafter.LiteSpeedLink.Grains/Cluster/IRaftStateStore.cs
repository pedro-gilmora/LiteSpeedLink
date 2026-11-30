using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Estado duro de Raft (termino y voto) por particion, mas la encarnacion del host.
// Load devuelve lo staged si existe y, si no, lo durable: un voto staged sin commit ya es visible para una replica reconstruida.
public interface IRaftStateStore : IAsyncDisposable
{
    // Persistida y con fsync antes de devolverse; estrictamente creciente entre aperturas, empezando en 1.
    long NextIncarnation();

    HardState Load(int unit, int partition);

    // Lanza InvalidOperationException si rompe la invariante Raft frente a lo staged o durable (ver RaftStateValidation).
    void Stage(int unit, int partition, HardState state);

    bool HasStaged { get; }

    // Hace durable todo lo staged antes de la llamada; las llamadas concurrentes comparten flush.
    // Si falla, el almacen queda inutilizable (fail-stop): el llamador para el pump o hace fault del host; no reintenta en bucle.
    ValueTask CommitAsync(CancellationToken token);

    // Log Raft en disco (Durability = LocalLog). Por defecto no se guarda (Memory). Lo staged se escribe en el siguiente CommitAsync,
    // en orden, despues del estado duro; sync = fsync en ese commit (si no, el almacen lo hace en su intervalo).
    void StageEntries(int unit, int partition, long fromIndex, ReadOnlySpan<RaftEntry> entries, bool sync)
    {
    }

    void StageSnapshot(int unit, int partition, RaftSnapshot snapshot, bool sync)
    {
    }

    // Lo que habia en disco al abrir, entregado una sola vez; null si nada.
    RaftLog? LoadLog(int unit, int partition) => null;

    IReadOnlyCollection<(int Unit, int Partition)> PersistedPartitions => [];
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

    // Invariante Raft: el termino no retrocede y, dentro de un termino, un voto emitido no cambia. Llamar con el cerrojo del almacen tomado.
    public static void CheckSuccessor(Dictionary<(int Unit, int Partition), HardState> staged, Dictionary<(int Unit, int Partition), HardState> durable, int unit, int partition, HardState next)
    {
        if (!staged.TryGetValue((unit, partition), out var prev) && !durable.TryGetValue((unit, partition), out prev)) return;
        if (next.CurrentTerm < prev.CurrentTerm) throw new InvalidOperationException("El termino de Raft no puede retroceder.");
        if (next.CurrentTerm == prev.CurrentTerm && prev.VotedFor != 0 && next.VotedFor != prev.VotedFor)
            throw new InvalidOperationException("El voto de un termino ya emitido no puede cambiar.");
    }
}
