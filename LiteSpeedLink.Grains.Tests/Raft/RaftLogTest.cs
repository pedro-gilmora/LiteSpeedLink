using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftLogTest
{
    static RaftEntry Entry(long index, long term) => new(term, index, RaftEntryKind.Normal, default);

    // Diario que guarda cada cambio como lo haria el almacen (copia de los entries) y sabe reaplicarlo sobre un log vacio.
    sealed class Recorder : IRaftLogJournal
    {
        public readonly List<(long From, RaftEntry[]? Entries, RaftSnapshot? Snapshot)> Records = [];

        public void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries) => Records.Add((fromIndex, entries.ToArray(), null));

        public void Restored(RaftSnapshot snapshot) => Records.Add((0, null, snapshot));

        public RaftLog Replay()
        {
            var log = new RaftLog();
            foreach (var (from, entries, snapshot) in Records)
            {
                if (snapshot is not null) log.Restore(snapshot);
                else log.ReplaceFrom(from, entries);
            }

            return log;
        }
    }

    static (long Index, long Term)[] Shape(RaftLog log) =>
        [(log.FirstIndex - 1, log.TryTerm(log.FirstIndex - 1, out long t) ? t : -1), .. Enumerable.Range((int)log.FirstIndex, (int)(log.LastIndex - log.FirstIndex + 1)).Select(i => ((long)i, log.TryTerm(i, out long term) ? term : -1))];

    // El lider propone desde un writer que reutiliza, y el seguidor lee de un bloque de ArrayPool que vuelve al pool tras Step: el log
    // guarda su propia copia de los datos.
    [Fact]
    public void KeepsItsOwnCopyOfEntryData()
    {
        var log = new RaftLog();
        byte[] buffer = [1, 2, 3];
        log.AppendLeader(new RaftEntry(1, 0, RaftEntryKind.Normal, buffer));
        buffer.AsSpan().Fill(9);
        log.Append(1, 1, [new RaftEntry(1, 2, RaftEntryKind.Normal, buffer.AsMemory(0, 2))]);
        buffer.AsSpan().Fill(7);

        log.TryEntry(1, out RaftEntry first).Should().BeTrue();
        log.TryEntry(2, out RaftEntry second).Should().BeTrue();
        first.Data.ToArray().Should().Equal(1, 2, 3);
        second.Data.ToArray().Should().Equal(9, 9);

        // En un log nuevo (primer bloque de 4 KB): mayores que el bloque, por debajo y por encima del umbral de bloque propio.
        foreach (int size in (int[])[8192, 40_000])
        {
            var fresh = new RaftLog();
            byte[] big = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
            fresh.AppendLeader(new RaftEntry(1, 0, RaftEntryKind.Normal, big));
            fresh.TryEntry(fresh.LastIndex, out RaftEntry stored).Should().BeTrue();
            stored.Data.ToArray().Should().Equal(big);
        }
    }

    [Fact]
    public void JournalReportsOnlyChanges()
    {
        var recorder = new Recorder();
        var log = new RaftLog { Journal = recorder };

        log.Append(0, 0, [Entry(1, 1), Entry(2, 1), Entry(3, 1)]);
        recorder.Records.Should().ContainSingle().Which.From.Should().Be(1);

        log.Append(1, 1, [Entry(2, 1), Entry(3, 1)]);
        recorder.Records.Should().HaveCount(1, "an append that matches changes nothing");

        log.Append(1, 1, [Entry(2, 1), Entry(3, 2), Entry(4, 2)]);
        recorder.Records[^1].From.Should().Be(3);
        recorder.Records[^1].Entries!.Select(e => (e.Index, e.Term)).Should().Equal((3L, 2L), (4L, 2L));

        log.AppendLeader(new RaftEntry(3, 0, RaftEntryKind.Noop, default));
        recorder.Records[^1].From.Should().Be(5);

        log.Compact(new RaftSnapshot(2, 1, new byte[] { 1 }));
        recorder.Records[^1].Snapshot!.LastIndex.Should().Be(2);
        log.Compact(new RaftSnapshot(1, 1, new byte[] { 1 }));
        recorder.Records[^1].Snapshot!.LastIndex.Should().Be(2, "an older snapshot is ignored and not recorded");

        log.Restore(new RaftSnapshot(9, 4, new byte[] { 2 }));
        recorder.Records[^1].Snapshot!.LastIndex.Should().Be(9);
        recorder.Replay().LastIndex.Should().Be(9);
    }

    [Fact]
    public void ReplayOfTheJournalRebuildsTheLog()
    {
        var random = new Random(7);
        var recorder = new Recorder();
        var log = new RaftLog { Journal = recorder };
        long term = 1;
        for (int step = 0; step < 1000; step++)
        {
            switch (random.Next(5))
            {
                case 0 or 1:
                    log.AppendLeader(new RaftEntry(term, 0, RaftEntryKind.Normal, new byte[] { (byte)step }));
                    break;
                case 2:
                {
                    // Append de un lider nuevo desde un punto anterior que coincide: trunca y sustituye el sufijo.
                    long prev = random.NextInt64(log.FirstIndex - 1, log.LastIndex + 1);
                    log.TryTerm(prev, out long prevTerm);
                    term++;
                    log.Append(prev, prevTerm, [.. Enumerable.Range(1, random.Next(1, 4)).Select(k => new RaftEntry(term, prev + k, RaftEntryKind.Normal, new byte[] { 9 }))]);
                    break;
                }
                case 3 when log.LastIndex >= log.FirstIndex:
                {
                    long index = random.NextInt64(log.FirstIndex, log.LastIndex + 1);
                    log.TryTerm(index, out long t);
                    log.Compact(new RaftSnapshot(index, t, new byte[] { 3 }));
                    break;
                }
                case 4 when random.Next(10) == 0:
                    term++;
                    log.Restore(new RaftSnapshot(log.LastIndex + random.Next(1, 5), term, new byte[] { 4 }));
                    break;
            }

            Shape(recorder.Replay()).Should().Equal(Shape(log), $"step {step}");
        }
    }

    [Fact]
    public void ReplaceFromOutsideTheLogIsCorruption()
    {
        var log = new RaftLog();
        log.Append(0, 0, [Entry(1, 1)]);
        FluentActions.Invoking(() => log.ReplaceFrom(3, [Entry(3, 1)])).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void SliceStopsAtTheByteBudgetButTakesAtLeastOne()
    {
        var log = new RaftLog();
        log.Append(0, 0, [.. Enumerable.Range(1, 3).Select(i => new RaftEntry(1, i, RaftEntryKind.Normal, new byte[600]))]);
        var slice = new List<RaftEntry>();

        log.Slice(1, 10, slice, maxBytes: 1200);
        slice.Select(e => e.Index).Should().Equal(1, 2);

        slice.Clear();
        log.Slice(2, 10, slice, maxBytes: 100);
        slice.Select(e => e.Index).Should().Equal(2);

        slice.Clear();
        log.Slice(1, 2, slice);
        slice.Select(e => e.Index).Should().Equal(1, 2);
    }

    [Fact]
    public void EmptyLogMatchesZero()
    {
        var log = new RaftLog();

        log.Matches(0, 0).Should().BeTrue();
        log.LastIndex.Should().Be(0);
    }

    [Fact]
    public void AppendExtendsAndReportsLastIndex()
    {
        var log = new RaftLog();

        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1) }).Should().Be(2);

        log.LastIndex.Should().Be(2);
        log.LastTerm.Should().Be(1);
    }

    [Fact]
    public void MismatchedPrevReturnsMinusOne()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1) });

        log.Append(1, 2, new[] { Entry(2, 2) }).Should().Be(-1);
        log.Append(5, 1, new[] { Entry(6, 1) }).Should().Be(-1);

        log.LastIndex.Should().Be(1);
    }

    [Fact]
    public void ConflictTruncatesFromFirstMismatch()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2), Entry(4, 2) });

        log.Append(2, 1, new[] { Entry(3, 3) }).Should().Be(3);

        log.LastIndex.Should().Be(3);
        log.TryTerm(3, out long term).Should().BeTrue();
        term.Should().Be(3);
    }

    [Fact]
    public void DuplicateAppendIsIdempotent()
    {
        var log = new RaftLog();
        var entries = new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2) };

        log.Append(0, 0, entries);
        log.Append(0, 0, entries).Should().Be(3);

        // Un append anterior y mas corto que llega tarde devuelve su propio indice de coincidencia y no trunca el log mas largo.
        log.Append(0, 0, new[] { Entry(1, 1) }).Should().Be(1);

        log.LastIndex.Should().Be(3);
        log.TryTerm(3, out long term).Should().BeTrue();
        term.Should().Be(2);
    }

    [Fact]
    public void CompactKeepsTermOfSnapshotIndex()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 2), Entry(3, 3) });

        log.Compact(new RaftSnapshot(2, 2, default));

        log.LastIndex.Should().Be(3);
        log.LastTerm.Should().Be(3);
        log.TryTerm(2, out long term).Should().BeTrue();
        term.Should().Be(2);
        log.TryTerm(1, out _).Should().BeFalse();
        log.FirstIndex.Should().Be(3);
    }

    [Fact]
    public void CompactedPrefixIsSkippedOnAppend()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2) });
        log.Compact(new RaftSnapshot(2, 1, default));

        // El prefijo 1..2 esta en el snapshot (ya comprometido): se omite sin rechazar el append.
        log.Append(1, 1, new[] { Entry(2, 1), Entry(3, 2), Entry(4, 2) }).Should().Be(4);

        log.LastIndex.Should().Be(4);
        log.LastTerm.Should().Be(2);
    }

    [Fact]
    public void SliceRespectsMax()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 1), Entry(4, 2) });
        var into = new List<RaftEntry>();

        log.Slice(2, 2, into);

        into.Select(e => e.Index).Should().Equal(2L, 3L);
    }

    [Fact]
    public void SliceBelowFirstIndexIsEmpty()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2) });
        log.Compact(new RaftSnapshot(2, 1, default));
        var into = new List<RaftEntry>();

        log.Slice(2, 5, into);

        into.Should().BeEmpty();
    }

    [Fact]
    public void RestoreReplacesOlderLog()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 1) });

        log.Restore(new RaftSnapshot(5, 2, default));

        log.LastIndex.Should().Be(5);
        log.LastTerm.Should().Be(2);
        log.FirstIndex.Should().Be(6);
        log.TryTerm(3, out _).Should().BeFalse();
        log.Snapshot!.LastIndex.Should().Be(5);
    }

    [Fact]
    public void RestoreStaleSnapshotIsIgnored()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2), Entry(4, 2) });
        log.Compact(new RaftSnapshot(3, 2, default));

        log.Restore(new RaftSnapshot(2, 1, default));

        log.Snapshot!.LastIndex.Should().Be(3);
        log.LastIndex.Should().Be(4);
    }

    [Fact]
    public void RestoreInsideLogKeepsSuffix()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2), Entry(4, 2) });

        log.Restore(new RaftSnapshot(2, 1, default));

        log.Snapshot!.LastIndex.Should().Be(2);
        log.FirstIndex.Should().Be(3);
        log.LastIndex.Should().Be(4);
        log.TryTerm(3, out long term).Should().BeTrue();
        term.Should().Be(2);
    }

    [Fact]
    public void RestoreInsideLogWithMismatchedTermClears()
    {
        var log = new RaftLog();
        log.Append(0, 0, new[] { Entry(1, 1), Entry(2, 1), Entry(3, 2), Entry(4, 2) });

        log.Restore(new RaftSnapshot(2, 5, default));

        log.LastIndex.Should().Be(2);
        log.LastTerm.Should().Be(5);
        log.TryTerm(3, out _).Should().BeFalse();
    }
}
