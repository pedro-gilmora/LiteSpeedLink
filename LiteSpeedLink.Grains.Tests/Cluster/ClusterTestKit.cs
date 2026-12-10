using System.Buffers;
using System.Buffers.Binary;
using System.Text;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;


namespace LiteSpeedLink.Grains.Tests;

public static class ClusterTestKit
{
    public const int TickIntervalMs = 10;

    public static RaftOptions Raft => new()
    {
        ElectionTimeoutMinMs = 300,
        ElectionTimeoutMaxMs = 600,
        HeartbeatIntervalMs = 50,
        LeaseMarginMs = 20,
    };

    // Sondea hasta que la condicion se cumple o vence el plazo (escalado por ClusterTime); nunca una espera fija.
    public static void Eventually(Func<bool> condition, int timeoutMs = 10_000)
    {
        timeoutMs = ClusterTime.Ms(timeoutMs);
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"Condition not met within {timeoutMs} ms.");
            }

            Thread.Sleep(5);
        }
    }

    public static byte[] Encode(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    public static long Decode(ReadOnlyMemory<byte> bytes) => BinaryPrimitives.ReadInt64LittleEndian(bytes.Span);
}

// Value y Shadow solo difieren a mitad de un handler: un Write que los ve distintos serializo un estado a medias.
// LastWritten (solo del test) guarda lo serializado por ultima vez desde esta activacion.
public sealed class CounterState
{
    public long Value;
    public long Shadow;
    public long LastWritten;

    // Bytes a cero tras Value y Shadow (Read los ignora): un estado que no cabe en un entry (PartitionMachine.MaxEntryBytes).
    public int Padding;
}

public readonly struct CounterCodec : IStateCodec<CounterState>
{
    static int s_writes;
    static int s_torn;
    static long s_maxStep;

    public static int Writes => Volatile.Read(ref s_writes);

    public static int Torn => Volatile.Read(ref s_torn);

    // Mayor salto de Value entre dos Write seguidos de una misma activacion. Con handlers que suman 1, > 1 significa dos llamadas
    // grabadas en un mismo Flush. Una activacion nueva (cambio de epoch) parte de lo comprometido, asi que vale tambien tras eleccion.
    public static long MaxStep => Volatile.Read(ref s_maxStep);

    public static void Reset()
    {
        Volatile.Write(ref s_writes, 0);
        Volatile.Write(ref s_torn, 0);
        Volatile.Write(ref s_maxStep, 0);
    }

    public static CounterState Create() => new();

    public static void Write(IBufferWriter<byte> writer, CounterState state)
    {
        Interlocked.Increment(ref s_writes);
        long value = state.Value;
        long shadow = state.Shadow;
        if (value != shadow)
        {
            Interlocked.Increment(ref s_torn);
        }

        long step = value - state.LastWritten;
        state.LastWritten = value;
        long max;
        while (step > (max = Volatile.Read(ref s_maxStep)) && Interlocked.CompareExchange(ref s_maxStep, step, max) != max)
        {
        }

        Span<byte> span = writer.GetSpan(16);
        BinaryPrimitives.WriteInt64LittleEndian(span, value);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], shadow);
        writer.Advance(16);
        if (state.Padding > 0)
        {
            writer.GetSpan(state.Padding)[..state.Padding].Clear();
            writer.Advance(state.Padding);
        }
    }

    public static CounterState Read(ReadOnlySpan<byte> data)
    {
        long value = BinaryPrimitives.ReadInt64LittleEndian(data);
        return new() { Value = value, Shadow = BinaryPrimitives.ReadInt64LittleEndian(data[8..]), LastWritten = value };
    }
}

// Clave cuyo GetHashCode lanza con valores negativos: hace fallar la admision dentro del executor.
public readonly record struct ThrowingKey(long Value)
{
    public override int GetHashCode() => Value < 0 ? throw new InvalidOperationException("Poisoned key.") : Value.GetHashCode();
}

public readonly struct ThrowingKeyCodec : IKeyCodec<ThrowingKey>
{
    public static void Write(IBufferWriter<byte> writer, ThrowingKey key) => LongCodec.Write(writer, key.Value);

    public static ThrowingKey Read(ref ReadOnlySpan<byte> source) => new(LongCodec.Read(ref source));
}

// Clave string como la escribe MemoryPack: longitud -1 = null (lo que un cliente puede enviar en el hueco de la clave).
public readonly struct NullableStringCodec : IKeyCodec<string>
{
    public static void Write(IBufferWriter<byte> writer, string key)
    {
        if (key is null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), -1);
            writer.Advance(4);
            return;
        }

        int length = Encoding.UTF8.GetByteCount(key);
        Span<byte> span = writer.GetSpan(4 + length);
        BinaryPrimitives.WriteInt32LittleEndian(span, length);
        Encoding.UTF8.GetBytes(key, span[4..]);
        writer.Advance(4 + length);
    }

    public static string Read(ref ReadOnlySpan<byte> source)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(source);
        source = source[4..];
        if (length < 0) return null!;
        string key = Encoding.UTF8.GetString(source[..length]);
        source = source[length..];
        return key;
    }
}

