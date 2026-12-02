using System.Buffers;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

public class WireTest
{
    static RaftMessage FullMessage() => new()
    {
        Type = RaftMessageType.Append,
        From = 1,
        To = 3,
        Term = 1L << 40,
        LogTerm = 77,
        Index = 123_456_789_012,
        Entries = [
            new RaftEntry(3, 10, RaftEntryKind.Normal, new byte[] { 1, 2, 3 }),
            new RaftEntry(3, 11, RaftEntryKind.Noop, default),
        ],
        Commit = 9,
        Reject = true,
        Leased = true,
        RejectHint = 42,
        Round = 5,
        Incarnation = 6,
        Snapshot = new RaftSnapshot(100, 2, new byte[] { 9, 9 }),
    };

    static void AssertMessageEquals(RaftMessage actual, RaftMessage expected)
    {
        actual.Type.Should().Be(expected.Type);
        actual.From.Should().Be(expected.From);
        actual.To.Should().Be(expected.To);
        actual.Term.Should().Be(expected.Term);
        actual.LogTerm.Should().Be(expected.LogTerm);
        actual.Index.Should().Be(expected.Index);
        actual.Entries.Should().HaveCount(expected.Entries.Length);
        for (int i = 0; i < expected.Entries.Length; i++)
        {
            actual.Entries[i].Term.Should().Be(expected.Entries[i].Term);
            actual.Entries[i].Index.Should().Be(expected.Entries[i].Index);
            actual.Entries[i].Kind.Should().Be(expected.Entries[i].Kind);
            actual.Entries[i].Data.Span.SequenceEqual(expected.Entries[i].Data.Span).Should().BeTrue();
        }
        actual.Commit.Should().Be(expected.Commit);
        actual.Reject.Should().Be(expected.Reject);
        actual.Leased.Should().Be(expected.Leased);
        actual.RejectHint.Should().Be(expected.RejectHint);
        actual.Round.Should().Be(expected.Round);
        actual.Incarnation.Should().Be(expected.Incarnation);
        actual.Offset.Should().Be(expected.Offset);
        actual.Size.Should().Be(expected.Size);
        actual.TransferFrom.Should().Be(expected.TransferFrom);
        (actual.Snapshot is null).Should().Be(expected.Snapshot is null);
        if (expected.Snapshot is not null)
        {
            actual.Snapshot!.LastIndex.Should().Be(expected.Snapshot.LastIndex);
            actual.Snapshot.LastTerm.Should().Be(expected.Snapshot.LastTerm);
            actual.Snapshot.Data.Span.SequenceEqual(expected.Snapshot.Data.Span).Should().BeTrue();
        }
    }

    static void AssertReplyEquals(GrainReply actual, GrainReply expected)
    {
        actual.Status.Should().Be(expected.Status);
        actual.Watermark.Should().Be(expected.Watermark);
        actual.LeaderHint.Should().Be(expected.LeaderHint);
        actual.RetryAfterMs.Should().Be(expected.RetryAfterMs);
        actual.Result.Span.SequenceEqual(expected.Result.Span).Should().BeTrue();
    }

    [Fact]
    public void RequestPrefixRoundTrips()
    {
        var writer = new ArrayBufferWriter<byte>();
        GrainWire.WriteRequestPrefix(writer, 0xFEDC_BA98_7654_3210UL, 12_345, 12_000);
        Varint.WriteByte(writer, 0xAB);

        ReadOnlySpan<byte> source = writer.WrittenSpan;
        GrainWire.ReadRequestPrefix(ref source, out ulong clientId, out long seq, out long clientAck);

        clientId.Should().Be(0xFEDC_BA98_7654_3210UL);
        seq.Should().Be(12_345);
        clientAck.Should().Be(12_000);
        source.Length.Should().Be(1);
        source[0].Should().Be(0xAB);
    }

    [Fact]
    public void EveryReplyStatusRoundTrips()
    {
        GrainReply[] replies =
        [
            new(CallStatus.Ok, 7, 0, 0, "result"u8.ToArray()),
            new(CallStatus.Failed, 8, 0, 0, "boom"u8.ToArray()),
            new(CallStatus.NotLeader, 9, 3, 0, default),
            new(CallStatus.Electing, 10, 0, 250, default),
            new(CallStatus.Electing, 10, 2, 50, default),
            new(CallStatus.Retry, 11, 0, 0, default),
            new(CallStatus.Pending, 12, 0, 40, default),
            new(CallStatus.Expired, 13, 0, 0, default),
        ];

        foreach (GrainReply reply in replies)
        {
            var writer = new ArrayBufferWriter<byte>();
            GrainWire.WriteResponse(writer, reply);
            AssertReplyEquals(GrainWire.ReadResponse(writer.WrittenMemory), reply);
        }
    }

