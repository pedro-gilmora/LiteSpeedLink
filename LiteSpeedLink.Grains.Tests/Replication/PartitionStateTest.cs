using System.Buffers;
using System.Buffers.Binary;
using System.Text;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

// Claves long en 8 bytes little-endian; struct porque TCodec exige struct.
public readonly struct LongCodec : IKeyCodec<long>
{
    public static void Write(IBufferWriter<byte> writer, long key)
    {
        BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(8), key);
        writer.Advance(8);
    }

    public static long Read(ref ReadOnlySpan<byte> source)
    {
        if (source.Length < 8) throw new InvalidDataException("Clave truncada.");
        long key = BinaryPrimitives.ReadInt64LittleEndian(source);
        source = source[8..];
        return key;
    }
}

public class PartitionStateTest
{
    static readonly PartitionOptions Options = new();

    static CallRecord Call(ulong client, long seq, long ack = 0, bool durable = false, bool failed = false, byte[]? result = null)
        => new(client, seq, ack, durable, failed, result ?? Array.Empty<byte>());

    static KeyEntry<long> Entry(long timestamp, long key, params CallRecord[] calls)
        => new(timestamp, key, false, default, calls);

    static byte[] RandomBytes(Random random)
    {
        var bytes = new byte[random.Next(0, 5)];
        random.NextBytes(bytes);
        return bytes;
    }

    // Vuelca todo lo observable: tiempo base, watermarks, resultados almacenados, estados y tamanos. Recorre los ids emitidos.
    static string Observe(PartitionState<long, LongCodec> state, ulong idsIssued)
    {
        var sb = new StringBuilder($"last={state.LastTimestamp}\n");
        for (ulong client = 1; client < idsIssued; client++)
            for (long key = 0; key < 3; key++)
            {
                sb.Append($"{client}/{key}: wm={state.Watermark(client, key)}");
                for (long seq = 1; seq <= state.Watermark(client, key); seq++)
                    if (state.TryGetOutcome(client, key, seq, out bool failed, out ReadOnlyMemory<byte> result))
                        sb.Append($" [{seq} {failed} {Convert.ToHexString(result.Span)}]");
                sb.AppendLine();
            }
        for (long key = 0; key < 3; key++)
            sb.Append(state.TryGetState(key, out ReadOnlyMemory<byte> s) ? $"state{key}={Convert.ToHexString(s.Span)};" : $"state{key}=-;");
        sb.Append($" keys={state.KeyCount} dedup={state.DedupCount}");
        return sb.ToString();
    }

    static byte[] Bytes(in KeyEntry<long> entry)
    {
        var writer = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(writer, in entry);
        return writer.WrittenSpan.ToArray();
    }

    static List<StreamEvent> After(PartitionState<long, LongCodec> state, long key, long index, int ordinal, out bool covered)
    {
        var into = new List<StreamEvent>();
        covered = state.EventsAfter(key, index, ordinal, into);
        return into;
    }

    // Spec 6.9: una unidad sin eventos no paga ni un byte; con eventos cambia la etiqueta y se anaden al final.
    [Fact]
    public void EntryWithoutEventsIsByteIdenticalToFormat1()
    {
        var plain = new KeyEntry<long>(5, 9, true, new byte[] { 1, 2 }, new[] { Call(1, 1) });
        byte[] without = Bytes(plain);
        byte[] with = Bytes(plain with { Events = new ReadOnlyMemory<byte>[] { new byte[] { 7 }, new byte[] { 8, 9 } } });

        without[0].Should().Be(1);
        with[0].Should().Be(2);
        with.AsSpan(1, without.Length - 1).SequenceEqual(without.AsSpan(1)).Should().BeTrue();
        with.AsSpan(without.Length).ToArray().Should().Equal(2, 1, 7, 2, 8, 9);
    }

