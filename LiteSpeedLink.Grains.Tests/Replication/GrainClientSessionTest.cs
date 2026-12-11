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
    public void CompactionNeedsAnEmptyBufferAndKeepsTheSequence()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));
        session.OnReply(1, 1, CallStatus.Ok, 1);
        session.TryCompact(1).Should().BeFalse();

        session.OnReply(1, 2, CallStatus.Ok, 2);
        session.TryCompact(1).Should().BeTrue();
        session.Channels.Should().Be(0);
        session.Buffered(1).Should().Be(0);
        session.NeedsReplay(1).Should().BeFalse();

        CallRequest<long> next = session.Next(1, false, Payload(3));
        (next.Seq, next.ClientAck).Should().Be((3L, 2L));
        session.Channels.Should().Be(1);
    }

    // MEM-3: las claves compactadas tienen tope; una que no cabe se olvida y sube el suelo de seq de la sesion.
    [Fact]
    public void TheIdleSetNeverExceedsItsCap()
    {
        var session = new GrainClientSession<long>(Client, maxIdleKeys: 2);
        for (long key = 1; key <= 5; key++) Compact(session, key, calls: 1);

        session.IdleKeys.Should().BeLessThanOrEqualTo(2);
        session.Channels.Should().Be(0);
    }

    // Una clave olvidada vuelve por encima del suelo (el mayor ultimo seq olvidado), con el ack justo debajo: el mismo mecanismo que la
    // compactacion, y el ack cubre los seqs que nunca emitio.
    [Fact]
    public void AnEvictedKeyResumesAboveTheFloor()
    {
        var session = new GrainClientSession<long>(Client, maxIdleKeys: 2);
        int[] calls = [3, 1, 5, 1, 2];
        // Ultimo seq real de cada clave: las que entran tras un olvido ya empiezan en el suelo.
        long[] lasts = calls.Select((n, k) => Compact(session, k + 1, n)).ToArray();

        CallRequest<long>[] resumed = Enumerable.Range(0, lasts.Length).Select(k => session.Next(k + 1, false, Payload(9))).ToArray();

        for (int k = 0; k < lasts.Length; k++)
        {
            resumed[k].Seq.Should().BeGreaterThan(lasts[k]);
            resumed[k].ClientAck.Should().Be(resumed[k].Seq - 1);
        }
        resumed.Where((request, k) => request.Seq > lasts[k] + 1).Should().NotBeEmpty("an evicted key resumes at the floor, above its own last seq");
    }

    // Llamadas respondidas y cubiertas, y la clave compactada; devuelve su ultimo seq.
    static long Compact(GrainClientSession<long> session, long key, int calls)
    {
        long last = 0;
        for (int i = 0; i < calls; i++)
        {
            CallRequest<long> request = session.Next(key, false, Payload(1));
            session.OnReply(key, request.Seq, CallStatus.Ok, request.Seq);
            last = request.Seq;
        }

        session.TryCompact(key).Should().BeTrue();
        return last;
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

        // Seq 1 recibido y cubierto: se descarta. Seq 2 cubierto pero no recibido: se queda.
        session.OnReply(1, 1, CallStatus.Ok, 2);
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
        session.OnReply(1, 2, CallStatus.Ok, 2);
        session.OnConnectionLost();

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

    [Fact]
    public void CoveredButUnreceivedIsReplayed()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 3; i++) session.Next(1, true, Payload(i));

        session.OnReply(1, 1, CallStatus.Ok, 1);
        session.OnReply(1, 2, CallStatus.NotLeader, 0);
        // Seq 3 llega con watermark 3: el seq 2 queda cubierto pero sin respuesta propia.
        session.OnReply(1, 3, CallStatus.Ok, 3);
        session.NeedsReplay(1).Should().BeTrue();

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);

        session.NeedsReplay(1).Should().BeFalse();
        replay.Select(r => r.Request.Seq).Should().Equal(2);
        replay[0].Request.ClientAck.Should().Be(1);

        // Duplicate del servidor con el resultado guardado: cierra el prefijo y vacia el buffer.
        session.OnReply(1, 2, CallStatus.Ok, 3);
        session.Buffered(1).Should().Be(0);
        session.HasUnconfirmed(1).Should().BeFalse();
    }

    [Fact]
    public void WatermarkNeverRegresses()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 4; i++) session.Next(1, false, Payload(i));
        for (long seq = 1; seq <= 3; seq++) session.OnReply(1, seq, CallStatus.Ok, 3);

        // Un reply tardio con watermark 0 no reabre lo ya cubierto.
        session.OnReply(1, 4, CallStatus.NotLeader, 0);
        session.Next(1, false, Payload(5)).ClientAck.Should().Be(3);

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);

        replay.Select(r => r.Request.Seq).Should().Equal(4, 5);
        replay.Should().OnlyContain(r => r.Request.ClientAck == 3);
    }

    [Fact]
    public void FailedReplyIsFinal()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));

        session.OnReply(1, 1, CallStatus.Failed, 1);

        session.Buffered(1).Should().Be(1);
        session.NeedsReplay(1).Should().BeFalse();
        session.Next(1, false, Payload(3)).ClientAck.Should().Be(1);
    }

    [Fact]
    public void SessionTreatsExpiredAsFinal()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, true, Payload(1));
        session.Next(1, true, Payload(2));

        session.OnReply(1, 1, CallStatus.Expired, 1);

        session.Buffered(1).Should().Be(1);
        session.NeedsReplay(1).Should().BeFalse();
        session.Next(1, true, Payload(3)).ClientAck.Should().Be(1);
    }

    [Fact]
    public void PendingRetriesOnlyItsSeqElectingReplaysAll()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 3; i++) session.Next(1, false, Payload(i));
        session.OnReply(1, 1, CallStatus.Ok, 0);
        session.OnReply(1, 2, CallStatus.Pending, 0);

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.NeedsReplay(1).Should().BeTrue();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(2);
        session.NeedsReplay(1).Should().BeFalse();

        // Electing: el input 1 respondido pero sin cubrir pudo perderse con el lider anterior.
        session.OnReply(1, 3, CallStatus.Electing, 0);
        replay.Clear();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void OkClearsPendingRetryMark()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(1, false, Payload(2));
        session.OnReply(1, 2, CallStatus.Pending, 0);
        session.OnReply(1, 2, CallStatus.Ok, 0);

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);
        replay.Should().BeEmpty();
    }

    [Fact]
    public void ConnectionLossReplaysEveryKey()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.Next(2, false, Payload(2));
        session.OnReply(1, 1, CallStatus.Ok, 0);

        session.OnConnectionLost();
        session.NeedsReplay(1).Should().BeTrue();
        session.NeedsReplay(2).Should().BeTrue();

        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(1);
        session.NeedsReplay(1).Should().BeFalse();

        replay.Clear();
        session.TakeReplay(2, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(1);
    }

    [Fact]
    public void ConfirmReplaysReceivedUncovered()
    {
        var session = new GrainClientSession<long>(Client);
        session.Next(1, false, Payload(1));
        session.OnReply(1, 1, CallStatus.Ok, 0);
        session.HasUnconfirmed(1).Should().BeTrue();

        session.RequestConfirm(1);
        session.NeedsReplay(1).Should().BeTrue();
        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(1);

        // Duplicate con watermark 1: el input queda cubierto y deja de necesitar confirmacion.
        session.OnReply(1, 1, CallStatus.Ok, 1);
        session.HasUnconfirmed(1).Should().BeFalse();
    }

    // Simulacion de grains (voters=3 seed=2, voters=5 seed=20): el reply del input 2 se pierde y un reply posterior lo cubre. Si la
    // confirmacion no lo incluye, su siguiente intento llega tras la retencion y el input se re-aplica.
    [Fact]
    public void UnreceivedEntriesNeedConfirmation()
    {
        var session = new GrainClientSession<long>(Client);
        for (byte i = 1; i <= 3; i++) session.Next(1, false, Payload(i));
        session.OnReply(1, 1, CallStatus.Ok, 1);
        session.OnReply(1, 3, CallStatus.Ok, 3);
        session.HasUnconfirmed(1).Should().BeTrue("seq 2 is covered but its reply never arrived");

        session.RequestConfirm(1);
        var replay = new List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)>();
        session.TakeReplay(1, replay);
        replay.Select(r => r.Request.Seq).Should().Equal(2);

        session.OnReply(1, 2, CallStatus.Ok, 3);
        session.HasUnconfirmed(1).Should().BeFalse();

        // Tambien uno sin respuesta por encima del watermark.
        session.Next(1, false, Payload(4));
        session.HasUnconfirmed(1).Should().BeTrue();
    }
}
