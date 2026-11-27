using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

public class GrainClientSessionTest
{
    const ulong Client = 7;

    static ReadOnlyMemory<byte> Payload(byte value) => new[] { value };

    [Fact]
    public void SeqsArePerKeyAndContiguous()
    {
        var session = new GrainClientSession<long>(Client);

        session.Next(1, false, Payload(1)).Seq.Should().Be(1);
        session.Next(2, false, Payload(2)).Seq.Should().Be(1);
        session.Next(1, true, Payload(3)).Seq.Should().Be(2);
        session.Next(1, false, Payload(4)).Seq.Should().Be(3);
        session.Next(2, false, Payload(5)).Seq.Should().Be(2);
    }

    [Fact]
    public void AckIsContiguousReceivedPrefix()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));
        session.Next(1, false, Payload(3));

        // Watermark 3 para aislar la frontera de recepción: el ack sólo depende del prefijo recibido.
        session.OnReply(1, 1, CallStatus.Ok, 3);
        session.OnReply(1, 3, CallStatus.Ok, 3);
        session.Next(1, false, Payload(4)).ClientAck.Should().Be(1);

        session.OnReply(1, 2, CallStatus.Ok, 3);
        session.Next(1, false, Payload(5)).ClientAck.Should().Be(3);
    }

    [Fact]
    public void AckNeverExceedsWatermark()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));
        session.Next(1, false, Payload(3));

        // Respuestas Ok antes del commit: el ack no puede pasar del watermark visto.
        session.OnReply(1, 1, CallStatus.Ok, 1);
        session.OnReply(1, 2, CallStatus.Ok, 1);
        session.OnReply(1, 3, CallStatus.Ok, 1);
        CallRequest<long> fourth = session.Next(1, false, Payload(4));
        fourth.ClientAck.Should().Be(1);

        session.OnReply(1, 2, CallStatus.Ok, 3);
        CallRequest<long> fifth = session.Next(1, false, Payload(5));
        fifth.ClientAck.Should().Be(3);
        fifth.ClientAck.Should().BeLessThan(fifth.Seq);
    }

    [Fact]
    public void BufferDropsOnlyReceivedAndCoveredByWatermark()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 4; i++) session.Next(1, false, Payload(i));

        session.OnReply(1, 1, CallStatus.Ok, 0);
        session.Buffered(1).Should().Be(4);

        // Seq 1 recibido y cubierto: se descarta. Seq 2 cubierto pero no recibido: se queda.
        session.OnReply(1, 2, CallStatus.Pending, 2);
        session.Buffered(1).Should().Be(3);

        // Seq 4 recibido fuera de orden, no cubierto: se queda. Seq 3 recibido y cubierto tras un hueco: se queda hasta cerrar el hueco.
        session.OnReply(1, 4, CallStatus.Ok, 2);
        session.OnReply(1, 3, CallStatus.Ok, 2);
        session.Buffered(1).Should().Be(3);

        session.OnReply(1, 2, CallStatus.Ok, 4);
        session.Buffered(1).Should().Be(0);
    }

    [Fact]
    public void ReplayIsInOrderWithSameIds()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, true, Payload(1));
        session.Next(1, false, Payload(2));
        session.Next(1, true, Payload(3));
        session.Next(1, false, Payload(4));

        session.OnReply(1, 1, CallStatus.Ok, 0);
        session.OnReply(1, 2, CallStatus.NotLeader, 0);
        session.NeedsReplay(1).Should().BeTrue();

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);

        session.NeedsReplay(1).Should().BeFalse();
        replay.Select(r => r.Request.Seq).Should().Equal(1, 2, 3, 4);
        replay.Select(r => r.Request.Durable).Should().Equal(true, false, true, false);
        replay.Select(r => r.Request.ClientId).Should().AllBeEquivalentTo(Client);
        replay.Select(r => r.Request.Key).Should().AllBeEquivalentTo(1L);
        replay.Select(r => r.Payload.Span[0]).Should().Equal(1, 2, 3, 4);
        replay.Should().OnlyContain(r => r.Request.ClientAck < r.Request.Seq);
    }

    [Fact]
    public void ReplayCarriesOnlyEntriesAboveWatermark()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 4; i++) session.Next(1, false, Payload(i));
        session.OnReply(1, 1, CallStatus.Ok, 0);
        session.OnReply(1, 2, CallStatus.Electing, 2);

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);

        replay.Select(r => r.Request.Seq).Should().Equal(3, 4);
        replay.Should().OnlyContain(r => r.Request.ClientAck < r.Request.Seq);
    }

    [Fact]
    public void NewCallsAfterReplayContinueTheSequence()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));
        session.OnReply(1, 2, CallStatus.Retry, 0);

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(1, 2);

        session.Next(1, false, Payload(3)).Seq.Should().Be(3);
        session.Buffered(1).Should().Be(3);
    }
}
