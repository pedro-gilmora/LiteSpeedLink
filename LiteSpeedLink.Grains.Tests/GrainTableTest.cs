using FluentAssertions;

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
            _disposal.TrySetResult();
        }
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

    [Fact]
    public async Task EnterAfterDisposeThrows()
    {
        var table = Table();
        await table.DisposeAsync();

        var enter = async () => { using var _ = await Enter(table, 1); };

        await enter.Should().ThrowAsync<ObjectDisposedException>();
        table.Count.Should().Be(0);
    }
}