    // P3e (spec 6.1): un entry Log lleva por llamada su operacion, su reloj (delta al sello) y sus args, sin estado.
    [Fact]
    public void LogEntryRoundTripsOpClockAndArgs()
    {
        var entry = new KeyEntry<long>(100, 9, false, default, new[]
        {
            Call(1, 1) with { Op = 3, Clock = 98, Args = new byte[] { 5, 6 } },
            Call(2, 4, ack: 3, failed: true, result: new byte[] { 0xEE }) with { Op = -7, Clock = 100, Args = Array.Empty<byte>() },
        }) { Log = true, Events = new ReadOnlyMemory<byte>[] { new byte[] { 7 } } };

        byte[] bytes = Bytes(entry);
        bytes[0].Should().Be(4);
        KeyEntry<long> back = KeyEntryCodec<long, LongCodec>.Read(bytes);

        back.Log.Should().BeTrue();
        back.HasState.Should().BeFalse();
        back.Calls.ToArray().Select(c => (c.ClientId, c.Seq, c.ClientAck, c.Failed, c.Op, c.Clock, Convert.ToHexString(c.Args.Span), Convert.ToHexString(c.Result.Span)))
            .Should().Equal((1UL, 1L, 0L, false, 3, 98L, "0506", ""), (2UL, 4L, 3L, true, -7, 100L, "", "EE"));
        back.Events.Length.Should().Be(1);
        Bytes(back with { Events = default })[0].Should().Be(3);
    }

    [Fact]
    public void LogEntryRejectsAClockAfterItsTimestamp()
    {
        var entry = new KeyEntry<long>(100, 9, false, default, new[] { Call(1, 1) with { Op = 1, Clock = 101 } }) { Log = true };
        FluentActions.Invoking(() => Bytes(entry)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Bytes(entry with { HasState = true, State = new byte[] { 1 } })).Should().Throw<ArgumentException>();
    }

    // P3e: el estado de una unidad Log se materializa al pedirlo, reaplicando en orden lo pendiente una sola vez.
    static readonly LogReplayer<long> Concat = (long key, ReadOnlyMemory<byte> state, bool found, ReadOnlySpan<LoggedCall> calls) =>
    {
        var bytes = new List<byte>(found ? state.ToArray() : [(byte)key]);
        foreach (LoggedCall call in calls) bytes.AddRange([(byte)call.Op, (byte)call.Clock, .. call.Args.ToArray()]);
        return bytes.ToArray();
    };

    static KeyEntry<long> LogEntry(long timestamp, long key, params (long Seq, int Op, byte Arg)[] calls)
        => new(timestamp, key, false, default, calls.Select(c => Call(1, c.Seq, c.Seq - 1) with { Op = c.Op, Clock = timestamp, Args = new[] { c.Arg } }).ToArray()) { Log = true };

    [Fact]
    public void LogCallsMaterializeLazilyAndOnce()
    {
        int replays = 0;
        var state = new PartitionState<long, LongCodec>(Options) { Replayer = (k, s, f, c) => { replays++; return Concat(k, s, f, c); } };
        state.Apply(LogEntry(10, 4, (1, 7, 0xA1)));
        state.Apply(LogEntry(11, 4, (2, 8, 0xA2), (3, 9, 0xA3)));
        replays.Should().Be(0, "nothing reads the state yet");
        state.KeyCount.Should().Be(1);

        state.TryGetState(4, out ReadOnlyMemory<byte> value).Should().BeTrue();
        Convert.ToHexString(value.Span).Should().Be("04070AA1080BA2090BA3");
        state.TryGetState(4, out _).Should().BeTrue();
        replays.Should().Be(1);
        state.Watermark(1, 4).Should().Be(3);

        state.Apply(LogEntry(12, 4, (4, 1, 0xA4)));
        state.TryGetState(4, out value).Should().BeTrue();
        Convert.ToHexString(value.Span).Should().Be("04070AA1080BA2090BA3010CA4", "the next replay starts from the materialized state");
    }

    [Fact]
    public void SnapshotOfALogUnitIsMaterialized()
    {
        var state = new PartitionState<long, LongCodec>(Options) { Replayer = Concat };
        state.Apply(LogEntry(10, 4, (1, 7, 0xA1)));
        state.Apply(LogEntry(11, 5, (2, 8, 0xA2)));
        var inline = new ArrayBufferWriter<byte>();
        state.WriteSnapshot(inline);

        var other = new PartitionState<long, LongCodec>(Options) { Replayer = Concat };
        other.Apply(LogEntry(10, 4, (1, 7, 0xA1)));
        other.Apply(LogEntry(11, 5, (2, 8, 0xA2)));
        var captured = new ArrayBufferWriter<byte>();
        other.Capture().Write(captured);
        captured.WrittenSpan.SequenceEqual(inline.WrittenSpan).Should().BeTrue("the off-thread view materializes the same way");

        // Sin reaplicador: el snapshot ya no tiene nada pendiente.
        var restored = PartitionState<long, LongCodec>.ReadSnapshot(inline.WrittenMemory, Options);
        restored.TryGetState(4, out ReadOnlyMemory<byte> four).Should().BeTrue();
        Convert.ToHexString(four.Span).Should().Be("04070AA1");
        restored.TryGetState(5, out ReadOnlyMemory<byte> five).Should().BeTrue();
        Convert.ToHexString(five.Span).Should().Be("05080BA2");
    }