    [Fact]
    public void RaftMessageRoundTripsAllFields()
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, [new RaftEnvelope(0, 0, FullMessage())]);

        var decoded = new List<RaftEnvelope>();
        RaftWire.ReadBatch(writer.WrittenMemory, decoded);

        decoded.Should().HaveCount(1);
        AssertMessageEquals(decoded[0].Message, FullMessage());
    }

    // Posicion y tamano viajan solo en los mensajes de snapshot; un Append no paga sus bytes.
    [Theory]
    [InlineData(RaftMessageType.Snapshot)]
    [InlineData(RaftMessageType.SnapshotResponse)]
    public void SnapshotChunkRoundTripsOffsetAndSize(RaftMessageType type)
    {
        RaftMessage Chunk() => new() { Type = type, From = 1, To = 2, Term = 3, Index = 40, Offset = 1L << 20, Size = (1L << 31) - 1,
            Snapshot = type == RaftMessageType.Snapshot ? new RaftSnapshot(40, 3, new byte[] { 7 }) : null };
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(writer, Chunk());
        ReadOnlySpan<byte> source = writer.WrittenSpan;
        RaftMessage decoded = RaftWire.ReadMessage(ref source);

        source.IsEmpty.Should().BeTrue();
        AssertMessageEquals(decoded, Chunk());

        var append = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(append, new RaftMessage { Type = RaftMessageType.Append, Offset = 5, Size = 6 });
        var plain = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(plain, new RaftMessage { Type = RaftMessageType.Append });
        append.WrittenCount.Should().Be(plain.WrittenCount);
    }

    // TransferFrom viaja solo en Vote y TimeoutNow; un Append no paga sus bytes.
    [Theory]
    [InlineData(RaftMessageType.Vote)]
    [InlineData(RaftMessageType.TimeoutNow)]
    public void TransferFromRoundTripsOnVoteAndTimeoutNow(RaftMessageType type)
    {
        RaftMessage Message() => new() { Type = type, From = 1, To = 2, Term = 3, LogTerm = 2, Index = 40, Round = 77, TransferFrom = 1 };
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(writer, Message());
        ReadOnlySpan<byte> source = writer.WrittenSpan;
        RaftMessage decoded = RaftWire.ReadMessage(ref source);

        source.IsEmpty.Should().BeTrue();
        AssertMessageEquals(decoded, Message());
        decoded.TransferFrom.Should().Be(1);

        var append = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(append, new RaftMessage { Type = RaftMessageType.Append, TransferFrom = 5 });
        var plain = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(plain, new RaftMessage { Type = RaftMessageType.Append });
        append.WrittenCount.Should().Be(plain.WrittenCount);
    }

    [Fact]
    public void BatchRoundTrips()
    {
        RaftEnvelope[] envelopes =
        [
            new RaftEnvelope(0, 5, FullMessage()),
            new RaftEnvelope(2, 1023, new RaftMessage { Type = RaftMessageType.AppendResponse, From = 2, To = 1, Index = -1, Round = 4 }),
        ];
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, envelopes);

        var decoded = new List<RaftEnvelope>();
        RaftWire.ReadBatch(writer.WrittenMemory, decoded);

        decoded.Should().HaveCount(2);
        decoded[0].Unit.Should().Be(0);
        decoded[0].Partition.Should().Be(5);
        AssertMessageEquals(decoded[0].Message, FullMessage());
        decoded[1].Unit.Should().Be(2);
        decoded[1].Partition.Should().Be(1023);
        AssertMessageEquals(decoded[1].Message, envelopes[1].Message);
    }

    [Fact]
    public void MalformedWireThrows()
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, [new RaftEnvelope(1, 2, FullMessage())]);
        byte[] batch = writer.WrittenSpan.ToArray();
        var into = new List<RaftEnvelope>();

        for (int cut = 0; cut < batch.Length; cut++)
        {
            Action truncated = () => RaftWire.ReadBatch(batch.AsMemory(0, cut), into);
            truncated.Should().Throw<InvalidDataException>();
        }

        Action trailing = () => RaftWire.ReadBatch(batch.Concat(new byte[] { 0 }).ToArray(), into);
        trailing.Should().Throw<InvalidDataException>();

        Action oversizedCount = () => RaftWire.ReadBatch(new byte[] { 0xE8, 0x07 }, into);
        oversizedCount.Should().Throw<InvalidDataException>();

        Action unknownMessageType = () => RaftWire.ReadBatch(new byte[] { 1, 0, 0, 99 }, into);
        unknownMessageType.Should().Throw<InvalidDataException>();

        var notLeader = new ArrayBufferWriter<byte>();
        GrainWire.WriteResponse(notLeader, new GrainReply(CallStatus.NotLeader, 300, 1000, 0, default));
        byte[] reply = notLeader.WrittenSpan.ToArray();
        for (int cut = 0; cut < reply.Length; cut++)
        {
            Action truncatedReply = () => GrainWire.ReadResponse(reply.AsMemory(0, cut));
            truncatedReply.Should().Throw<InvalidDataException>();
        }

        Action badStatus = () => GrainWire.ReadResponse(new byte[] { 0xFF, 0 });
        badStatus.Should().Throw<InvalidDataException>();

        Action replyTrailing = () => GrainWire.ReadResponse(reply.Concat(new byte[] { 0 }).ToArray());
        replyTrailing.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void MalformedRequestPrefixThrows()
    {
        static byte[] Prefix(ulong seq, ulong delta)
        {
            var writer = new ArrayBufferWriter<byte>();
            Varint.WriteFixed64(writer, 7);
            Varint.Write(writer, seq);
            Varint.Write(writer, delta);
            return writer.WrittenSpan.ToArray();
        }

        static void Read(byte[] bytes)
        {
            ReadOnlySpan<byte> source = bytes;
            GrainWire.ReadRequestPrefix(ref source, out _, out _, out _);
        }

        Action deltaZero = () => Read(Prefix(5, 0));
        Action deltaBeyondSeq = () => Read(Prefix(5, 6));
        Action seqZero = () => Read(Prefix(0, 0));
        deltaZero.Should().Throw<InvalidDataException>();
        deltaBeyondSeq.Should().Throw<InvalidDataException>();
        seqZero.Should().Throw<InvalidDataException>();

        byte[] full = Prefix(12_345, 12_000);
        for (int cut = 0; cut < full.Length; cut++)
        {
            Action truncated = () => Read(full[..cut]);
            truncated.Should().Throw<InvalidDataException>();
        }
    }

    [Fact]
    public void UnknownEntryKindThrows()
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, [new RaftEnvelope(0, 0, new RaftMessage { Entries = [new RaftEntry(1, 1, (RaftEntryKind)2, default)] })]);

        Action unknownKind = () => RaftWire.ReadBatch(writer.WrittenMemory, new List<RaftEnvelope>());
        unknownKind.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void UnknownFlagBitsThrow()
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteMessage(writer, new RaftMessage());
        byte[] valid = writer.WrittenSpan.ToArray();
        valid[8].Should().Be(0);
        valid[^1].Should().Be(0);

        // Byte de flags: bit 1 Reject, bit 2 Leased; cualquier otro bit es basura.
        byte[] badReject = valid.ToArray();
        badReject[8] = 4;
        byte[] badSnapshotFlag = valid.ToArray();
        badSnapshotFlag[^1] = 2;

        Action readValid = () => ReadMessage(valid);
        readValid.Should().NotThrow();
        Action rejectTwo = () => ReadMessage(badReject);
        rejectTwo.Should().Throw<InvalidDataException>();
        Action snapshotTwo = () => ReadMessage(badSnapshotFlag);
        snapshotTwo.Should().Throw<InvalidDataException>();

        static void ReadMessage(byte[] bytes)
        {
            ReadOnlySpan<byte> source = bytes;
            RaftWire.ReadMessage(ref source);
        }
    }

    [Fact]
    public void IndexRoundTripsAtExtremes()
    {
        foreach (long index in new[] { long.MinValue, long.MaxValue })
        {
            var writer = new ArrayBufferWriter<byte>();
            RaftWire.WriteBatch(writer, [new RaftEnvelope(0, 0, new RaftMessage { Type = RaftMessageType.Vote, Index = index })]);

            var decoded = new List<RaftEnvelope>();
            RaftWire.ReadBatch(writer.WrittenMemory, decoded);
            decoded[0].Message.Index.Should().Be(index);
        }
    }

    [Fact]
    public void FailedBatchReadLeavesTargetEmpty()
    {
        var writer = new ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer, [new RaftEnvelope(0, 0, FullMessage()), new RaftEnvelope(1, 1, FullMessage())]);
        byte[] batch = writer.WrittenSpan.ToArray();
        var into = new List<RaftEnvelope>();

        Action truncated = () => RaftWire.ReadBatch(batch.AsMemory(0, batch.Length - 1), into);
        truncated.Should().Throw<InvalidDataException>();
        into.Should().BeEmpty();
    }
}
