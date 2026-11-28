using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftLogTest
{
    static RaftEntry Entry(long index, long term) => new(term, index, RaftEntryKind.Normal, default);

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
