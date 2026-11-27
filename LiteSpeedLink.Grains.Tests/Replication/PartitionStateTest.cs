using System.Buffers;
using System.Buffers.Binary;
using System.Text;

using FluentAssertions;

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

    // Vuelca todo lo observable: watermarks, resultados almacenados, estados y tamanos.
    static string Observe(PartitionState<long, LongCodec> state)
    {
        var sb = new StringBuilder();
        for (ulong client = 1; client <= 4; client++)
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
        decoded.Calls[1].Failed.Should().BeTrue();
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
    public void UnknownPairRequiresAckPlusOne()
    {
        var state = new PartitionState<long, LongCodec>(Options);

        var act = () => state.Apply(Entry(1, 5, Call(1, 3, ack: 1)));

        act.Should().Throw<InvalidOperationException>();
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
            Observe(restored).Should().Be(Observe(full), $"tras la entrada {i}");
        }

        full.DedupCount.Should().BeLessThan(applied.Count, "el escenario debe ejercitar expiraciones");
    }
}
