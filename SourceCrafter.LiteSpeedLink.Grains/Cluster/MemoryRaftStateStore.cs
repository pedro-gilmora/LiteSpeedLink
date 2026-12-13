using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Sin I/O: lo "durable" es lo que queda en el objeto. Reutilizarlo tras Crash en un nuevo GrainsHost simula reinicio con perdida de memoria.
public sealed class MemoryRaftStateStore : IRaftStateStore
{
    readonly object _lock = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _durable = new();
    readonly Dictionary<(int Unit, int Partition), HardState> _staged = new();
    long _incarnation;

    public long NextIncarnation()
    {
        lock (_lock) return ++_incarnation;
    }

    public HardState Load(int unit, int partition)
    {
        lock (_lock)
        {
            if (_staged.TryGetValue((unit, partition), out var staged)) return staged;
            return _durable.TryGetValue((unit, partition), out var state) ? state : default;
        }
    }

    public void Stage(int unit, int partition, HardState state)
    {
        RaftStateValidation.Validate(unit, partition, state);
        lock (_lock)
        {
            RaftStateValidation.CheckSuccessor(_staged, _durable, unit, partition, state);
            _staged[(unit, partition)] = state;
        }
    }

    public bool HasStaged
    {
        get { lock (_lock) return _staged.Count > 0; }
    }

    // Caida simulada: lo staged sin commit se pierde, como en un proceso real; lo durable y la encarnacion quedan.
    public void Crash()
    {
        lock (_lock) _staged.Clear();
    }

    public ValueTask CommitAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            foreach (var entry in _staged) _durable[entry.Key] = entry.Value;
            _staged.Clear();
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
