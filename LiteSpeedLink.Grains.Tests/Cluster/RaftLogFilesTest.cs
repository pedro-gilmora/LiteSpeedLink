using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;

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

    [Fact]
    public async Task CommittedRecordsReplayAfterReopen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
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
        var ends = new List<long>();
        await using (var store = new FileRaftStateStore(dir.File))
        {
            for (int c = 0; c < 6; c++)
            {
                // Cada commit: dos entries de tamanos distintos (el segundo cruza bytes de varint de longitud).
                store.StageEntries(1, 0, 2 * c + 1, [E(1, 2 * c + 1, 3), E(1, 2 * c + 2, 130)], sync: true);
                await CommitAsync(store);
                ends.Add(new FileInfo(segment).Length);
            }
        }

        byte[] full = File.ReadAllBytes(segment);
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

    [Fact]
    public async Task MidFileCorruptionFailsOpen()
    {
        using var dir = new TestDirectory();
        await using (var store = new FileRaftStateStore(dir.File))
        {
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
        store.StageEntries(1, 0, 1, [E(1, 1)], sync: false);
        await CommitAsync(store);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (store.LogFsyncs == 0 && watch.ElapsedMilliseconds < 2000) await Task.Delay(10);
        store.LogFsyncs.Should().Be(1);

        await Task.Delay(200);
        store.LogFsyncs.Should().Be(1, "a clean WAL is not fsynced again");
    }

    [Fact]
    public async Task IdlePartitionDoesNotPinOldSegments()
    {
        using var dir = new TestDirectory();
        int maxSegments = 0;
        long index = 0;
        await using (var store = new FileRaftStateStore(dir.File, logFlushMs: 0, logSegmentBytes: 4096))
        {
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
        Directory.GetFiles(LogDir(dir), "snap-*").Should().ContainSingle("only the copy-forward writes compaction snapshots, replacing the previous file");
        await using var reopened = new FileRaftStateStore(dir.File);
        Entries(reopened.LoadLog(1, 1)!).Should().Equal((1, 1, 1), (2, 1, 2), (3, 1, 3));
        var busy = reopened.LoadLog(1, 0)!;
        busy.Snapshot!.LastIndex.Should().BeLessThanOrEqualTo(398);
        busy.LastIndex.Should().Be(400);
        Entries(busy)[^2..].Should().Equal((399, 1, (byte)(399 % 200)), (400, 1, (byte)(400 % 200)));
    }
}
