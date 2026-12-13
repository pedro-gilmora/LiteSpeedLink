using System.Buffers;
using System.Diagnostics;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Preparacion del pentest: fuzzing por mutacion de los decodificadores que leen bytes de la red. Semillas validas de los escritores reales,
/// mutadas (bits cambiados, bytes extremos, recortes, inserciones, trozos repetidos) con semilla fija. Cada entrada mal formada debe dar
/// InvalidDataException (el contrato de estos lectores, que el host cuenta y descarta) o leerse: nunca otra excepcion, ni mas de 1 s, ni
/// mas de 16 MB asignados. LSL_FUZZ_ITERATIONS cambia las vueltas por decodificador (por defecto 20.000).
/// </summary>
public class WireFuzzTest
{
    static readonly int Iterations = int.TryParse(Environment.GetEnvironmentVariable("LSL_FUZZ_ITERATIONS"), out int n) ? n : 20_000;

    static byte[] Bytes(Action<ArrayBufferWriter<byte>> write)
    {
        var writer = new ArrayBufferWriter<byte>();
        write(writer);
        return writer.WrittenSpan.ToArray();
    }

    static readonly RaftConfig Config = new(3, [1, 2, 3], [4]);

    public static IEnumerable<object[]> Decoders => Targets.Keys.Select(static k => new object[] { k });

    static readonly Dictionary<string, (byte[][] Seeds, Action<byte[]> Decode)> Targets = new()
    {
        // Tramas Raft de un par identificado como host (defensa en profundidad: un host es de confianza).
        ["RaftWire.ReadBatch"] = ([
            Bytes(w => RaftWire.WriteBatch(w, [new RaftEnvelope(1, 2, new RaftMessage
            {
                Type = RaftMessageType.Append, From = 1, To = 3, Term = 1L << 40, LogTerm = 77, Index = 123_456_789_012, Commit = 9, Reject = true,
                Leased = true, RejectHint = 42, Round = 5, Incarnation = 6, Snapshot = new RaftSnapshot(100, 2, new byte[] { 9, 9 }),
                Entries = [new RaftEntry(3, 10, RaftEntryKind.Normal, new byte[] { 1, 2, 3 }), new RaftEntry(3, 11, RaftEntryKind.Noop, default)],
            })])),
            Bytes(w => RaftWire.WriteBatch(w, [
                new RaftEnvelope(7, 0, new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 3 }),
                new RaftEnvelope(7, 1, new RaftMessage { Type = RaftMessageType.AppendResponse, From = 1, To = 2, Term = 3, Index = 40 }),
            ])),
        ], bytes => RaftWire.ReadBatch(bytes, [])),

        // Cuerpos de llamada y de suscripcion: cualquier certificado de cliente del cluster.
        ["GrainWire.ReadRequestPrefix"] = ([Bytes(w => GrainWire.WriteRequestPrefix(w, 0xDEADBEEF, 1_000_000, 999_990))], bytes =>
        {
            ReadOnlySpan<byte> source = bytes;
            GrainWire.ReadRequestPrefix(ref source, out _, out _, out _);
        }),
        ["GrainWire.ReadSubscribeCursor"] = ([
            Bytes(w => GrainWire.WriteSubscribeCursor(w, new GrainPosition(4, 1000, 3), 77, new GrainPosition(2, 10, int.MaxValue))),
            Bytes(w => GrainWire.WriteSubscribeCursor(w, null, 0)),
        ], bytes =>
        {
            ReadOnlySpan<byte> source = bytes;
            GrainWire.ReadSubscribeCursor(ref source, out _, out _, out _);
        }),
        ["GrainWire.ReadSubscribeStart"] = ([Bytes(w => GrainWire.WriteSubscribeStart(w, new GrainPosition(9, 123_456, int.MaxValue), 99))], bytes =>
        {
            ReadOnlySpan<byte> source = bytes;
            GrainWire.ReadSubscribeStart(ref source, out _, out _);
        }),

        // Respuestas que lee el cliente.
        ["GrainWire.ReadResponse"] = ([
            Bytes(w => GrainWire.WriteResponse(w, new GrainReply(CallStatus.Ok, 12, 0, 0, new byte[] { 1, 2, 3, 4 }))),
            Bytes(w => GrainWire.WriteResponse(w, new GrainReply(CallStatus.NotLeader, 0, 3, 250, default))),
        ], bytes => GrainWire.ReadResponse(bytes)),
        ["GrainWire.ReadStreamItem"] = ([
            Bytes(w => GrainWire.WriteStreamItem(w, new StreamItem(StreamItemKind.Event, new GrainPosition(2, 40, 1), 39, new byte[] { 5, 6 }))),
        ], bytes => GrainWire.ReadStreamItem(bytes)),

        // Configuracion de membresia dentro de entradas y snapshots.
        ["RaftConfig.Decode"] = ([Bytes(Config.Write)], bytes => RaftConfig.Decode(bytes)),
    };

    [Theory]
    [MemberData(nameof(Decoders))]
    public void MalformedInputIsRejectedCleanly(string decoder)
    {
        var (seeds, decode) = Targets[decoder];
        foreach (byte[] seed in seeds) decode(seed);

        var rng = new Random(decoder.Length * 7919 + 17);
        var failures = new List<string>();
        for (int i = 0; i < Iterations && failures.Count < 5; i++)
        {
            byte[] input = Mutate(seeds[rng.Next(seeds.Length)], rng);
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            try
            {
                decode(input);
            }
            catch (InvalidDataException)
            {
            }
            catch (Exception ex)
            {
                failures.Add($"{ex.GetType().Name}: {ex.Message} for {Convert.ToHexString(input)}");
                continue;
            }

            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (ms > 1000 || bytes > 16 << 20) failures.Add($"{ms:F0} ms, {bytes >> 20} MB for {Convert.ToHexString(input)}");
        }

        failures.Should().BeEmpty($"{decoder} must reject malformed input with InvalidDataException ({Iterations} inputs)");
    }

    static byte[] Mutate(byte[] seed, Random rng)
    {
        var bytes = new List<byte>(seed);
        for (int m = 1 + rng.Next(4); m > 0; m--)
        {
            int at = bytes.Count == 0 ? 0 : rng.Next(bytes.Count);
            switch (rng.Next(7))
            {
                case 0 when bytes.Count > 0: bytes[at] ^= (byte)(1 << rng.Next(8)); break;
                case 1 when bytes.Count > 0: bytes[at] = (byte)(rng.Next(2) == 0 ? 0xFF : 0x80); break;
                case 2 when bytes.Count > 0: bytes[at] = (byte)rng.Next(256); break;
                case 3: bytes.RemoveRange(at, rng.Next(bytes.Count - at + 1)); break;
                case 4: bytes.InsertRange(at, Enumerable.Range(0, 1 + rng.Next(9)).Select(_ => (byte)rng.Next(256))); break;
                case 5 when bytes.Count > 0: bytes.InsertRange(at, Enumerable.Repeat((byte)0xFF, 1 + rng.Next(10))); break;
                case 6 when bytes.Count > 1:
                    int from = rng.Next(bytes.Count), length = rng.Next(Math.Min(16, bytes.Count - from)) + 1;
                    bytes.InsertRange(at, bytes.GetRange(from, length));
                    break;
            }
        }

        return [.. bytes];
    }
}