    [Fact]
    public void LogCallsWithoutAReplayerFailToMaterialize()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        state.Apply(LogEntry(10, 4, (1, 7, 0xA1)));
        FluentActions.Invoking(() => state.TryGetState(4, out _)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void EventsRoundTripAndKeepOrdinals()
    {
        var entry = new KeyEntry<long>(5, 9, false, default, new[] { Call(1, 1) })
            { Events = new ReadOnlyMemory<byte>[] { new byte[] { 7 }, Array.Empty<byte>(), new byte[] { 8, 9 } } };
        KeyEntry<long> back = KeyEntryCodec<long, LongCodec>.Read(Bytes(entry));
        back.Events.ToArray().Select(e => e.ToArray()).Should().BeEquivalentTo(new[] { new byte[] { 7 }, Array.Empty<byte>(), new byte[] { 8, 9 } },
            o => o.WithStrictOrdering());

        var state = new PartitionState<long, LongCodec>(Options);
        state.Apply(in back, term: 3, index: 40);
        After(state, 9, 0, 0, out bool covered).Select(e => e.Position).Should().Equal(
            new GrainPosition(3, 40, 0), new GrainPosition(3, 40, 1), new GrainPosition(3, 40, 2));
        covered.Should().BeTrue();
        After(state, 9, 40, 0, out _).Select(e => e.Position.Ordinal).Should().Equal(1, 2);
        After(state, 8, 0, 0, out covered).Should().BeEmpty();
        covered.Should().BeTrue();
        state.TryGetEventTerm(9, 40, out long term).Should().BeTrue();
        term.Should().Be(3);
    }

    // Ventana de 3: tirado el mas viejo, reanudar antes de el es Lost; justo en el, o despues, sigue.
    [Fact]
    public void WindowKeepsTheLastEventWindowEventsPerKey()
    {
        var state = new PartitionState<long, LongCodec>(new PartitionOptions { EventWindow = 3 });
        for (long index = 1; index <= 5; index++)
            state.Apply(new KeyEntry<long>(index, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new[] { (byte)index } } },
                term: 1, index: index);

        After(state, 9, 1, 0, out bool covered).Should().BeEmpty();
        covered.Should().BeFalse("event 2 was dropped");
        After(state, 9, 2, 0, out covered).Select(e => e.Data.Span[0]).Should().Equal(3, 4, 5);
        covered.Should().BeTrue();
    }

    [Fact]
    public void EventReplayCanLimitItsBacklogWithoutLosingCoverage()
    {
        var state = new PartitionState<long, LongCodec>(new PartitionOptions { EventWindow = 10 });
        for (long index = 1; index <= 5; index++)
            state.Apply(new KeyEntry<long>(index, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new[] { (byte)index } } },
                term: 1, index: index);

