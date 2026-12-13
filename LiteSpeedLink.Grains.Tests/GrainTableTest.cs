using FluentAssertions;

using LiteSpeedLink.Grains.Tests.Persistence;

using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Grains.Tests;

public class GrainTableTest
{
    // Holgado: las simulaciones del mismo ensamblado saturan el pool y retrasan las continuaciones; solo alarga un fallo real.
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    sealed class Probe : IAsyncDisposable
    {
        readonly TaskCompletionSource _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _active, _maxActive;

        public int MaxConcurrency => Volatile.Read(ref _maxActive);
        public bool Disposed => _disposal.Task.IsCompleted;
        public Task Disposal => _disposal.Task;

        public void Enter()
        {
            int active = Interlocked.Increment(ref _active), max;
            while (active > (max = Volatile.Read(ref _maxActive)) && Interlocked.CompareExchange(ref _maxActive, active, max) != max) { }
        }

        public void Exit() => Interlocked.Decrement(ref _active);

        // Cede antes de marcar: comprueba que DisposeAsync de la tabla espera la liberacion asincrona.
        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            await Hold;
            _disposal.TrySetResult();
        }

        public Task Hold { get; init; } = Task.CompletedTask;
    }

    sealed class SyncProbe : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    static GrainTable<long, Probe> Table(int idleTimeoutMs = 900_000, int turnTimeoutMs = 30_000) => new(idleTimeoutMs, turnTimeoutMs);

    static ValueTask<GrainTurn<Probe>> Enter(GrainTable<long, Probe> table, long key, bool exclusive = true, CancellationToken token = default)
        => table.EnterAsync(key, 0, static _ => new Probe(), exclusive, token);

    [Fact]
    public async Task SameKeyReturnsTheSameInstance()
    {
        await using var table = Table();
        Probe first, second;

        using (var turn = await Enter(table, 1)) first = turn.Grain;
        using (var turn = await Enter(table, 1)) second = turn.Grain;

        second.Should().BeSameAs(first);
        table.Count.Should().Be(1);
    }

    [Fact]
    public async Task CallsOnOneKeyNeverOverlap()
    {
        await using var table = Table();

        await Task.WhenAll(Enumerable.Range(0, 100).Select(async _ =>
        {
            using var turn = await Enter(table, 1);
            turn.Grain.Enter();
            await Task.Delay(1);
            turn.Grain.Exit();
        }));

        using var last = await Enter(table, 1);
        last.Grain.MaxConcurrency.Should().Be(1);
    }

    [Fact]
    public async Task DifferentKeysRunInParallel()
    {
        await using var table = Table();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task Hold(long key, TaskCompletionSource entered)
        {
            using var turn = await Enter(table, key);
            entered.SetResult();
            await release.Task;
        }

        var holders = Task.WhenAll(Hold(1, entered1), Hold(2, entered2));

        await Task.WhenAll(entered1.Task, entered2.Task).WaitAsync(Wait);
        release.SetResult();
        await holders.WaitAsync(Wait);
    }

    [Fact]
    public async Task NonExclusiveEntryIgnoresTheTurn()
    {
        await using var table = Table();
        using var held = await Enter(table, 1);

        using var shared = await Enter(table, 1, exclusive: false).AsTask().WaitAsync(Wait);

        shared.Grain.Should().BeSameAs(held.Grain);
    }

    [Fact]
    public async Task TurnTimeoutThrows()
    {
        await using var table = Table(turnTimeoutMs: 50);
        using var held = await Enter(table, 42);

        var second = async () => { using var _ = await Enter(table, 42); };

        await second.Should().ThrowAsync<TimeoutException>().WithMessage("*42*");
    }

    [Fact]
    public async Task TurnIsReleasedWhenTheBodyThrows()
    {
        await using var table = Table();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            using (await Enter(table, 1)) throw new InvalidOperationException();
        });

        using var next = await Enter(table, 1).AsTask().WaitAsync(Wait);
    }

    [Fact]
    public async Task CancelledWaitDoesNotPinTheActivation()
    {
        await using var table = Table(idleTimeoutMs: 1);
        using var cts = new CancellationTokenSource();
        var held = await Enter(table, 1);

        var waiter = Enter(table, 1, token: cts.Token).AsTask();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

        held.Dispose();
        await Task.Delay(20);

        // El temporizador de la tabla puede desalojar antes en una maquina cargada: se comprueba el resultado, no quien desaloja.
        table.EvictIdle();
        table.Count.Should().Be(0);
    }

    [Fact]
    public async Task IdleActivationIsEvictedAndDisposed()
    {
        await using var table = Table(idleTimeoutMs: 1);
        Probe first;
        using (var turn = await Enter(table, 1)) first = turn.Grain;
        await Task.Delay(20);

        table.EvictIdle();
        table.Count.Should().Be(0);

        await first.Disposal.WaitAsync(Wait);
        first.Disposed.Should().BeTrue();
        using var next = await Enter(table, 1);
        next.Grain.Should().NotBeSameAs(first);
    }

    [Fact]
    public async Task ActiveActivationIsNotEvicted()
    {
        await using var table = Table(idleTimeoutMs: 1);
        using var held = await Enter(table, 1);
        await Task.Delay(20);

        table.EvictIdle().Should().Be(0);
        table.Count.Should().Be(1);
    }

    [Fact]
    public async Task DisposeAsyncDisposesLiveInstances()
    {
        var table = Table();
        Probe first, second;
        using (var turn = await Enter(table, 1)) first = turn.Grain;
        using (var turn = await Enter(table, 2)) second = turn.Grain;

        await table.DisposeAsync();

        first.Disposed.Should().BeTrue();
        second.Disposed.Should().BeTrue();

        var syncTable = new GrainTable<long, SyncProbe>(900_000, 30_000);
        SyncProbe sync;
        using (var turn = await syncTable.EnterAsync(1L, 0, static _ => new SyncProbe(), true, default)) sync = turn.Grain;

        await syncTable.DisposeAsync();

        sync.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DisposeAsyncWaitsForTheRunningTurn()
    {
        var table = Table();
        var held = await Enter(table, 1);
        var shared = await Enter(table, 1, exclusive: false);

        var disposal = table.DisposeAsync().AsTask();
        await Task.Delay(100);
        disposal.IsCompleted.Should().BeFalse();

        held.Dispose();
        await Task.Delay(100);
        disposal.IsCompleted.Should().BeFalse();
        held.Grain.Disposed.Should().BeFalse();

        shared.Dispose();
        await disposal.WaitAsync(Wait);
        held.Grain.Disposed.Should().BeTrue();
    }

    // El servidor drena la tabla en segundo plano al parar y el contenedor la vuelve a liberar: la segunda llamada volvia al instante y la app
    // seguia (liberando sus servicios) con una llamada aun dentro.
    [Fact]
    public async Task ASecondDisposeAsyncWaitsForTheFirst()
    {
        var table = Table();
        var held = await Enter(table, 1);

        var first = table.DisposeAsync().AsTask();
        var second = table.DisposeAsync().AsTask();
        await Task.Delay(100);
        second.IsCompleted.Should().BeFalse("the first disposal is still waiting for the running turn");

        held.Dispose();
        await Task.WhenAll(first, second).WaitAsync(Wait);
        held.Grain.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task EnterAfterDisposeThrows()
    {
        var table = Table();
        await table.DisposeAsync();

        var enter = async () => { using var _ = await Enter(table, 1); };

        await enter.Should().ThrowAsync<ObjectDisposedException>();
        table.Count.Should().Be(0);
    }

    // Una llamada que choca con el cierre (aqui, la liberacion empieza mientras la llamada crea su instancia, y la llamada en curso de la
    // clave 1 la retiene) no se queda la instancia: la liberacion de la tabla la libera y la espera, como a las demas. Antes la llamada
    // la liberaba por su cuenta y la tabla terminaba con ese DisposeAsync aun en curso. La clave 0 cae detras del recorrido en curso
    // (cubeta anterior a la de la clave 1): la recoge la pasada siguiente.
    [Fact]
    public async Task AnInstanceCreatedDuringDisposalIsAwaitedByIt()
    {
        var table = Table();
        var held = await Enter(table, 1);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? disposal = null;
        Probe? late = null;

        var enter = async () =>
        {
            using var _ = await table.EnterAsync(0L, 0, _ =>
            {
                disposal = table.DisposeAsync().AsTask();
                return late = new Probe { Hold = hold.Task };
            }, true, default);
        };
        await enter.Should().ThrowAsync<ObjectDisposedException>();

        held.Dispose();
        await Task.Delay(100);
        disposal!.IsCompleted.Should().BeFalse("the late instance is still disposing");

        hold.SetResult();
        await disposal.WaitAsync(Wait);
        late!.Disposed.Should().BeTrue();
        held.Grain.Disposed.Should().BeTrue();
        table.Count.Should().Be(0);
    }

    /// <summary>Almacen en memoria que cuenta las lecturas y puede retenerlas o fallarlas.</summary>
    sealed class GatedStorage : IGrainStorage
    {
        readonly MemoryGrainStorage _inner = new();
        public readonly TaskCompletionSource ReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Gate;
        public int Reads, FailReads;

        public async ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key)
        {
            Interlocked.Increment(ref Reads);
            ReadStarted.TrySetResult();

            if (Gate is { } gate) await gate.Task;
            if (Interlocked.Decrement(ref FailReads) >= 0) throw new IOException("store down");

            return await _inner.ReadAsync(unit, key);
        }

        public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) => _inner.WriteAsync(unit, key, state, etag);

        public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => _inner.ClearAsync(unit, key, etag);
    }

    [Fact]
    public async Task PersistentStateIsReadOnceBeforeAnyCall()
    {
        await using var table = new GrainTable<long, Account>(900_000, 30_000);
        var storage = new GatedStorage { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await storage.WriteAsync("unit", BitConverter.GetBytes(1L), BitConverter.GetBytes(42L), null);

        var exclusive = Account.Enter(table, storage, "unit", 1).AsTask();
        var interleaved = Account.Enter(table, storage, "unit", 1, exclusive: false).AsTask();
        await storage.ReadStarted.Task.WaitAsync(Wait);
        await Task.Delay(50);

        // Ni la entrelazada entra antes de que el estado este leido, y despues no espera al turno de la exclusiva.
        exclusive.IsCompleted.Should().BeFalse();
        interleaved.IsCompleted.Should().BeFalse();

        storage.Gate.SetResult();
        using var first = await exclusive.WaitAsync(Wait);
        using var second = await interleaved.WaitAsync(Wait);

        first.Grain.Should().BeSameAs(second.Grain);
        first.Grain.State.State.Value.Should().Be(42);
        storage.Reads.Should().Be(1);
    }

    [Fact]
    public async Task FailedReadEvictsAndTheNextCallReadsAgain()
    {
        await using var table = new GrainTable<long, Account>(900_000, 30_000);
        var storage = new GatedStorage { FailReads = 1 };
        await storage.WriteAsync("unit", BitConverter.GetBytes(1L), BitConverter.GetBytes(42L), null);

        var failed = async () => { using var _ = await Account.Enter(table, storage, "unit", 1); };
        await failed.Should().ThrowAsync<IOException>();
        table.Count.Should().Be(0);

        using var next = await Account.Enter(table, storage, "unit", 1);
        next.Grain.State.State.Value.Should().Be(42);
        storage.Reads.Should().Be(2);
    }

    [Fact]
    public async Task ConflictedActivationIsRemovedWhenNoCallComesBack()
    {
        await using var table = new GrainTable<long, Account>(900_000, 30_000);
        var storage = new MemoryGrainStorage();
        Account grain;

        using (var turn = await Account.Enter(table, storage, "unit", 1))
        {
            grain = turn.Grain;
            await storage.WriteAsync("unit", BitConverter.GetBytes(1L), BitConverter.GetBytes(1L), null);
            await turn.Invoking(t => t.Grain.State.WriteStateAsync().AsTask()).Should().ThrowAsync<GrainStateConflictException>();
        }

        grain.Disposed.Should().BeTrue();

        // Sin esperar al plazo ocioso: la entrada desalojada sale en la siguiente pasada del temporizador.
        table.EvictIdle();
        table.Count.Should().Be(0);
    }

    /// <summary>
    /// A esta dentro (turno exclusivo), pierde por etag, captura el conflicto y vuelve a leer; B llega mientras el estado esta en
    /// conflicto. B desaloja, pero solo con el turno de A: nunca corren dos exclusivas de la clave a la vez y la instancia vieja se libera.
    /// </summary>
    [Fact]
    public async Task ConflictEvictionWaitsForTheRunningCall()
    {
        await using var table = new GrainTable<long, Account>(900_000, 30_000);
        var storage = new MemoryGrainStorage();
        var probe = new Probe();

        var a = await Account.Enter(table, storage, "unit", 1);
        probe.Enter();
        var old = a.Grain;

        await storage.WriteAsync("unit", BitConverter.GetBytes(1L), BitConverter.GetBytes(7L), null);
        await Assert.ThrowsAsync<GrainStateConflictException>(() => old.State.WriteStateAsync().AsTask());

        async Task<Account> CallB()
        {
            using var b = await Account.Enter(table, storage, "unit", 1);
            probe.Enter();
            probe.Exit();
            return b.Grain;
        }

        var callB = CallB();
        await Task.Delay(100);
        callB.IsCompleted.Should().BeFalse();

        // A se recupera dentro de su llamada: la decision de desalojar ya esta tomada y B sigue esperando el turno.
        await old.State.ReadStateAsync();
        old.State.State.Value.Should().Be(7);
        await Task.Delay(50);
        callB.IsCompleted.Should().BeFalse();

        probe.Exit();
        a.Dispose();

        var fresh = await callB.WaitAsync(Wait);
        fresh.Should().NotBeSameAs(old);
        fresh.State.State.Value.Should().Be(7);
        old.Disposed.Should().BeTrue();
        probe.MaxConcurrency.Should().Be(1);
        table.Count.Should().Be(1);
    }
}