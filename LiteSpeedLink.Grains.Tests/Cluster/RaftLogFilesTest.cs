using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

public class RaftLogFilesTest
{
    static RaftEntry E(long term, int value, int size = 1)
    {
        var data = new byte[size];
        data.AsSpan().Fill((byte)value);
        return new RaftEntry(term, 0, RaftEntryKind.Normal, data);
    }

    static (long Index, long Term, byte Value)[] Entries(RaftLog log)
    {
        var slice = new List<RaftEntry>();
        log.Slice(log.FirstIndex, (int)(log.LastIndex - log.FirstIndex + 1), slice);
        return [.. slice.Select(e => (e.Index, e.Term, e.Data.Span[0]))];
    }

    static string LogDir(TestDirectory dir) => dir.File + ".log";

    static async Task CommitAsync(FileRaftStateStore store) => await store.CommitAsync(CancellationToken.None);

    // Particiones frescas (termino 0): su log en disco es de fiar desde el principio, como lo deja PartitionReplica.
    static void Fresh(FileRaftStateStore store, params (int Unit, int Partition)[] parts)
    {
        foreach (var (unit, partition) in parts) store.StageLogState(unit, partition, reset: true, trusted: true);
    }

    [Fact]
    public async Task CommittedRecordsReplayAfterReopen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0), (1, 5));
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2), E(1, 3)], sync: false);
            store.StageEntries(1, 5, 1, [E(2, 9)], sync: false);
            store.Stage(1, 0, new HardState(1, 1));
            await CommitAsync(store);
            store.StageEntries(1, 0, 4, [E(1, 4)], sync: false);
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.PersistedPartitions.Should().BeEquivalentTo(new[] { (1, 0), (1, 5) });
        var log = reopened.LoadLog(1, 0)!;
        Entries(log).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
        Entries(reopened.LoadLog(1, 5)!).Should().Equal((1, 2, 9));
        reopened.LoadLog(2, 0).Should().BeNull();

        // Cada LoadLog es una copia nueva con lo staged incluido (la replica reconstruida parte de lo que habra en disco).
        reopened.StageEntries(1, 0, 4, [E(1, 4)], sync: false);
        reopened.StageSnapshot(1, 0, new RaftSnapshot(2, 1, "s"u8.ToArray()), sync: false);
        var copy = reopened.LoadLog(1, 0)!;
        copy.Snapshot!.LastIndex.Should().Be(2);
        Entries(copy).Should().Equal((3, 1, 3), (4, 1, 4));
        reopened.LoadLog(3, 3).Should().BeNull();
    }

    [Fact]
    public async Task TruncatedSuffixStaysTruncatedAfterRestart()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0));
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2), E(1, 3), E(1, 4), E(1, 5)], sync: false);
            await CommitAsync(store);
            store.StageEntries(1, 0, 3, [E(2, 7)], sync: false);
            await CommitAsync(store);
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        Entries(reopened.LoadLog(1, 0)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 2, 7));
    }

    [Fact]
    public async Task RestoredSnapshotSurvivesRestart()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0));
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2), E(1, 3), E(1, 4), E(1, 5)], sync: false);
            // Compactacion: el WAL ya tiene esos entries; no se escribe (lo guarda el copy-forward).
            store.StageSnapshot(1, 0, new RaftSnapshot(3, 1, "abc"u8.ToArray()), sync: false);
            await CommitAsync(store);
        }

        await using (var store = new FileRaftStateStore(dir.File))
        {
            var log = store.LoadLog(1, 0)!;
            log.Snapshot.Should().BeNull();
            Entries(log).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3), (4, 1, 4), (5, 1, 5));
            Directory.GetFiles(LogDir(dir), "snap-*").Should().BeEmpty();

            // Instalacion de un snapshot del lider que no coincide: sustituye el log entero, en la barrera.
            store.StageSnapshot(1, 0, new RaftSnapshot(10, 3, "xyz"u8.ToArray()), sync: false);
            await CommitAsync(store);
        }

        await using (var store = new FileRaftStateStore(dir.File))
        {
            var restored = store.LoadLog(1, 0)!;
            restored.Snapshot!.LastIndex.Should().Be(10);
            restored.Snapshot.Data.ToArray().Should().Equal("xyz"u8.ToArray());
            restored.LastIndex.Should().Be(10);

            store.StageSnapshot(1, 0, new RaftSnapshot(20, 4, "new"u8.ToArray()), sync: false);
            await CommitAsync(store);
        }

        // El fichero anterior se borra cuando el registro que lo sustituye es durable.
        Directory.GetFiles(LogDir(dir), "snap-*").Select(Path.GetFileName).Should().Equal("snap-1-0-20.bin");
        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.LoadLog(1, 0)!.Snapshot!.Data.ToArray().Should().Equal("new"u8.ToArray());
    }

    [Fact]
    public async Task MissingSnapshotFileFailsOpen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0));
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2)], sync: false);
            store.StageSnapshot(1, 0, new RaftSnapshot(5, 2, "s"u8.ToArray()), sync: false);
            await CommitAsync(store);
        }

        File.Delete(Path.Combine(LogDir(dir), "snap-1-0-5.bin"));
        FluentActions.Invoking(() => new FileRaftStateStore(dir.File)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task CrashCutAtEveryOffsetRecoversAPrefix()
    {
        using var dir = new TestDirectory();
        string segment = Path.Combine(LogDir(dir), "wal-00000000.log");
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0));
            for (int c = 0; c < 6; c++)
            {
                // Cada commit: dos entries de tamanos distintos (el segundo cruza bytes de varint de longitud).
                store.StageEntries(1, 0, 2 * c + 1, [E(1, 2 * c + 1, 3), E(1, 2 * c + 2, 130)], sync: true);
                await CommitAsync(store);
            }
        }

        byte[] full = File.ReadAllBytes(segment);
        // Un frame por commit: [len u32][crc u32][crc cabecera u32][payload].
        var ends = new List<long>();
        for (long pos = 0; pos < full.Length; ends.Add(pos)) pos += 12 + BitConverter.ToUInt32(full, (int)pos);
        ends.Should().HaveCount(6);
        byte[] state = File.ReadAllBytes(dir.File);
        for (int cut = 0; cut <= full.Length; cut++)
        {
            using var copy = new TestDirectory();
            File.WriteAllBytes(copy.File, state);
            Directory.CreateDirectory(LogDir(copy));
            File.WriteAllBytes(Path.Combine(LogDir(copy), "wal-00000000.log"), full[..cut]);
            await using var store = new FileRaftStateStore(copy.File);
            int complete = ends.Count(end => end <= cut);
            long last = store.LoadLog(1, 0)?.LastIndex ?? 0;
            last.Should().Be(2 * complete, $"cut at {cut}");

            // El tail roto se trunco: lo que se escribe despues se lee al reabrir.
            if (cut == full.Length - 50)
            {
                store.StageEntries(1, 0, 2 * complete + 1, [E(2, 77)], sync: true);
                await CommitAsync(store);
                await store.DisposeAsync();
                await using var again = new FileRaftStateStore(copy.File);
                Entries(again.LoadLog(1, 0)!)[^1].Should().Be((2 * complete + 1, 2, 77));
            }
        }
    }

    // El segmento cabeza nace con su tamano fijado: una escritura nunca lo extiende, y el fsync del intervalo (por otro handle) no la
    // bloquea. Tras una caida sin cierre, la cola sin usar (ceros) se recorta al reabrir y lo escrito se recupera.
    [Fact]
    public async Task CrashWithAPreallocatedHeadRecoversWhatWasWritten()
    {
        using var dir = new TestDirectory();
        using var copy = new TestDirectory();
        const int SegmentBytes = 1 << 20;
        await using (var store = new FileRaftStateStore(dir.File, 0, SegmentBytes))
        {
            Fresh(store, (1, 0));
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2)], sync: true);
            await CommitAsync(store);
            byte[] head;
            using (var stream = new FileStream(Path.Combine(LogDir(dir), "wal-00000000.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                head = new byte[stream.Length];
                stream.ReadExactly(head);
            }

            head.Length.Should().Be(SegmentBytes);
            Directory.CreateDirectory(LogDir(copy));
            File.WriteAllBytes(Path.Combine(LogDir(copy), "wal-00000000.log"), head);
        }

        await using (var reopened = new FileRaftStateStore(copy.File, 0, SegmentBytes))
        {
            Entries(reopened.LoadLog(1, 0)!).Should().Equal((1, 1, 1), (2, 1, 2));
            reopened.StageEntries(1, 0, 3, [E(1, 3)], sync: true);
            await CommitAsync(reopened);
        }

        await using var again = new FileRaftStateStore(copy.File, 0, SegmentBytes);
        Entries(again.LoadLog(1, 0)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
    }

    [Fact]
    public async Task MidFileCorruptionFailsOpen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            Fresh(store, (1, 0));
            store.StageEntries(1, 0, 1, [E(1, 1, 40)], sync: true);
            await CommitAsync(store);
            store.StageEntries(1, 0, 2, [E(1, 2, 40)], sync: true);
            await CommitAsync(store);
        }

        string segment = Path.Combine(LogDir(dir), "wal-00000000.log");
        byte[] bytes = File.ReadAllBytes(segment);
        bytes[30] ^= 0xFF;
        File.WriteAllBytes(segment, bytes);
        FluentActions.Invoking(() => new FileRaftStateStore(dir.File)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task SyncRecordFsyncsInTheCommit()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File, logFlushMs: 0);
        Fresh(store, (1, 0), (1, 1));
        store.StageEntries(1, 0, 1, [E(1, 1)], sync: false);
        await CommitAsync(store);
        store.LogFsyncs.Should().Be(0, "LocalLog leaves the fsync to the interval");

        store.StageEntries(1, 0, 2, [E(1, 2)], sync: false);
        store.StageEntries(1, 1, 1, [E(1, 3)], sync: true);
        await CommitAsync(store);
        store.LogFsyncs.Should().Be(1, "one sync record makes the whole commit fsync once");
    }

    [Fact]
    public async Task IntervalRecordFsyncsWithinTheInterval()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File, logFlushMs: 50);
        Fresh(store, (1, 0));
        store.StageEntries(1, 0, 1, [E(1, 1)], sync: false);
        await CommitAsync(store);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (store.LogFsyncs == 0 && watch.ElapsedMilliseconds < 2000) await Task.Delay(10);
        store.LogFsyncs.Should().Be(1);

        await Task.Delay(200);
        store.LogFsyncs.Should().Be(1, "a clean WAL is not fsynced again");
    }

    // PG-5: el temporizador no espera al tic anterior; uno que llega con otro aun en curso no hace un segundo fsync del mismo fichero. El tic
    // en curso se simula marcandolo (bloquear un fsync de verdad pediria un enganche en produccion); al terminar, el siguiente tic sincroniza.
    [Fact]
    public async Task AFlushTickThatOverlapsARunningOneIsSkipped()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File, logFlushMs: 50);
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        object log = typeof(FileRaftStateStore).GetField("_log", Private)!.GetValue(store)!;
        var flushing = log.GetType().GetField("_flushing", Private)!;

        Fresh(store, (1, 0));
        flushing.SetValue(log, 1);
        store.StageEntries(1, 0, 1, [E(1, 1)], sync: false);
        await CommitAsync(store);
        await Task.Delay(300);
        store.LogFsyncs.Should().Be(0, "a tick is still running");

        flushing.SetValue(log, 0);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (store.LogFsyncs == 0 && watch.ElapsedMilliseconds < 2000) await Task.Delay(10);
        store.LogFsyncs.Should().Be(1, "the next tick syncs what the skipped one did not");
    }

    [Fact]
    public async Task IdlePartitionDoesNotPinOldSegments()
    {
        using var dir = new TestDirectory();
        int maxSegments = 0;
        long index = 0;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 4096))
        {
            Fresh(store, (1, 0), (1, 1));
            store.StageEntries(1, 1, 1, [E(1, 1), E(1, 2), E(1, 3)], sync: false);
            await CommitAsync(store);
            for (int c = 0; c < 400; c++)
            {
                store.StageEntries(1, 0, ++index, [E(1, (int)(index % 200), 200)], sync: false);
                // La particion activa compacta cada 10 entries, dejando un sufijo de 2.
                if (index % 10 == 0) store.StageSnapshot(1, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                await CommitAsync(store);
                maxSegments = Math.Max(maxSegments, Directory.GetFiles(LogDir(dir), "wal-*").Length);
            }
        }

        maxSegments.Should().BeLessThanOrEqualTo(5);
        Directory.GetFiles(LogDir(dir), "snap-*").Should().BeEmpty("small compaction snapshots go inside the copy-forward frame, without a file and its fsync");
        await using var reopened = new FileRaftStateStore(dir.File);
        Entries(reopened.LoadLog(1, 1)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
        var busy = reopened.LoadLog(1, 0)!;
        busy.Snapshot!.LastIndex.Should().BeLessThanOrEqualTo(398);
        // Cada snapshot en index - 2 lleva el byte c = index - 1.
        busy.Snapshot.Data.ToArray().Should().Equal((byte)(busy.Snapshot.LastIndex + 1));
        busy.LastIndex.Should().Be(400);
        Entries(busy)[^2..].Should().Equal((399, 1, (byte)(399 % 200)), (400, 1, (byte)(400 % 200)));
    }

    // El copy-forward guardaba cada snapshot en su fichero con su fsync: ~3 ms por particion activa, con el commit del WAL parado (91
    // particiones = 260 ms sin confirmar nada). Los pequenos van ahora en el frame; uno grande sigue en fichero.
    [Fact]
    public async Task CopyForwardKeepsOnlyLargeSnapshotsInFiles()
    {
        using var dir = new TestDirectory();
        byte[] large = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray();
        long index = 10;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 4096))
        {
            Fresh(store, (1, 0), (1, 1));
            // (1, 0): snapshot instalado del lider (sustituye el log, en su fichero).
            store.StageSnapshot(1, 0, new RaftSnapshot(10, 1, "xyz"u8.ToArray()), sync: false);
            store.StageEntries(1, 1, 1, [E(1, 1), E(1, 2), E(1, 3)], sync: false);
            store.StageSnapshot(1, 1, new RaftSnapshot(2, 1, large), sync: false);
            await CommitAsync(store);
            Directory.GetFiles(LogDir(dir), "snap-*").Select(Path.GetFileName).Should().Equal("snap-1-0-10.bin");

            for (int c = 0; c < 200; c++)
            {
                store.StageEntries(1, 0, ++index, [E(1, (int)(index % 200), 200)], sync: false);
                if (index % 10 == 0) store.StageSnapshot(1, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                await CommitAsync(store);
            }
        }

        Directory.GetFiles(LogDir(dir), "snap-*").Select(Path.GetFileName).Should().Equal("snap-1-1-2.bin");
        await using var reopened = new FileRaftStateStore(dir.File);
        var quiet = reopened.LoadLog(1, 1)!;
        quiet.Snapshot!.Data.ToArray().Should().Equal(large);
        Entries(quiet).Should().Equal((3, 1, 3));
        var busy = reopened.LoadLog(1, 0)!;
        busy.Snapshot!.LastIndex.Should().BeGreaterThan(10);
        busy.LastIndex.Should().Be(index);
    }

    // PG-3: un snapshot de hasta 1 MB (y dentro de un cuarto del segmento, para todos los del frame) que cambio desde su ultima copia va en el
    // frame del copy-forward: un fsync para todas las particiones en vez de fichero, fsync y renombrado por cada una.
    [Fact]
    public async Task ASnapshotUnder1MbIsInline()
    {
        using var dir = new TestDirectory();
        long index = 0, quiet = 3;
        byte[] last = Medium(2);
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1 << 20))
        {
            Fresh(store, (1, 0), (1, 1));
            store.StageEntries(1, 1, 1, [E(1, 1), E(1, 2), E(1, 3)], sync: false);
            store.StageSnapshot(1, 1, new RaftSnapshot(2, 1, last), sync: false);
            await CommitAsync(store);

            for (int c = 0; c < 1200; c++)
            {
                store.StageEntries(1, 0, ++index, [E(1, (int)(index % 200), 10_000)], sync: false);
                if (index % 10 == 0) store.StageSnapshot(1, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                // Cada 100 commits la particion tranquila avanza y compacta: cada copy-forward encuentra su snapshot cambiado.
                if (c % 100 == 50)
                {
                    store.StageEntries(1, 1, ++quiet, [E(1, (int)quiet)], sync: false);
                    store.StageSnapshot(1, 1, new RaftSnapshot(quiet - 1, 1, last = Medium(quiet - 1)), sync: false);
                }

                await CommitAsync(store);
            }

            store.LogCopyForwards.Should().BeGreaterThan(2);
        }

        Directory.GetFiles(LogDir(dir), "snap-1-1-*").Should().BeEmpty("a changed 200 KB snapshot goes inside the copy-forward frame");
        await using var reopened = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1 << 20);
        var log = reopened.LoadLog(1, 1)!;
        log.Snapshot!.Data.ToArray().Should().Equal(last);
        Entries(log).Should().Equal((quiet, 1, (byte)quiet));
        reopened.LoadLog(1, 0)!.LastIndex.Should().Be(index);
    }

    // Uno de 200 KB que no cambia va una vez en el frame y luego a su fichero, que el resto de copy-forwards solo referencian: no se reescribe
    // en el WAL en cada vuelta de segmentos.
    [Fact]
    public async Task AnUnchangedLargeSnapshotMovesToItsFileOnce()
    {
        using var dir = new TestDirectory();
        byte[] medium = Medium(2);
        long index = 0;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1 << 20))
        {
            Fresh(store, (1, 0), (1, 1));
            store.StageEntries(1, 1, 1, [E(1, 1), E(1, 2), E(1, 3)], sync: false);
            store.StageSnapshot(1, 1, new RaftSnapshot(2, 1, medium), sync: false);
            await CommitAsync(store);

            for (int c = 0; c < 1200; c++)
            {
                store.StageEntries(1, 0, ++index, [E(1, (int)(index % 200), 10_000)], sync: false);
                if (index % 10 == 0) store.StageSnapshot(1, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                await CommitAsync(store);
            }
        }

        Directory.GetFiles(LogDir(dir), "snap-1-1-*").Select(Path.GetFileName).Should().Equal("snap-1-1-2.bin");
        string file = Path.Combine(LogDir(dir), "snap-1-1-2.bin");
        DateTime written = File.GetLastWriteTimeUtc(file);

        // Reabierto, el snapshot ya tiene su fichero: los copy-forwards siguientes lo referencian, sin volver al frame ni reescribirlo.
        await using (var reopened = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1 << 20))
        {
            long copies = reopened.LogCopyForwards;
            for (int c = 0; c < 1200; c++)
            {
                reopened.StageEntries(1, 0, ++index, [E(1, (int)(index % 200), 10_000)], sync: false);
                if (index % 10 == 0) reopened.StageSnapshot(1, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                await CommitAsync(reopened);
            }

            reopened.LogCopyForwards.Should().BeGreaterThan(copies + 2);
        }

        Directory.GetFiles(LogDir(dir), "snap-1-1-*").Select(Path.GetFileName).Should().Equal("snap-1-1-2.bin");
        File.GetLastWriteTimeUtc(file).Should().Be(written, "an unchanged snapshot that has its file is only referenced");
        await using var again = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1 << 20);
        var quiet = again.LoadLog(1, 1)!;
        quiet.Snapshot!.Data.ToArray().Should().Equal(medium);
        Entries(quiet).Should().Equal((3, 1, 3));
    }

    static byte[] Medium(long seed) => [.. Enumerable.Range(0, 200_000).Select(i => (byte)(i + seed))];

    // Revision: un log que no tiene todo lo que la replica confirmo (aprendiz a medias, unidad que fue Memory) no se entrega.
    [Fact]
    public async Task UntrustedLogIsNotHandedToAReplica()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1024))
        {
            store.StageLogState(1, 0, reset: true, trusted: false);
            store.StageEntries(1, 0, 1, [E(1, 1), E(1, 2)], sync: false);
            await CommitAsync(store);
            store.LoadLog(1, 0).Should().BeNull();
        }

        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1024))
        {
            store.PersistedPartitions.Should().Contain((1, 0));
            store.LoadLog(1, 0).Should().BeNull("an untrusted log survives a restart as untrusted");

            // El aprendiz se pone al dia: lo staged ya cuenta para LoadLog.
            store.StageEntries(1, 0, 3, [E(1, 3)], sync: false);
            store.StageLogState(1, 0, reset: false, trusted: true);
            Entries(store.LoadLog(1, 0)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
            await CommitAsync(store);

            // Copy-forward con segmentos pequenos: la confianza viaja con los registros reescritos.
            for (int c = 0; c < 20; c++)
            {
                Fresh(store, (2, c));
                store.StageEntries(2, c, 1, [E(1, c, 300)], sync: false);
                await CommitAsync(store);
            }

            Directory.GetFiles(LogDir(dir), "wal-*").Should().NotContain(p => p.EndsWith("wal-00000000.log"));

            // Una unidad que pasa a Memory deja su log sin confianza (y vacio).
            store.StageLogState(2, 0, reset: true, trusted: false);
            await CommitAsync(store);
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        Entries(reopened.LoadLog(1, 0)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
        reopened.LoadLog(2, 0).Should().BeNull();
        Entries(reopened.LoadLog(2, 19)!).Should().Equal((1, 1, 19));
    }

    // Revision: lo vivo no cabe en el tope de segmentos. El copy-forward rodaba a uno nuevo por cada uno que liberaba y el commit no volvia.
    [Fact]
    public async Task CompactionEndsWhenLiveDataOutgrowsTheSegments()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 1024))
        {
            for (int p = 0; p < 12; p++)
            {
                Fresh(store, (1, p));
                store.StageEntries(1, p, 1, [E(1, p, 900)], sync: false);
                await CommitAsync(store).WaitAsync(TimeSpan.FromSeconds(10));
            }

            Directory.GetFiles(LogDir(dir), "wal-*").Length.Should().BeLessThanOrEqualTo(2 * 12 + 2);
        }

        await using var reopened = new FileRaftStateStore(dir.File);
        for (int p = 0; p < 12; p++) Entries(reopened.LoadLog(1, p)!).Should().Equal((1, 1, (byte)p));
    }

    // Prueba 4 (carga de pasarela): el copy-forward movia todas las particiones ancladas en el segmento mas viejo en un solo commit (16
    // particiones con snapshots de 330 KB: ~200 ms sin confirmar nada en el host, el p99.9 de la carga). Ahora cada commit mueve como mucho
    // una, al ritmo al que se llena la cabeza, y todo sigue intacto al reabrir.
    [Fact]
    public async Task CopyForwardMovesAtMostOnePartitionPerCommit()
    {
        using var dir = new TestDirectory();
        byte[] large = Enumerable.Range(0, 20_000).Select(i => (byte)i).ToArray();
        const int Quiet = 8;
        long index = 0, worst = 0, moved;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 8192))
        {
            for (int p = 0; p < Quiet; p++)
            {
                Fresh(store, (1, p));
                store.StageEntries(1, p, 1, [E(1, 1), E(1, 2), E(1, p, 100)], sync: false);
                store.StageSnapshot(1, p, new RaftSnapshot(2, 1, large), sync: false);
            }

            Fresh(store, (2, 0));
            await CommitAsync(store);
            for (int c = 0; c < 1000; c++)
            {
                store.StageEntries(2, 0, ++index, [E(1, (int)(index % 200), 100)], sync: false);
                if (index % 10 == 0) store.StageSnapshot(2, 0, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                long before = store.LogCopyForwards;
                await CommitAsync(store);
                worst = Math.Max(worst, store.LogCopyForwards - before);
            }

            moved = store.LogCopyForwards;
        }

        moved.Should().BeGreaterThan(2 * Quiet, "every partition was copied forward more than once");
        worst.Should().Be(1, "a commit copies forward at most one partition while the head has room");
        await using var reopened = new FileRaftStateStore(dir.File);
        for (int p = 0; p < Quiet; p++)
        {
            var log = reopened.LoadLog(1, p)!;
            log.Snapshot!.Data.ToArray().Should().Equal(large);
            Entries(log).Should().Equal((3, 1, (byte)p));
        }

        reopened.LoadLog(2, 0)!.LastIndex.Should().Be(index);
    }

    // Prueba 5 (soak): al rodar de segmento, el mismo commit borraba el mas viejo ya sin particiones ancladas con un fsync propio, ademas
    // del fsync del rodado: dos fsync con el commit parado (125-172 ms cuando el disco se vuelve lento). Ahora el mas viejo se borra sin
    // fsync en cuanto lo que lo sustituye ya es durable (el fsync del intervalo o el del rodado), y todo sigue intacto al reabrir.
    [Fact]
    public async Task AnEmptyOldestSegmentIsDeletedWithoutAnFsyncInTheCommit()
    {
        using var dir = new TestDirectory();
        long index = 0, worst = 0, rolls = 0, lastCopyForward = -1, lastFsync = -1;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 4096))
        {
            // Dos particiones activas: la segunda se mueve en un commit sin rodado, asi que el borrado posterior solo es seguro con un fsync despues.
            Fresh(store, (1, 0), (1, 1));
            await CommitAsync(store);
            for (int c = 0; c < 400; c++)
            {
                int p = c % 2;
                if (p == 0) ++index;
                store.StageEntries(1, p, index, [E(1, (int)(index % 200), 100)], sync: false);
                if (index % 10 == 0) store.StageSnapshot(1, p, new RaftSnapshot(index - 2, 1, new byte[] { (byte)c }), sync: false);
                string[] before = Directory.GetFiles(LogDir(dir), "wal-*");
                long fsyncs = store.LogFsyncs, copied = store.LogCopyForwards;
                await CommitAsync(store);
                string[] after = Directory.GetFiles(LogDir(dir), "wal-*");
                worst = Math.Max(worst, store.LogFsyncs - fsyncs);
                if (store.LogFsyncs > fsyncs) lastFsync = c;
                if (store.LogCopyForwards > copied) lastCopyForward = c;
                if (string.CompareOrdinal(after.Max(), before.Max()) > 0) rolls++;

                // Borrar el mas viejo antes de que sea durable lo que lo sustituye perderia la particion en un corte de corriente.
                if (string.CompareOrdinal(after.Min(), before.Min()) > 0)
                    lastFsync.Should().BeGreaterThanOrEqualTo(lastCopyForward, $"commit {c} deleted a segment before an fsync covered the copy-forward");
            }
        }

        rolls.Should().BeGreaterThan(10);
        worst.Should().Be(1, "only the roll fsyncs inside a commit without sync records");
        await using var reopened = new FileRaftStateStore(dir.File);
        for (int p = 0; p < 2; p++)
        {
            var log = reopened.LoadLog(1, p)!;
            log.LastIndex.Should().Be(index);
            Entries(log)[^1].Should().Be((index, 1, (byte)(index % 200)));
        }
    }

    // Revision: un fichero de snapshot en cola de borrado que se vuelve a escribir con el mismo nombre (la replica se recrea y el lider le
    // reenvia el mismo snapshot) se borraba tras el fsync, y el host no volvia a abrir ("Falta el snapshot").
    [Fact]
    public async Task ASnapshotFileWrittenAgainIsNotDeleted()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0))
        {
            Fresh(store, (1, 0));
            store.StageSnapshot(1, 0, new RaftSnapshot(100, 1, "abc"u8.ToArray()), sync: false);
            await CommitAsync(store);

            store.StageLogState(1, 0, reset: true, trusted: false);
            store.StageSnapshot(1, 0, new RaftSnapshot(100, 1, "abc"u8.ToArray()), sync: false);
            await CommitAsync(store);
        }

        File.Exists(Path.Combine(LogDir(dir), "snap-1-0-100.bin")).Should().BeTrue();
        await using var reopened = new FileRaftStateStore(dir.File);
        reopened.PersistedPartitions.Should().Contain((1, 0));
    }

    sealed class NoOutbox : IReplicaOutbox
    {
        public void Stage(int unit, int partition, HardState state) { }

        public void Send(int toNodeId, int unit, int partition, RaftMessage message) { }
    }

    static async Task<bool> RecoveringAsync(FileRaftStateStore store, GrainDurability durability)
    {
        await using var replica = new PartitionReplica<long, LongCodec, CounterState, CounterCodec>(
            1, 0, 1, [1, 2, 3], ClusterTestKit.Raft, new PartitionOptions(), store, new NoOutbox(), durability: durability);
        await CommitAsync(store);
        return replica.Recovering;
    }

    // Revision: con LocalLog por defecto, un host que actualiza desde Memory (estado duro sin WAL) volvia con un log vacio que votaba.
    [Fact]
    public async Task ReplicaVotesOnlyWithATrustedLog()
    {
        using var dir = new TestDirectory();
        await using var store = new FileRaftStateStore(dir.File);

        // Fresca (termino 0): nunca confirmo nada; su log vacio es completo.
        (await RecoveringAsync(store, GrainDurability.LocalLog)).Should().BeFalse();
        store.LoadLog(1, 0).Should().NotBeNull();

        // Unidad que pasa a Memory: lo que confirme no se escribe, asi que su log deja de ser de fiar.
        store.Stage(1, 0, new HardState(3, 2));
        (await RecoveringAsync(store, GrainDurability.Memory)).Should().BeTrue();
        store.LoadLog(1, 0).Should().BeNull();

        // De vuelta a LocalLog (o actualizacion, o WAL perdido): termino > 0 sin log de fiar, aprendiz.
        (await RecoveringAsync(store, GrainDurability.LocalLog)).Should().BeTrue();
        store.LoadLog(1, 0).Should().BeNull();
    }
}
