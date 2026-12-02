using System.Text;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

[Collection("Cluster")]
public class PartitionReplicaTest
{
    static readonly TimeSpan Wait = ClusterTime.Of(TimeSpan.FromSeconds(10));

    static readonly GrainHandler<long, CounterState> Increment = (call, args, token) =>
    {
        call.State.Value++;
        call.State.Shadow = call.State.Value;
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
    };

    static readonly GrainHandler<long, CounterState> ReadValue = (call, args, token) =>
        ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));

    static long ValueOf(KeyRead read) => read.Found ? CounterCodec.Read(read.State.Span).Value : 0;

    // [ReadOnly] (spec 6.12): una lectura linealizable solo la sirve el lider con lease y solo con lo comprometido, nunca con un [Durable]
    // ya ejecutado cuyo commit no llego.
    [Fact]
    public async Task LinearizableReadSeesOnlyCommittedState()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        KeyRead read = await cluster[leader].ReadAsync(5, 0);
        read.Reply.Status.Should().Be(CallStatus.Ok);
        ValueOf(read).Should().Be(1);

        int follower = leader % 3 + 1;
        KeyRead refused = await cluster[follower].ReadAsync(5, 0);
        refused.Reply.Status.Should().Be(CallStatus.NotLeader);
        refused.Reply.LeaderHint.Should().Be(leader);

        foreach (var replica in cluster.Replicas.Where(r => r.SelfId != leader)) cluster.Cut(replica.SelfId);
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> tracked = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            executed.TrySetResult();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
        };

        Task<GrainReply> uncommitted = cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 2, 1, true), tracked, default, default).AsTask();
        await executed.Task.WaitAsync(Wait);
        KeyRead during = await cluster[leader].ReadAsync(5, 0);
        if (during.Reply.Status == CallStatus.Ok) ValueOf(during).Should().Be(1, "the second increment is not committed");
        uncommitted.IsCompleted.Should().BeFalse();
    }

    // Una replica sirve una lectura con antiguedad acotada mientras estuvo al dia dentro de la ventana, tambien sin lider; luego la niega.
    [Fact]
    public async Task StaleReadStopsAfterTheWindow()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        int follower = leader % 3 + 1;
        KeyRead fresh = default;
        Eventually(() => (fresh = cluster[follower].ReadAsync(5, 1000).GetAwaiter().GetResult()).Reply.Status == CallStatus.Ok && ValueOf(fresh) == 1);

        cluster.Cut(follower);
        await Task.Delay(ClusterTime.Ms(800));
        (await cluster[follower].ReadAsync(5, 300)).Reply.Status.Should().NotBe(CallStatus.Ok);
        KeyRead wide = await cluster[follower].ReadAsync(5, 60_000);
        wide.Reply.Status.Should().Be(CallStatus.Ok);
        ValueOf(wide).Should().Be(1);
    }

    [Fact]
    public async Task ElectsAndServesInputAndDurable()
    {
        await using var cluster = new ReplicaTestCluster();

        // Un input responde Ok al grabarse bajo lease, antes del commit: su watermark aun no cubre su seq.
        var (leader, input) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: false, Increment);
        input.Status.Should().Be(CallStatus.Ok);
        input.Watermark.Should().BeLessThan(1);
        input.Result.IsEmpty.Should().BeTrue();

        // Un [Durable] responde tras aplicarse, con su resultado y watermark >= seq.
        GrainReply durable = await cluster[leader].InvokeAsync(new CallRequest<long>(1, 10, 2, 1, true), Increment, default, default);
        durable.Status.Should().Be(CallStatus.Ok);
        durable.Watermark.Should().BeGreaterThanOrEqualTo(2);
        Decode(durable.Result).Should().Be(2);
    }

    [Fact]
    public async Task CallsOnOneKeyNeverOverlapDifferentKeysDo()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        int inFlight = 0, maxInFlight = 0;
        GrainHandler<long, CounterState> tracked = async (call, args, token) =>
        {
            int now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, now);
            await Task.Yield();
            Thread.SpinWait(5_000);
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            Interlocked.Decrement(ref inFlight);
            return default;
        };

        // 4 clientes x 5 llamadas sobre la clave 1.
        long term = cluster.MaxTerm();
        await Task.WhenAll(Enumerable.Range(1, 4).Select(c => RunClientAsync(cluster, (ulong)c, 1, 5, tracked)));
        maxInFlight.Should().Be(1);
        var (_, value) = await cluster.InvokeOnLeaderAsync(98, 1, 1, durable: true, ReadValue);
        AssertFinal(Decode(value.Result), 20, cluster.MaxTerm() == term);

        // Claves 2 y 3: cada handler espera a que el otro haya entrado; solo terminan si se solapan.
        var entered = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        GrainHandler<long, CounterState> rendezvous = async (call, args, token) =>
        {
            int self = (int)call.Key - 2;
            entered[self].TrySetResult();
            await entered[1 - self].Task.WaitAsync(Wait);
            return default;
        };

        var replies = await Task.WhenAll(
            cluster.InvokeOnLeaderAsync(50, 2, 1, durable: true, rendezvous),
            cluster.InvokeOnLeaderAsync(50, 3, 1, durable: true, rendezvous));
        replies.Should().OnlyContain(r => r.Reply.Status == CallStatus.Ok);
    }

    [Fact]
    public async Task StateSerializedOncePerFlush()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);
        CounterCodec.Reset();

        int executions = 0;
        GrainHandler<long, CounterState> counted = (call, args, token) =>
        {
            Interlocked.Increment(ref executions);
            return Increment(call, args, token);
        };

        // 3 claves x 4 clientes x 5 llamadas: el turno por clave deja a lo sumo una llamada grabada por clave y Flush.
        long term = cluster.MaxTerm();
        await Task.WhenAll(
            from key in Enumerable.Range(1, 3)
            from client in Enumerable.Range(1, 4)
            select RunClientAsync(cluster, (ulong)client, key, 5, counted));
        bool stable = cluster.MaxTerm() == term;

        // Nunca dos llamadas grabadas en un mismo Flush (cada Write de una activacion sube Value en 1 como mucho) ni Writes de mas,
        // haya o no eleccion. Sin eleccion, exactamente un Write por llamada: ni el re-Flush de Advance ni el del Tick re-serializan.
        CounterCodec.MaxStep.Should().BeLessThanOrEqualTo(1);
        CounterCodec.Writes.Should().BeLessThanOrEqualTo(Volatile.Read(ref executions));
        if (stable)
        {
            CounterCodec.Writes.Should().Be(Volatile.Read(ref executions), "no election happened during the scenario");
        }

        for (int key = 1; key <= 3; key++)
        {
            var (_, value) = await cluster.InvokeOnLeaderAsync(98, key, 1, durable: true, ReadValue);
            AssertFinal(Decode(value.Result), 20, stable && cluster.MaxTerm() == term);
        }
    }

    // Snapshots serializados en el ThreadPool (spec 6.2) e instalados de vuelta en el executor de cada replica: sin fallos y todas al dia.
    [Fact]
    public async Task OffloadedSnapshotsKeepEveryReplicaConsistent()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { SnapshotEveryEntries = 4, AsyncSnapshotMinBytes = 0 });
        for (long seq = 1; seq <= 40; seq++)
        {
            var (_, reply) = await cluster.InvokeOnLeaderAsync(1, 5, seq, durable: true, Increment);
            Decode(reply.Result).Should().Be(seq);
        }

        foreach (var replica in cluster.Replicas)
        {
            Eventually(() => replica.ReadAsync(5, 10_000).GetAwaiter().GetResult() is { Reply.Status: CallStatus.Ok } read && ValueOf(read) == 40);
        }

        cluster.Faults.Should().Be(0);
    }

    [Fact]
    public async Task IdleActivationsAreEvictedButNotWhileRunning()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { ActivationIdleMs = 100 });
        var (leader, first) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: true, Increment);
        Decode(first.Result).Should().Be(1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> blocked = async (call, args, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            return await Increment(call, args, token);
        };

        // La clave 11 queda con su handler en curso; la 12 se usa despues, asi que cuando se desaloja la 11 ya paso su plazo y siguio.
        Task<GrainReply> running = cluster[leader].InvokeAsync(new CallRequest<long>(2, 11, 1, 0, true), blocked, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);
        await cluster.InvokeOnLeaderAsync(3, 12, 1, durable: true, Increment);
        Eventually(() => cluster[leader].Activations == 1);

        release.SetResult();
        GrainReply done = await running.WaitAsync(Wait);
        done.Status.Should().Be(CallStatus.Ok);
        Decode(done.Result).Should().Be(1);

        // La clave 10 se recrea de sus bytes comprometidos y todo acaba desalojado.
        var (_, again) = await cluster.InvokeOnLeaderAsync(1, 10, 2, durable: true, Increment);
        Decode(again.Result).Should().Be(2);
        Eventually(() => cluster.Replicas.All(r => r.Activations == 0));
    }

    [Fact]
    public async Task HandlerFailureKeepsMutationsAndIsFailed()
    {
        await using var cluster = new ReplicaTestCluster();
        GrainHandler<long, CounterState> failing = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            throw new InvalidOperationException("boom");
        };

        var (_, failed) = await cluster.InvokeOnLeaderAsync(1, 7, 1, durable: false, failing);
        failed.Status.Should().Be(CallStatus.Failed);
        Encoding.UTF8.GetString(failed.Result.Span).Should().Be("boom");
        failed.Watermark.Should().BeGreaterThanOrEqualTo(1);

        var (_, read) = await cluster.InvokeOnLeaderAsync(1, 7, 2, durable: true, ReadValue);
        read.Status.Should().Be(CallStatus.Ok);
        Decode(read.Result).Should().Be(1);
    }

    [Fact]
    public async Task FollowerAnswersNotLeaderWithHint()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 1, 1, durable: false, Increment);
        int follower = leader % 3 + 1;
        Eventually(() => cluster[follower].Leader == leader);

        GrainReply reply = await cluster[follower].InvokeAsync(new CallRequest<long>(2, 1, 1, 0, false), Increment, default, default);
        reply.Status.Should().Be(CallStatus.NotLeader);
        reply.LeaderHint.Should().Be(leader);
    }

    [Fact]
    public async Task LeadershipLossDuringHandlerNeverPublishesOk()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate.Task;
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            return default;
        };

        Task<GrainReply> pending = cluster[leader].InvokeAsync(new CallRequest<long>(1, 3, 1, 0, false), slow, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);

        // Lider aislado: pierde el lease y se retira mientras el handler sigue en curso; solo entonces termina el handler.
        cluster.Cut(leader);
        Eventually(() => !cluster[leader].IsLeader);
        gate.TrySetResult();

        GrainReply reply = await pending.WaitAsync(Wait);
        reply.Status.Should().BeOneOf(CallStatus.NotLeader, CallStatus.Electing);

        // La mutacion del handler abandonado nunca llega al estado: el nuevo lider lee la clave sin tocar.
        var (next, read) = await cluster.InvokeOnLeaderAsync(98, 3, 1, durable: true, ReadValue);
        next.Should().NotBe(leader);
        Decode(read.Result).Should().Be(0);
    }

    [Fact]
    public async Task ArgsStayValidAfterEarlyCompletion()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new[] { new TaskCompletionSource<byte[]>(), new TaskCompletionSource<byte[]>() };
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            if (call.ClientId == 1)
            {
                entered.TrySetResult();
                await gate.Task;
            }

            seen[call.ClientId - 1].TrySetResult(args.ToArray());
            return default;
        };

        // El llamador cancela con el handler en curso y reutiliza su buffer: el handler, que lee despues, ve los bytes originales.
        byte[] running = [1, 2, 3, 4];
        using var cts = new CancellationTokenSource();
        Task<GrainReply> cancelled = cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 1, 0, false), slow, running, cts.Token).AsTask();
        await entered.Task.WaitAsync(Wait);
        cts.Cancel();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        running.AsSpan().Fill(0xFF);
        gate.TrySetResult();
        (await seen[0].Task.WaitAsync(Wait)).Should().Equal(1, 2, 3, 4);

        // Cancelada antes de la admision: la copia se hace antes de que el llamador vea la cancelacion.
        byte[] early = [5, 6, 7];
        Task<GrainReply> abandoned = cluster[leader].InvokeAsync(new CallRequest<long>(2, 6, 1, 0, false), slow, early, new CancellationToken(true)).AsTask();
        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
        early.AsSpan().Fill(0xFF);
        (await seen[1].Task.WaitAsync(Wait)).Should().Equal(5, 6, 7);
    }

    [Fact]
    public async Task AdmissionFaultCompletesTheCaller()
    {
        await using var cluster = new ReplicaTestCluster<ThrowingKey, ThrowingKeyCodec>();
        GrainHandler<ThrowingKey, CounterState> increment = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            return default;
        };
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, new ThrowingKey(1), 1, durable: false, increment);

        // GetHashCode lanza dentro de Admit: la llamada aun no estaba en los pendientes y aun asi responde Electing(ElectionTimeoutMinMs).
        // Se reintenta solo si la respuesta es un rechazo normal (lider sin lease o cambiado), que no llega a hashear la clave.
        var poisoned = new CallRequest<ThrowingKey>(2, new ThrowingKey(-1), 1, 0, false);
        GrainReply reply = default;
        Eventually(() =>
        {
            int id = cluster.Leader() is > 0 and var current ? current : leader;
            reply = cluster[id].InvokeAsync(poisoned, increment, default, default).AsTask().WaitAsync(Wait).GetAwaiter().GetResult();
            return reply.Status == CallStatus.Electing && reply.RetryAfterMs == Raft.ElectionTimeoutMinMs && cluster.Faults == 1;
        });
        cluster.Faults.Should().Be(1);
    }

    [Fact]
    public async Task ExecutorFaultRaisesFaultedOnce()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate.Task;
            return default;
        };

        Task<GrainReply> pending = cluster[leader].InvokeAsync(new CallRequest<long>(1, 3, 1, 0, false), slow, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);

        // Un suscriptor que lanza no escapa del executor ni impide avisar a los demas (el contador del cluster va antes).
        cluster[leader].Faulted += _ => throw new InvalidOperationException("subscriber");
        cluster[leader].FaultInjection = static () => throw new InvalidOperationException("injected");

        GrainReply faulted = await pending.WaitAsync(Wait);
        faulted.Status.Should().Be(CallStatus.Electing);
        faulted.RetryAfterMs.Should().Be(Raft.ElectionTimeoutMinMs);

        // Mas trabajo en el executor tras el fallo (admisiones y el fin del handler): Faulted no vuelve a saltar.
        for (int seq = 1; seq <= 3; seq++)
        {
            GrainReply after = await cluster[leader].InvokeAsync(new CallRequest<long>(2, 4, seq, seq - 1, false), Increment, default, default);
            after.Status.Should().Be(CallStatus.Electing);
        }

        gate.TrySetResult();
        await cluster[leader].InvokeAsync(new CallRequest<long>(3, 4, 1, 0, false), Increment, default, default);
        cluster.Faults.Should().Be(1);

        // Las otras dos replicas siguen: eligen lider y sirven.
        var (next, reply) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: false, Increment);
        next.Should().NotBe(leader);
        reply.Status.Should().Be(CallStatus.Ok);
    }

    [Fact]
    public async Task SerializeNeverRacesARunningHandler()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);
        CounterCodec.Reset();

        // Muta en dos pasos con huecos: un Serialize durante el handler veria Value != Shadow.
        GrainHandler<long, CounterState> stepwise = async (call, args, token) =>
        {
            call.State.Value++;
            for (int i = 0; i < 3; i++)
            {
                await Task.Yield();
                Thread.SpinWait(2_000);
            }

            call.State.Shadow = call.State.Value;
            return default;
        };

        // Clave 1 lenta desde dos clientes; claves 20..23 rapidas fuerzan Flush continuos.
        var slow = Enumerable.Range(1, 2).Select(c => RunClientAsync(cluster, (ulong)c, 1, 15, stepwise));
        var fast = Enumerable.Range(20, 4).Select(k => RunClientAsync(cluster, 7, k, 15, Increment));
        long term = cluster.MaxTerm();
        await Task.WhenAll(slow.Concat(fast));

        CounterCodec.Torn.Should().Be(0);
        var (_, value) = await cluster.InvokeOnLeaderAsync(98, 1, 1, durable: true, ReadValue);
        AssertFinal(Decode(value.Result), 30, cluster.MaxTerm() == term);
    }

    // Sin eleccion durante el escenario el valor es exacto. Con eleccion, un input ya respondido Ok pudo perderse con su lote
    // (se recupera por replay del cliente, que este test no hace): solo se exige no pasarse.
    static void AssertFinal(long actual, long expected, bool stable)
    {
        if (stable)
        {
            actual.Should().Be(expected, "no election happened during the scenario");
        }
        else
        {
            actual.Should().BeLessThanOrEqualTo(expected, "an election may drop acknowledged inputs that the client does not replay here");
        }
    }

    static async Task RunClientAsync(ReplicaTestCluster cluster, ulong client, long key, int calls, GrainHandler<long, CounterState> handler)
    {
        for (long seq = 1; seq <= calls; seq++)
        {
            var (_, reply) = await cluster.InvokeOnLeaderAsync(client, key, seq, durable: false, handler);
            reply.Status.Should().Be(CallStatus.Ok);
        }
    }

    static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