        var first = new List<StreamEvent>();
        state.EventsAfter(9, 0, 0, first, 3).Should().BeTrue();
        first.Select(e => e.Data.Span[0]).Should().Equal(1, 2, 3);
        var rest = new List<StreamEvent>();
        state.EventsAfter(9, first[^1].Position.Index, first[^1].Position.Ordinal, rest, 3).Should().BeTrue();
        rest.Select(e => e.Data.Span[0]).Should().Equal(4, 5);
    }

    [Fact]
    public void ReplayFromInitialFrontierSkipsOldHistoryButDetectsLostNewEvents()
    {
        var state = new PartitionState<long, LongCodec>(new PartitionOptions { EventWindow = 3 });
        foreach (var (index, term) in new[] { (40L, 5L), (50L, 5L), (51L, 6L), (52L, 6L) })
            state.Apply(new KeyEntry<long>(index, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new[] { (byte)index } } },
                term, index);

        var start = new GrainPosition(5, 100, int.MaxValue);
        state.TryRewindPoint(9, 39, out GrainPosition rewind, start).Should().BeTrue();
        rewind.Should().Be(default(GrainPosition));
        var replay = new List<StreamEvent>();
        state.EventsAfter(9, 0, 0, replay, 1, start).Should().BeTrue();
        replay.Select(e => e.Data.Span[0]).Should().Equal(51);

        state.Apply(new KeyEntry<long>(53, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new byte[] { 53 } } }, 6, 53);
        state.Apply(new KeyEntry<long>(54, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new byte[] { 54 } } }, 6, 54);
        state.EventsAfter(9, 0, 0, new List<StreamEvent>(), 1, start).Should().BeFalse("event 51 occurred after the subscription and was dropped");
    }

    [Fact]
    public void RewindCannotSkipDroppedEventsInTheSameEntry()
    {
        var state = new PartitionState<long, LongCodec>(new PartitionOptions { EventWindow = 1 });
        state.Apply(new KeyEntry<long>(1, 9, false, default, Array.Empty<CallRecord>())
        {
            Events = new ReadOnlyMemory<byte>[] { new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 } },
        }, term: 5, index: 50);

        state.TryRewindPoint(9, 50, out _, maxOrdinal: 0).Should().BeFalse("ordinal 1 was discarded after the observed ordinal");
        state.TryRewindPoint(9, 50, out GrainPosition last, maxOrdinal: 2).Should().BeTrue();
        last.Should().Be(new GrainPosition(5, 50, 2));
    }

    [Fact]
    public void SnapshotFormat3CarriesWindowsAndFormat2StillReads()
    {
        var options = new PartitionOptions { EventWindow = 2 };
        var state = new PartitionState<long, LongCodec>(options);
        state.Apply(Entry(1, 9, Call(1, 1)), term: 1, index: 1);
        var plain = new ArrayBufferWriter<byte>();
        state.WriteSnapshot(plain);
        plain.WrittenSpan[0].Should().Be(2, "no events, the format before streams");

        for (long index = 2; index <= 4; index++)
            state.Apply(new KeyEntry<long>(index, 9, false, default, Array.Empty<CallRecord>()) { Events = new ReadOnlyMemory<byte>[] { new[] { (byte)index } } },
                term: 2, index: index);
        var withEvents = new ArrayBufferWriter<byte>();
        state.WriteSnapshot(withEvents);
        withEvents.WrittenSpan[0].Should().Be(3);
        var captured = new ArrayBufferWriter<byte>();
        state.Capture().Write(captured);
        captured.WrittenSpan.SequenceEqual(withEvents.WrittenSpan).Should().BeTrue();

        var restored = PartitionState<long, LongCodec>.ReadSnapshot(withEvents.WrittenMemory, options);
        After(restored, 9, 2, 0, out bool covered).Select(e => (e.Position, e.Data.Span[0])).Should().Equal(
            (new GrainPosition(2, 3, 0), (byte)3), (new GrainPosition(2, 4, 0), (byte)4));
        covered.Should().BeTrue();
        After(restored, 9, 1, 0, out covered).Should().BeEmpty();
        covered.Should().BeFalse("the dropped position survives the snapshot");

        PartitionState<long, LongCodec>.ReadSnapshot(plain.WrittenMemory, options).TryGetEventTerm(9, 2, out _).Should().BeFalse();
    }

    [Fact]
    public void VarintRoundTrips()
    {
        foreach (ulong value in new[] { 0UL, 127UL, 128UL, ulong.MaxValue })
        {
            var writer = new ArrayBufferWriter<byte>();
            Varint.Write(writer, value);

            ReadOnlySpan<byte> span = writer.WrittenSpan;
            Varint.Read(ref span).Should().Be(value);
            span.IsEmpty.Should().BeTrue();
        }
    }

    [Fact]
    public void KeyEntryRoundTrips()
    {
        var entry = new KeyEntry<long>(42, 7, true, new byte[] { 1, 2 }, new[]
        {
            Call(1, 5, ack: 4, durable: true, result: new byte[] { 9, 9 }),
            Call(2, 1, failed: true, result: new byte[] { 0xEE }),
            Call(3, 7, ack: 6),
        });
        var first = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(first, entry);

        var decoded = KeyEntryCodec<long, LongCodec>.Read(first.WrittenMemory);
        var second = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(second, decoded);

        second.WrittenMemory.ToArray().Should().Equal(first.WrittenMemory.ToArray());
        decoded.Timestamp.Should().Be(entry.Timestamp);
        decoded.Key.Should().Be(entry.Key);
        decoded.HasState.Should().BeTrue();
        decoded.State.ToArray().Should().Equal(entry.State.ToArray());
        decoded.Calls.Length.Should().Be(entry.Calls.Length);
        for (int i = 0; i < entry.Calls.Length; i++)
        {
            CallRecord expected = entry.Calls.Span[i];
            CallRecord actual = decoded.Calls.Span[i];
            actual.ClientId.Should().Be(expected.ClientId);
            actual.Seq.Should().Be(expected.Seq);
            actual.ClientAck.Should().Be(expected.ClientAck);
            actual.Durable.Should().Be(expected.Durable);
            actual.Failed.Should().Be(expected.Failed);
            actual.Result.ToArray().Should().Equal(expected.Result.ToArray());
        }
    }

    [Fact]
    public void WatermarkIsContiguousApplied()
    {
        var state = new PartitionState<long, LongCodec>(Options);

        state.Apply(Entry(1, 5, Call(1, 1)));
        state.Apply(Entry(2, 5, Call(1, 2)));
        state.Apply(Entry(3, 5, Call(1, 3)));

        state.Watermark(1, 5).Should().Be(3);
        state.Watermark(2, 5).Should().Be(0);
        state.TryGetWatermark(2, 5, out _).Should().BeFalse();
        state.TryGetWatermark(1, 5, out long applied).Should().BeTrue();
        applied.Should().Be(3);
    }

    [Fact]
    public void OutOfOrderApplyThrows()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        state.Apply(Entry(1, 5, Call(1, 1)));

        var act = () => state.Apply(Entry(2, 5, Call(1, 3)));

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void UnknownPairRequiresSeqAboveAck()
    {
        var rejecting = new PartitionState<long, LongCodec>(Options);
        var act = () => rejecting.Apply(Entry(1, 5, Call(1, 1, ack: 1)));
        act.Should().Throw<InvalidOperationException>();

        var accepting = new PartitionState<long, LongCodec>(Options);
        accepting.Apply(Entry(1, 5, Call(1, 3, ack: 1)));
        accepting.Watermark(1, 5).Should().Be(3);
    }

    // Registro recreado por una repeticion vieja tras expirar (Applied 2) y cliente que ya vio aplicado hasta 7.
    [Fact]
    public void KnownPairBelowAckResumesFromAck()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        state.Apply(Entry(1, 5, Call(1, 2, ack: 1)));

        state.Apply(Entry(2, 5, Call(1, 8, ack: 7)));
        state.Watermark(1, 5).Should().Be(8);

        var skip = () => state.Apply(Entry(3, 5, Call(1, 10, ack: 7)));
        skip.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ExpiredClientResumesFromAckBaseline()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        for (long seq = 1; seq <= 5; seq++) state.Apply(Entry(0, 5, Call(1, seq)));

        // Otro cliente toca el log mas de DedupRetentionMs despues: el barrido expira el registro del cliente 1.
        state.Apply(Entry(600_001, 5, Call(2, 1)));
        state.Watermark(1, 5).Should().Be(0);

        state.Apply(Entry(600_002, 5, Call(1, 6, ack: 5)));

        state.Watermark(1, 5).Should().Be(6);
    }

    // Registro recreado por encima del ack tras expirar: de los seqs entre el ack y el primero aplicado no se sabe el desenlace.
    [Fact]
    public void RecreatedAboveTheAckMarksTheGapAsDropped()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        for (long seq = 1; seq <= 7; seq++) state.Apply(Entry(0, 5, Call(1, seq, failed: seq == 6, result: [6])));
        state.Apply(Entry(600_001, 5, Call(2, 1)));

        state.Apply(Entry(600_002, 5, Call(1, 8, ack: 5)));

        state.OutcomeDropped(1, 5, 6).Should().BeTrue();
        state.OutcomeDropped(1, 5, 7).Should().BeTrue();
        state.OutcomeDropped(1, 5, 8).Should().BeFalse();
        state.OutcomeDropped(2, 5, 1).Should().BeFalse();
    }

    // Cliente que nunca hace ack: la lista de resultados queda en MaxStoredOutcomes tirando los mas viejos, y el snapshot conserva
    // la frontera de lo tirado.
    [Fact]
    public void StoredOutcomesAreCappedPerPair()
    {
        var state = new PartitionState<long, LongCodec>(new PartitionOptions { MaxStoredOutcomes = 4 });
        for (long seq = 1; seq <= 7; seq++)
            state.Apply(Entry(seq, 5, Call(1, seq, durable: seq != 2, failed: seq == 2, result: new byte[] { (byte)seq })));

        var snapshot = new ArrayBufferWriter<byte>();
        state.WriteSnapshot(snapshot);
        var restored = PartitionState<long, LongCodec>.ReadSnapshot(snapshot.WrittenMemory, new PartitionOptions { MaxStoredOutcomes = 4 });
        foreach (var s in new[] { state, restored })
        {
            for (long seq = 1; seq <= 3; seq++)
            {
                s.TryGetOutcome(1, 5, seq, out _, out _).Should().BeFalse();
                s.OutcomeDropped(1, 5, seq).Should().BeTrue();
            }

            for (long seq = 4; seq <= 7; seq++)
            {
                s.TryGetOutcome(1, 5, seq, out _, out ReadOnlyMemory<byte> result).Should().BeTrue();
                result.ToArray().Should().Equal((byte)seq);
                s.OutcomeDropped(1, 5, seq).Should().BeFalse();
            }

            s.OutcomeDropped(2, 5, 1).Should().BeFalse();
        }

        // La captura para serializar fuera de hilo (spec 6.2) escribe los mismos bytes, aunque el estado cambie despues de capturar.
        var view = state.Capture();
        state.Apply(Entry(8, 5, Call(1, 8, durable: true, result: [9])));
        var captured = new ArrayBufferWriter<byte>();
        view.Write(captured);
        captured.WrittenSpan.SequenceEqual(snapshot.WrittenSpan).Should().BeTrue();
    }

    [Fact]
    public void StaleUnsweptRecordSweptByAnotherEntryDoesNotPoison()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        for (long seq = 1; seq <= 5; seq++) state.Apply(Entry(0, 5, Call(1, seq)));

        // La entrada de otro cliente barre el registro caducado antes de que aplique la del cliente 1 (ack menor que Applied).
        state.Apply(Entry(600_001, 5, Call(2, 1)));
        state.Apply(Entry(600_002, 5, Call(1, 6, ack: 3)));

        state.Watermark(1, 5).Should().Be(6);
    }

    [Fact]
    public void SweepRunsAfterCallsInSameEntry()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        for (long seq = 1; seq <= 4; seq++) state.Apply(Entry(0, 5, Call(1, seq)));
        state.Apply(Entry(0, 5, Call(1, 5, durable: true, result: new byte[] { 5 })));

        // El registro ya caduco para el barrido, pero la propia entrada lo toca antes de barrer: el resultado de seq 5 sobrevive.
        state.Apply(Entry(600_001, 5, Call(1, 6)));

        state.Watermark(1, 5).Should().Be(6);
        state.TryGetOutcome(1, 5, 5, out _, out _).Should().BeTrue();
    }

    [Fact]
    public void TruncatedEntryThrows()
    {
        var writer = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(writer, new KeyEntry<long>(42, 7, true, new byte[] { 1, 2 }, new[]
        {
            Call(1, 5, ack: 4, durable: true, result: new byte[] { 9, 9 }),
            Call(2, 1, failed: true, result: new byte[] { 0xEE }),
        }));
        byte[] bytes = writer.WrittenMemory.ToArray();

        for (int length = 0; length < bytes.Length; length++)
        {
            ReadOnlyMemory<byte> truncated = bytes.AsMemory(0, length);
            var act = () => KeyEntryCodec<long, LongCodec>.Read(truncated);
            act.Should().Throw<InvalidDataException>($"con {length} de {bytes.Length} bytes");
        }
    }

    [Fact]
    public void OversizedLengthPrefixThrows()
    {
        var writer = new ArrayBufferWriter<byte>();
        Varint.WriteByte(writer, 1);
        Varint.Write(writer, 0);
        LongCodec.Write(writer, 7);
        Varint.WriteByte(writer, 1);
        Varint.Write(writer, 1_000_000);

        var act = () => KeyEntryCodec<long, LongCodec>.Read(writer.WrittenMemory);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void ElevenByteVarintThrows()
    {
        byte[] eleven = Enumerable.Repeat((byte)0x80, 11).ToArray();
        byte[] overflow = Enumerable.Repeat((byte)0x80, 9).Append((byte)0x02).ToArray();

        var act = () => ReadVarint(eleven);
        act.Should().Throw<InvalidDataException>();
        var overflowAct = () => ReadVarint(overflow);
        overflowAct.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void BadFormatTagThrows()
    {
        var writer = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(writer, Entry(1, 7, Call(1, 1)));
        byte[] bytes = writer.WrittenMemory.ToArray();
        bytes[0] = 2;

        var act = () => KeyEntryCodec<long, LongCodec>.Read(bytes);
        var snapshotAct = () => PartitionState<long, LongCodec>.ReadSnapshot(new byte[] { 3 }, Options);

        act.Should().Throw<InvalidDataException>();
        snapshotAct.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void InvalidFlagBytesThrow()
    {
        var badHasState = new ArrayBufferWriter<byte>();
        Varint.WriteByte(badHasState, 1);
        Varint.Write(badHasState, 0);
        LongCodec.Write(badHasState, 7);
        Varint.WriteByte(badHasState, 2);

        var badFlags = new ArrayBufferWriter<byte>();
        Varint.WriteByte(badFlags, 1);
        Varint.Write(badFlags, 0);
        LongCodec.Write(badFlags, 7);
        Varint.WriteByte(badFlags, 0);
        Varint.Write(badFlags, 1);
        Varint.WriteFixed64(badFlags, 1);
        Varint.Write(badFlags, 1);
        Varint.Write(badFlags, 1);
        Varint.WriteByte(badFlags, 4);

        // Snapshot con un registro cuyo byte de fallo vale 2.
        var badSnapshot = new ArrayBufferWriter<byte>();
        Varint.WriteByte(badSnapshot, 2);
        Varint.Write(badSnapshot, 0);
        Varint.Write(badSnapshot, 0);
        Varint.Write(badSnapshot, 0);
        Varint.Write(badSnapshot, 1);
        Varint.WriteFixed64(badSnapshot, 1);
        LongCodec.Write(badSnapshot, 7);
        Varint.Write(badSnapshot, 1);
        Varint.Write(badSnapshot, 0);
        Varint.Write(badSnapshot, 0);
        Varint.Write(badSnapshot, 1);
        Varint.Write(badSnapshot, 1);
        Varint.WriteByte(badSnapshot, 2);
        Varint.WriteBytes(badSnapshot, ReadOnlySpan<byte>.Empty);

        var stateAct = () => KeyEntryCodec<long, LongCodec>.Read(badHasState.WrittenMemory);
        var flagsAct = () => KeyEntryCodec<long, LongCodec>.Read(badFlags.WrittenMemory);
        var snapshotAct = () => PartitionState<long, LongCodec>.ReadSnapshot(badSnapshot.WrittenMemory, Options);

        stateAct.Should().Throw<InvalidDataException>();
        flagsAct.Should().Throw<InvalidDataException>();
        snapshotAct.Should().Throw<InvalidDataException>();
    }

    static void ReadVarint(byte[] bytes)
    {
        ReadOnlySpan<byte> span = bytes;
        Varint.Read(ref span);
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(3, 4)]
    [InlineData(0, 1)]
    public void InvalidAckDeltaThrows(long seq, ulong ackDelta)
    {
        var writer = new ArrayBufferWriter<byte>();
        Varint.WriteByte(writer, 1);
        Varint.Write(writer, 0);
        LongCodec.Write(writer, 7);
        Varint.WriteByte(writer, 0);
        Varint.Write(writer, 1);
        Varint.WriteFixed64(writer, 1);
        Varint.Write(writer, (ulong)seq);
        Varint.Write(writer, ackDelta);
        Varint.WriteByte(writer, 0);

        var act = () => KeyEntryCodec<long, LongCodec>.Read(writer.WrittenMemory);

        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void AckIsWrittenAsDeltaFromSeq()
    {
        var writer = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(writer, Entry(1, 7, Call(1, 1_000_000, ack: 999_999)));
        var nearZeroAck = new ArrayBufferWriter<byte>();
        KeyEntryCodec<long, LongCodec>.Write(nearZeroAck, Entry(1, 7, Call(1, 1_000_000, ack: 1)));

        // Delta 1 cabe en un byte; un ack lejano del seq necesita los mismos bytes que el seq.
        nearZeroAck.WrittenCount.Should().Be(writer.WrittenCount + 2);
        var write = () => KeyEntryCodec<long, LongCodec>.Write(new ArrayBufferWriter<byte>(), Entry(1, 7, Call(1, 2, ack: 2)));
        write.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DurableResultKeptUntilClientAck()
    {
        var state = new PartitionState<long, LongCodec>(Options);
        state.Apply(Entry(1, 5, Call(1, 1, durable: true, result: new byte[] { 7 })));

        state.TryGetOutcome(1, 5, 1, out bool failed, out ReadOnlyMemory<byte> result).Should().BeTrue();
        failed.Should().BeFalse();
        result.ToArray().Should().Equal(new byte[] { 7 });

        state.Apply(Entry(2, 5, Call(1, 2, ack: 1)));

        state.TryGetOutcome(1, 5, 1, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void FailedOutcomeIsStored()
    {
        var state = new PartitionState<long, LongCodec>(Options);

        state.Apply(Entry(1, 5, Call(1, 1, failed: true, result: new byte[] { 0xEE })));

        state.TryGetOutcome(1, 5, 1, out bool failed, out ReadOnlyMemory<byte> result).Should().BeTrue();
        failed.Should().BeTrue();
        result.ToArray().Should().Equal(new byte[] { 0xEE });
    }

    [Fact]
    public void DedupExpiresByEntryTimestamp()
    {
        var expires = new PartitionState<long, LongCodec>(Options);
        expires.Apply(Entry(0, 5, Call(1, 1)));
        expires.Apply(Entry(600_001, 5, Call(2, 1)));

        var stays = new PartitionState<long, LongCodec>(Options);
        stays.Apply(Entry(0, 5, Call(1, 1)));
        stays.Apply(Entry(599_999, 5, Call(2, 1)));

        expires.Watermark(1, 5).Should().Be(0);
        stays.Watermark(1, 5).Should().Be(1);
    }

    [Fact]
    public void SnapshotRestoreIsEquivalentToReplay()
    {
        var random = new Random(7);
        var entries = new List<KeyEntry<long>>();
        var applied = new Dictionary<(ulong, long), long>();
        var lastTouch = new Dictionary<(ulong, long), long>();
        var idOf = new Dictionary<(int Slot, long Key), ulong>();
        ulong nextId = 1;
        long now = 0;
        for (int i = 0; i < 200; i++)
        {
            // Saltos grandes de vez en cuando para que haya expiraciones y el cursor de barrido importe.
            now += random.Next(8) == 0 ? random.Next(300_000, 700_000) : random.Next(0, 60_000);
            long key = random.Next(3);
            var calls = new CallRecord[random.Next(1, 4)];
            for (int c = 0; c < calls.Length; c++)
            {
                // Un par inactivo mas de DedupRetentionMs vuelve con id nuevo: el generador no modela el barrido, asi que el ack aleatorio solo es valido en pares conocidos.
                int slot = random.Next(1, 5);
                if (!idOf.TryGetValue((slot, key), out ulong client)) idOf[(slot, key)] = client = nextId++;
                if (lastTouch.TryGetValue((client, key), out long last) && now - last > 600_000) idOf[(slot, key)] = client = nextId++;
                applied.TryGetValue((client, key), out long previous);
                long seq = previous + 1;
                applied[(client, key)] = seq;
                lastTouch[(client, key)] = now;

                long ack = random.Next(0, (int)seq);
                bool failed = random.Next(10) == 0;
                bool durable = failed || random.Next(2) == 0;
                calls[c] = new CallRecord(client, seq, ack, durable, failed, durable ? RandomBytes(random) : Array.Empty<byte>());
            }

            bool hasState = random.Next(2) == 0;
            ReadOnlyMemory<byte> state = hasState ? RandomBytes(random) : default;
            entries.Add(new KeyEntry<long>(now, key, hasState, state, calls));
        }

        var full = new PartitionState<long, LongCodec>(Options);
        var prefix = new PartitionState<long, LongCodec>(Options);
        for (int i = 0; i < 120; i++)
        {
            full.Apply(entries[i]);
            prefix.Apply(entries[i]);
        }

        var snapshot = new ArrayBufferWriter<byte>();
        prefix.WriteSnapshot(snapshot);
        var restored = PartitionState<long, LongCodec>.ReadSnapshot(snapshot.WrittenMemory, Options);
        for (int i = 120; i < 200; i++)
        {
            full.Apply(entries[i]);
            restored.Apply(entries[i]);
            Observe(restored, nextId).Should().Be(Observe(full, nextId), $"tras la entrada {i}");
        }

        full.DedupCount.Should().BeLessThan(applied.Count, "el escenario debe ejercitar expiraciones");
    }
}
