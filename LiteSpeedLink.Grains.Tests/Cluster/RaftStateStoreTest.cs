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

    // Windows: un antivirus o el indexador abren un archivo recien cerrado unos milisegundos; el renombrado durable de la apertura no debe
    // fallar por eso (antes: Win32Exception de MoveFileEx, visto de forma intermitente al reabrir un host).
    [Fact]
    public async Task FileStoreOpensWhileTheStateFileIsBrieflyLocked()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(5, 2));
            await store.CommitAsync(CancellationToken.None);
        }

        var locked = new FileStream(dir.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Task release = Task.Delay(150).ContinueWith(_ => locked.Dispose());
        await using var reopened = new FileRaftStateStore(dir.File);
        await release;
        reopened.Load(1, 0).Should().Be(new HardState(5, 2));
    }

    // En CI fallo la limpieza, no el almacen: el borrado de la carpeta tambien espera a un lector breve.
    [Fact]
    public async Task TestDirectoryCleanupWaitsForABriefLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = new TestDirectory();
        System.IO.File.WriteAllBytes(dir.File, [1]);

        var locked = new FileStream(dir.File, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task release = Task.Delay(150).ContinueWith(_ => locked.Dispose());
        dir.Dispose();
        await release;
        Directory.Exists(dir.Root).Should().BeFalse();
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
                while (!stagers.IsCompleted)
                {
                    await store.CommitAsync(CancellationToken.None);
                    await Task.Yield();
                }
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
    public async Task CorruptMiddleFrameFailsStop()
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

        // Un byte del segundo frame, tras su cabecera (longitud 1 + CRC 4): el tercer frame sigue siendo valido.
        byte[] bytes = File.ReadAllBytes(dir.File);
        bytes[afterFirst + 5] ^= 0xFF;
        File.WriteAllBytes(dir.File, bytes);

        Action reopen = () => new FileRaftStateStore(dir.File);
        reopen.Should().Throw<InvalidDataException>();

        // Fallar no toca el fichero: no se compacta ni se descarta nada.
        new FileInfo(dir.File).Length.Should().Be(bytes.Length);
    }

    [Fact]
    public async Task OnlyLastFrameBadOpensAndTruncates()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            store.Stage(1, 0, new HardState(1, 1));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(1, 1, new HardState(2, 1));
            await store.CommitAsync(CancellationToken.None);
            store.Stage(1, 2, new HardState(3, 1));
            await store.CommitAsync(CancellationToken.None);
        }

        // El ultimo byte pertenece al ultimo frame: es un tail roto, no corrupcion en mitad del fichero.
        byte[] bytes = File.ReadAllBytes(dir.File);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(dir.File, bytes);

        await using (var reopened = new FileRaftStateStore(dir.File))
        {
            reopened.Load(1, 0).Should().Be(new HardState(1, 1));
            reopened.Load(1, 1).Should().Be(new HardState(2, 1));
            reopened.Load(1, 2).Should().Be(default(HardState));
        }

        // Compactado: un frame con dos estados (longitud 1 + CRC 4 + 10 bytes).
        new FileInfo(dir.File).Length.Should().Be(15);
    }

    [Fact]
    public async Task StageRejectsTermRegressionAndVoteChange()
    {
        var memory = new MemoryRaftStateStore();
        memory.Stage(1, 0, new HardState(5, 2));
        Action regress = () => memory.Stage(1, 0, new HardState(4, 2));
        regress.Should().Throw<InvalidOperationException>();
        Action changeVote = () => memory.Stage(1, 0, new HardState(5, 3));
        changeVote.Should().Throw<InvalidOperationException>();
        // Un voto aun no emitido (0) en el mismo termino si puede fijarse, y un termino mayor puede cambiar el voto.
        memory.Stage(1, 1, new HardState(5, 0));
        memory.Stage(1, 1, new HardState(5, 4));
        memory.Stage(1, 0, new HardState(6, 3));
        memory.Load(1, 0).Should().Be(new HardState(6, 3));

        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File);
        store.Stage(1, 0, new HardState(5, 2));
        await store.CommitAsync(CancellationToken.None);
        // Se compara con lo durable cuando no hay nada staged.
        Action fileRegress = () => store.Stage(1, 0, new HardState(4, 2));
        fileRegress.Should().Throw<InvalidOperationException>();
        Action fileChangeVote = () => store.Stage(1, 0, new HardState(5, 3));
        fileChangeVote.Should().Throw<InvalidOperationException>();
        store.HasStaged.Should().BeFalse();
    }

    [Fact]
    public async Task LongPathOpensAndPersists()
    {
        using var dir = new TestDirectory();
        string deep = Path.Combine(dir.Root, new string('d', 120), new string('e', 120));
        Directory.CreateDirectory(deep);
        string path = Path.Combine(deep, "raft.state");
        path.Length.Should().BeGreaterThan(240);

        await using (var store = new FileRaftStateStore(path))
        {
            store.Stage(3, 3, new HardState(9, 2));
            await store.CommitAsync(CancellationToken.None);
        }
        await using var reopened = new FileRaftStateStore(path);
        reopened.Load(3, 3).Should().Be(new HardState(9, 2));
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
