using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

[CollectionDefinition("Cluster", DisableParallelization = true)]
public sealed class ClusterCollection;

// Directorio propio del test dentro de la carpeta de salida (no en %TEMP%), borrado al final.
sealed class TestDirectory : IDisposable
{
    public TestDirectory()
    {
        Root = Path.Combine(AppContext.BaseDirectory, "raft-state-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string File => Path.Combine(Root, "raft.state");

    public void Dispose()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }
}

[Collection("Cluster")]
public class RaftStateStoreTest
{
    [Fact]
    public async Task MemoryStoreKeepsStateAcrossReuse()
    {
        var store = new MemoryRaftStateStore();
        store.Load(1, 7).Should().Be(default(HardState));

        store.Stage(1, 7, new HardState(3, 2));
        store.HasStaged.Should().BeTrue();
        await store.CommitAsync(CancellationToken.None);
        store.HasStaged.Should().BeFalse();

        // Lo staged sin commit no sobrevive: el "nuevo host" solo ve lo confirmado.
        store.Stage(1, 7, new HardState(4, 1));
        store.Load(1, 7).Should().Be(new HardState(3, 2));
        store.NextIncarnation().Should().Be(1);
        store.NextIncarnation().Should().Be(2);
    }

    [Fact]
    public async Task FileStoreRoundTripsAcrossReopen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(5, 2));
            store.Stage(1, 9, new HardState(1, 0));
            store.Stage(2, 0, new HardState(long.MaxValue, int.MaxValue));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(4, 4, new HardState(8, 1));
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.Load(1, 0).Should().Be(new HardState(5, 2));
        reopened.Load(1, 9).Should().Be(new HardState(1, 0));
        reopened.Load(2, 0).Should().Be(new HardState(long.MaxValue, int.MaxValue));
        reopened.Load(1, 1).Should().Be(default(HardState));
        reopened.Load(4, 4).Should().Be(default(HardState));
    }

    [Fact]
    public async Task IncarnationsIncreaseAcrossReopen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.NextIncarnation().Should().Be(1);
            store.NextIncarnation().Should().Be(2);
        }

        await using (var reopened = new FileRaftStateStore(dir.File))
        {
            reopened.NextIncarnation().Should().Be(3);
        }
    }

    [Fact]
    public async Task TornTailRecordIsIgnored()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(5, 1));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(1, 2, new HardState(9, 2));
            await store.CommitAsync(CancellationToken.None);
        }

        // Un corte a mitad del ultimo registro (5 bytes): quedan 3.
        byte[] bytes = File.ReadAllBytes(dir.File);
        File.WriteAllBytes(dir.File, bytes[..^2]);

        await using (var reopened = new FileRaftStateStore(dir.File))
        {
            reopened.Load(1, 0).Should().Be(new HardState(5, 1));
            reopened.Load(1, 2).Should().Be(default(HardState));

            // Lo nuevo tras el corte debe sobrevivir a otra reapertura: el tail roto no puede ocultarlo.
            reopened.Stage(1, 2, new HardState(10, 1));
            await reopened.CommitAsync(CancellationToken.None);
        }

        await using var again = new FileRaftStateStore(dir.File);
        again.Load(1, 2).Should().Be(new HardState(10, 1));
    }

    [Fact]
    public async Task CompactionOnOpenKeepsLatestPerPartition()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            for (long term = 1; term <= 50; term++)
            {
                store.Stage(1, 0, new HardState(term, 1));
                store.Stage(1, 1, new HardState(3, 1));
                await store.CommitAsync(CancellationToken.None);
            }
            for (int i = 0; i < 5; i++) store.NextIncarnation();
        }
        long before = new FileInfo(dir.File).Length;

        await using (var reopened = new FileRaftStateStore(dir.File))
        {
            reopened.Load(1, 0).Should().Be(new HardState(50, 1));
            reopened.Load(1, 1).Should().Be(new HardState(3, 1));
        }

        // Compactado: una encarnacion (2 bytes) y dos estados (5 bytes cada uno).
        new FileInfo(dir.File).Length.Should().Be(12);
        before.Should().BeGreaterThan(12);

        await using var last = new FileRaftStateStore(dir.File);
        last.NextIncarnation().Should().Be(6);
    }

    [Fact]
    public async Task ConcurrentCommitsCoalesce()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File);

        Task[] tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            store.Stage(1, i, new HardState(i + 1, 1));
            await store.CommitAsync(CancellationToken.None);
        })).ToArray();
        await Task.WhenAll(tasks);

        store.CommitCount.Should().BeGreaterThan(0).And.BeLessThan(8);
        for (int i = 0; i < 8; i++) store.Load(1, i).Should().Be(new HardState(i + 1, 1));
    }
}
