using System.Buffers;
using System.Buffers.Binary;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using Replica = SourceCrafter.LiteSpeedLink.Grains.Cluster.PartitionReplica<long, LiteSpeedLink.Grains.Tests.LongCodec, LiteSpeedLink.Grains.Tests.CounterState, LiteSpeedLink.Grains.Tests.CounterCodec>;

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

    // Sondea hasta que la condicion se cumple o vence el plazo; nunca una espera fija.
    public static void Eventually(Func<bool> condition, int timeoutMs = 10_000)
    {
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
public sealed class CounterState
{
    public long Value;
    public long Shadow;
}

public readonly struct CounterCodec : IStateCodec<CounterState>
{
    static int s_writes;
    static int s_torn;

    public static int Writes => Volatile.Read(ref s_writes);

    public static int Torn => Volatile.Read(ref s_torn);

    public static void Reset()
    {
        Volatile.Write(ref s_writes, 0);
        Volatile.Write(ref s_torn, 0);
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

        Span<byte> span = writer.GetSpan(16);
        BinaryPrimitives.WriteInt64LittleEndian(span, value);
        BinaryPrimitives.WriteInt64LittleEndian(span[8..], shadow);
        writer.Advance(16);
    }

    public static CounterState Read(ReadOnlySpan<byte> data) => new()
    {
        Value = BinaryPrimitives.ReadInt64LittleEndian(data),
        Shadow = BinaryPrimitives.ReadInt64LittleEndian(data[8..]),
    };
}

// Tres replicas de una particion cableadas en memoria: el outbox entrega directo a la cola de la replica destino y un timer de
// TickIntervalMs hace Tick a todas. Cut(id) aisla un nodo en ambos sentidos.
public sealed class ReplicaTestCluster : IAsyncDisposable
{
    public const int Unit = 0;
    public const int Partition = 5;
    static readonly int[] Voters = [1, 2, 3];

    readonly int[] _cut = new int[Voters.Length + 1];
    readonly Timer _ticker;
    int _faults;

    public ReplicaTestCluster()
    {
        Stores = new MemoryRaftStateStore[Voters.Length];
        Replicas = new Replica[Voters.Length];
        for (int i = 0; i < Voters.Length; i++)
        {
            Stores[i] = new MemoryRaftStateStore();
            Replicas[i] = new Replica(Unit, Partition, i + 1, Voters, ClusterTestKit.Raft, new PartitionOptions(), Stores[i], new Outbox(this, i + 1));
            Replicas[i].Faulted += _ => Interlocked.Increment(ref _faults);
        }

        _ticker = new Timer(_ =>
        {
            foreach (Replica replica in Replicas)
            {
                replica.Tick();
            }
        }, null, ClusterTestKit.TickIntervalMs, ClusterTestKit.TickIntervalMs);
    }

    public MemoryRaftStateStore[] Stores { get; }

    public Replica[] Replicas { get; }

    public int Faults => Volatile.Read(ref _faults);

    public Replica this[int id] => Replicas[id - 1];

    public void Cut(int id) => Volatile.Write(ref _cut[id], 1);

    bool IsCut(int id) => Volatile.Read(ref _cut[id]) != 0;

    // Lider segun las instantaneas de las replicas no aisladas (0 si ninguno).
    public int Leader()
    {
        foreach (Replica replica in Replicas)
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
        ulong client, long key, long seq, bool durable, GrainHandler<long, CounterState> handler, int timeoutMs = 10_000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        int probe = 0;
        while (Environment.TickCount64 < deadline)
        {
            int id = Leader();
            if (id == 0)
            {
                id = probe++ % Replicas.Length + 1;
            }

            GrainReply reply = await this[id].InvokeAsync(new CallRequest<long>(client, key, seq, seq - 1, durable), handler, default, default);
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
        foreach (Replica replica in Replicas)
        {
            await replica.DisposeAsync();
        }
    }

    sealed class Outbox(ReplicaTestCluster cluster, int self) : IReplicaOutbox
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
