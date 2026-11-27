using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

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

        // Load ve lo staged (la replica reconstruida conserva su voto aunque aun no sea durable).
        store.Stage(1, 7, new HardState(4, 1));
        store.Load(1, 7).Should().Be(new HardState(4, 1));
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

        // Compactado: un frame = longitud (1) + CRC (4) + 12 bytes de registros (una encarnacion y dos estados).
        new FileInfo(dir.File).Length.Should().Be(17);
        before.Should().BeGreaterThan(12);

        await using var last = new FileRaftStateStore(dir.File);
        last.NextIncarnation().Should().Be(6);
    }

    [Fact]
    public async Task ConcurrentCommitsCoalesce()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File);

        for (int i = 0; i < 8; i++) store.Stage(1, i, new HardState(i + 1, 1));
        Task[] commits = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await store.CommitAsync(CancellationToken.None))).ToArray();
        await Task.WhenAll(commits);

        store.CommitCount.Should().Be(1);
        for (int i = 0; i < 8; i++) store.Load(1, i).Should().Be(new HardState(i + 1, 1));
    }

    [Fact]
    public async Task StageRacingCommitsReopenWithLastCommitted()
    {
        using var dir = new TestDirectory();
        const int keys = 8, rounds = 200;
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Task stagers = Task.WhenAll(Enumerable.Range(0, keys).Select(k => Task.Run(() =>
            {
                for (long term = 1; term <= rounds; term++) store.Stage(1, k, new HardState(term, 1));
            })));
            Task committers = Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
            {
                while (!stagers.IsCompleted) await store.CommitAsync(CancellationToken.None);
            })));
            await Task.WhenAll(stagers, committers);

            await store.CommitAsync(CancellationToken.None);
            store.HasStaged.Should().BeFalse();
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        for (int k = 0; k < keys; k++) reopened.Load(1, k).Should().Be(new HardState(rounds, 1));
    }

    [Fact]
    public async Task StagedVoteIsVisibleToLoad()
    {
        var memory = new MemoryRaftStateStore();
        memory.Stage(2, 0, new HardState(7, 3));
        memory.Load(2, 0).Should().Be(new HardState(7, 3));
        await memory.CommitAsync(CancellationToken.None);
        memory.Stage(2, 0, new HardState(8, 1));
        memory.Load(2, 0).Should().Be(new HardState(8, 1));

        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(2, 0, new HardState(7, 3));
            store.Load(2, 0).Should().Be(new HardState(7, 3));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(2, 0, new HardState(8, 1));
            store.Load(2, 0).Should().Be(new HardState(8, 1));
        }

        // Lo staged sin commit no sobrevive al reinicio.
        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.Load(2, 0).Should().Be(new HardState(7, 3));
    }

    [Fact]
    public async Task TornTailCannotLowerTerm()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(300, 1));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(1, 0, new HardState(301, 2));
            await store.CommitAsync(CancellationToken.None);
        }

        // Los dos ultimos bytes a cero: "AD 00" decodificaria un termino menor si no hubiera CRC.
        byte[] bytes = File.ReadAllBytes(dir.File);
        bytes[^1] = 0;
        bytes[^2] = 0;
        File.WriteAllBytes(dir.File, bytes);

        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.Load(1, 0).Should().Be(new HardState(300, 1));
    }

    [Fact]
    public async Task CorruptMiddleFrameStopsReplay()
    {
        using var dir = new TestDirectory();
        long afterFirst;
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(1, 1));
            await store.CommitAsync(CancellationToken.None);
            afterFirst = new FileInfo(dir.File).Length;
            store.Stage(1, 1, new HardState(2, 1));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(1, 2, new HardState(3, 1));
            await store.CommitAsync(CancellationToken.None);
        }

        // Un byte del segundo frame, tras su cabecera (longitud 1 + CRC 4).
        byte[] bytes = File.ReadAllBytes(dir.File);
        bytes[afterFirst + 5] ^= 0xFF;
        File.WriteAllBytes(dir.File, bytes);

        await using (var reopened = new FileRaftStateStore(dir.File))
        {
            reopened.Load(1, 0).Should().Be(new HardState(1, 1));
            reopened.Load(1, 1).Should().Be(default(HardState));
            reopened.Load(1, 2).Should().Be(default(HardState));
        }

        // Compactado desde lo aplicado: un frame con un estado (longitud 1 + CRC 4 + 5 bytes); el tercer frame ya no esta.
        new FileInfo(dir.File).Length.Should().Be(10);
    }

    [Fact]
    public async Task LoweredTermInValidFrameIsCorruption()
    {
        using var high = new TestDirectory();
        using var low = new TestDirectory();
        await using (var store = new FileRaftStateStore(high.File))
        {
            store.Stage(1, 0, new HardState(5, 1));
            await store.CommitAsync(CancellationToken.None);
        }
        await using (var store = new FileRaftStateStore(low.File))
        {
            store.Stage(1, 0, new HardState(3, 1));
            await store.CommitAsync(CancellationToken.None);
        }

        // Dos frames con CRC bueno en secuencia: el segundo baja el termino de la particion.
        File.WriteAllBytes(high.File, File.ReadAllBytes(high.File).Concat(File.ReadAllBytes(low.File)).ToArray());

        Action reopen = () => new FileRaftStateStore(high.File);
        reopen.Should().Throw<InvalidDataException>();
    }
}
