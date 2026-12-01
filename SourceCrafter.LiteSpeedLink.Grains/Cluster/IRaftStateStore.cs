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

    // CommitAsync partido para el pump: escribe lo staged (estado duro con fsync, log a la cache del SO) y devuelve true si queda el fsync
    // del log, que hace SyncLogAsync. Por defecto todo en CommitAsync.
    ValueTask<bool> WriteAsync(CancellationToken token)
    {
        ValueTask commit = CommitAsync(token);
        return commit.IsCompletedSuccessfully ? new(false) : Await(commit);

        static async ValueTask<bool> Await(ValueTask commit)
        {
            await commit.ConfigureAwait(false);
            return false;
        }
    }

    ValueTask SyncLogAsync(CancellationToken token) => default;

    // Tras cada fsync del log: (unidad, particion, indice, termino) ya durables en disco para cada particion escrita en el.
    void OnLogSynced(Action<int, int, long, long> callback)
    {
    }

    // Log Raft en disco (Durability = LocalLog). Por defecto no se guarda (Memory). Lo staged se escribe en el siguiente CommitAsync,
    // en orden, despues del estado duro; sync = fsync en ese commit (si no, el almacen lo hace en su intervalo).
    // KeepsLogs false: el almacen no guarda logs y una unidad LocalLog se comporta como Memory (su log no es autoritativo al reiniciar).
    bool KeepsLogs => false;

    void StageEntries(int unit, int partition, long fromIndex, ReadOnlySpan<RaftEntry> entries, bool sync)
    {
    }

    void StageSnapshot(int unit, int partition, RaftSnapshot snapshot, bool sync)
    {
    }

    // Confianza del log en disco de la particion (se escribe en orden con lo demas). LoadLog solo devuelve un log de fiar: uno que tiene
    // todo lo que la replica confirmo. reset: vacia el log y fija trusted (true: replica fresca, termino 0; false: aprendiz o unidad
    // Memory, cuyo log ya no es completo). Sin reset: el log pasa a ser de fiar (el aprendiz se puso al dia).
    void StageLogState(int unit, int partition, bool reset, bool trusted)
    {
    }

    // Copia nueva del log de fiar tal como quedara en disco (lo escrito mas lo staged), para una replica que arranca o se reconstruye;
    // null si no hay o no es de fiar.
    RaftLog? LoadLog(int unit, int partition) => null;

    // Particiones con log en disco al abrir.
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

// Diario de un log LocalLog: cada cambio se stagea en el almacen y queda escrito en el commit del pump, antes de los mensajes que lo siguen.
internal sealed class StoreJournal(IRaftStateStore store, int unit, int partition, bool sync) : IRaftLogJournal
{
    public void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries) => store.StageEntries(unit, partition, fromIndex, entries, sync);

    public void Restored(RaftSnapshot snapshot) => store.StageSnapshot(unit, partition, snapshot, sync);

    // El aprendiz salio de Recovering: su log en disco ya tiene todo lo que confirmara.
    public void Trust() => store.StageLogState(unit, partition, reset: false, trusted: true);
}