public sealed class ReplicaTestCluster(PartitionOptions? options = null, LogReplayer<long>? replayer = null) : ReplicaTestCluster<long, LongCodec>(options, replayer);

// Tres replicas de una particion cableadas en memoria: el outbox entrega directo a la cola de la replica destino y un timer de
// TickIntervalMs hace Tick a todas. Cut(id) aisla un nodo en ambos sentidos.
public class ReplicaTestCluster<TKey, TCodec> : IAsyncDisposable
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    public const int Unit = 0;
    public const int Partition = 5;
    static readonly int[] Voters = [1, 2, 3];

    readonly int[] _cut = new int[Voters.Length + 1];
    readonly Timer _ticker;
    int _faults;

    public ReplicaTestCluster(PartitionOptions? options = null, LogReplayer<TKey>? replayer = null)
    {
        Stores = new MemoryRaftStateStore[Voters.Length];
        Replicas = new PartitionReplica<TKey, TCodec, CounterState, CounterCodec>[Voters.Length];
        for (int i = 0; i < Voters.Length; i++)
        {
            Stores[i] = new MemoryRaftStateStore();
            Replicas[i] = new(Unit, Partition, i + 1, Voters, ClusterTestKit.Raft, options ?? new PartitionOptions(), Stores[i], new Outbox(this, i + 1),
                publishesEvents: true, replayer: replayer);
            Replicas[i].Faulted += _ => Interlocked.Increment(ref _faults);
        }

        _ticker = new Timer(_ =>
        {
            foreach (var replica in Replicas)
            {
                replica.Tick();
            }
        }, null, ClusterTestKit.TickIntervalMs, ClusterTestKit.TickIntervalMs);
    }

    public MemoryRaftStateStore[] Stores { get; }

    public PartitionReplica<TKey, TCodec, CounterState, CounterCodec>[] Replicas { get; }

    public int Faults => Volatile.Read(ref _faults);

    public PartitionReplica<TKey, TCodec, CounterState, CounterCodec> this[int id] => Replicas[id - 1];

    public void Cut(int id) => Volatile.Write(ref _cut[id], 1);

    public void Mend(int id) => Volatile.Write(ref _cut[id], 0);

    bool IsCut(int id) => Volatile.Read(ref _cut[id]) != 0;

    // Mayor termino staged o durable entre las replicas: si cambia entre dos lecturas hubo una eleccion entre medias.
    public long MaxTerm()
    {
        long term = 0;
        foreach (MemoryRaftStateStore store in Stores)
        {
            term = Math.Max(term, store.Load(Unit, Partition).CurrentTerm);
        }

        return term;
    }

    // Lider segun las instantaneas de las replicas no aisladas (0 si ninguno).
    public int Leader()
    {
        foreach (var replica in Replicas)
        {
            if (replica.IsLeader && !IsCut(replica.SelfId))
            {
                return replica.SelfId;
            }
        }

        return 0;
    }

    /// <summary>Reintenta en el lider hasta una respuesta final (Ok, Failed o Expired), con plazo.</summary>
    public async Task<(int Id, GrainReply Reply)> InvokeOnLeaderAsync(
        ulong client, TKey key, long seq, bool durable, GrainHandler<TKey, CounterState> handler, int timeoutMs = 10_000, ReadOnlyMemory<byte> args = default, int op = 0)
    {
        long deadline = Environment.TickCount64 + ClusterTime.Ms(timeoutMs);
        int probe = 0;
        while (Environment.TickCount64 < deadline)
        {
            int id = Leader();
            if (id == 0)
            {
                id = probe++ % Replicas.Length + 1;
            }

            GrainReply reply = await this[id].InvokeAsync(new CallRequest<TKey>(client, key, seq, seq - 1, durable), handler, args, default, op);
            if (reply.Status is CallStatus.Ok or CallStatus.Failed or CallStatus.Expired)
            {
                return (id, reply);
            }

            await Task.Delay(ClusterTestKit.TickIntervalMs);
        }

        throw new TimeoutException($"No final reply for client {client}, key {key}, seq {seq}.");
    }

    public async ValueTask DisposeAsync()
    {
        await _ticker.DisposeAsync();
        foreach (var replica in Replicas)
        {
            await replica.DisposeAsync();
        }
    }

    sealed class Outbox(ReplicaTestCluster<TKey, TCodec> cluster, int self) : IReplicaOutbox
    {
        public void Stage(int unit, int partition, HardState state) => cluster.Stores[self - 1].Stage(unit, partition, state);

        public void Send(int toNodeId, int unit, int partition, RaftMessage message)
        {
            if (!cluster.IsCut(self) && !cluster.IsCut(toNodeId))
            {
                cluster[toNodeId].Deliver(message);
            }
        }
    }
}