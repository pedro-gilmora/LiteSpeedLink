using System.Buffers;
using System.Runtime.InteropServices;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Flags en el byte de formato: bit 0 durable, bit 1 fallido. Result solo viaja si Durable || Failed.
// Op, Clock y Args solo en un entry Log (spec 6.1): la llamada se reaplica con ellos en vez de llevar el estado.
public readonly record struct CallRecord(ulong ClientId, long Seq, long ClientAck, bool Durable, bool Failed, ReadOnlyMemory<byte> Result)
{
    public int Op { get; init; }

    /// <summary>Reloj de la llamada en tiempo de log (el que vio el handler); nunca posterior al sello del entry.</summary>
    public long Clock { get; init; }

    public ReadOnlyMemory<byte> Args { get; init; }
}

public readonly record struct KeyEntry<TKey>(long Timestamp, TKey Key, bool HasState, ReadOnlyMemory<byte> State, ReadOnlyMemory<CallRecord> Calls)
{
    /// <summary>Eventos publicados por las llamadas del entry, en orden (spec 6.9); su numero es el ordinal de la posicion.</summary>
    public ReadOnlyMemory<ReadOnlyMemory<byte>> Events { get; init; }

    /// <summary>Entry de una unidad Log: sin estado; cada llamada lleva su operacion, reloj y args para reaplicarla.</summary>
    public bool Log { get; init; }
}

public static class KeyEntryCodec<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    // 1: sin eventos (los bytes de siempre: una unidad sin eventos no paga nada). 2: con eventos tras las llamadas. 3 y 4: Log, sin y con eventos.
    const byte FormatTag = 1;
    const byte FormatWithEvents = 2;
    const byte FormatLog = 3;
    const byte FormatLogWithEvents = 4;

    public static void Write(IBufferWriter<byte> writer, in KeyEntry<TKey> entry)
        => Write(writer, entry.Timestamp, entry.Key, entry.HasState, entry.State, entry.Calls.Span, entry.Events.Span, entry.Log);

    // Sin KeyEntry: el lider escribe las llamadas del lote desde su lista, sin copiarlas a un array.
    public static void Write(IBufferWriter<byte> writer, long timestamp, TKey key, bool hasState, ReadOnlyMemory<byte> state, ReadOnlySpan<CallRecord> calls,
        ReadOnlySpan<ReadOnlyMemory<byte>> events = default, bool log = false)
    {
        if (log && hasState) throw new ArgumentException("Un entry Log no lleva estado.", nameof(hasState));
        Varint.WriteByte(writer, log ? events.IsEmpty ? FormatLog : FormatLogWithEvents : events.IsEmpty ? FormatTag : FormatWithEvents);
        Varint.Write(writer, (ulong)timestamp);
        TCodec.Write(writer, key);
        if (!log)
        {
            Varint.WriteByte(writer, hasState ? (byte)1 : (byte)0);
            if (hasState) Varint.WriteBytes(writer, state.Span);
        }

        Varint.Write(writer, (ulong)calls.Length);
        foreach (CallRecord call in calls)
        {
            Varint.WriteFixed64(writer, call.ClientId);
            Varint.Write(writer, (ulong)call.Seq);

            // ClientAck como delta Seq - ClientAck (>= 1): la admision garantiza 0 <= ClientAck < Seq, y el delta suele caber en un byte.
            if (call.ClientAck < 0 || call.ClientAck >= call.Seq) throw new ArgumentException("ClientAck fuera de [0, Seq).", nameof(calls));
            Varint.Write(writer, (ulong)(call.Seq - call.ClientAck));
            Varint.WriteByte(writer, (byte)((call.Durable ? 1 : 0) | (call.Failed ? 2 : 0)));
            if (call.Durable || call.Failed) Varint.WriteBytes(writer, call.Result.Span);
            if (!log) continue;

            // El reloj como delta al sello (>= 0; suele caber en un byte): el lider lo fija al admitir con el mismo Stamp, antes del entry.
            if (call.Clock > timestamp || call.Clock < 0) throw new ArgumentException("Clock fuera de [0, Timestamp].", nameof(calls));
            Varint.Write(writer, (uint)call.Op);
            Varint.Write(writer, (ulong)(timestamp - call.Clock));
            Varint.WriteBytes(writer, call.Args.Span);
        }

        if (events.IsEmpty) return;
        Varint.Write(writer, (ulong)events.Length);
        foreach (ReadOnlyMemory<byte> e in events) Varint.WriteBytes(writer, e.Span);
    }

    public static KeyEntry<TKey> Read(ReadOnlyMemory<byte> data)
    {
        CallRecord[]? calls = null;
        return Read(data, ref calls, exact: true);
    }

    /// <summary>
    /// Como <see cref="Read(ReadOnlyMemory{byte})"/>, pero las llamadas van en <paramref name="scratch"/> (crece si no caben): el
    /// <see cref="KeyEntry{TKey}.Calls"/> devuelto solo vale hasta la siguiente lectura con el mismo scratch.
    /// </summary>
    public static KeyEntry<TKey> Read(ReadOnlyMemory<byte> data, ref CallRecord[]? scratch) => Read(data, ref scratch, exact: false);

    static KeyEntry<TKey> Read(ReadOnlyMemory<byte> data, ref CallRecord[]? scratch, bool exact)
    {
        ReadOnlySpan<byte> source = data.Span;
        byte format = Varint.ReadByte(ref source);
        if (format is not (FormatTag or FormatWithEvents or FormatLog or FormatLogWithEvents)) throw new InvalidDataException("Formato de entrada desconocido.");
        bool log = format >= FormatLog;

        long timestamp = (long)Varint.Read(ref source);
        TKey key = TCodec.Read(ref source);
        bool hasState = false;
        if (!log)
        {
            byte hasStateByte = Varint.ReadByte(ref source);
            if (hasStateByte > 1) throw new InvalidDataException("Byte de estado invalido.");
            hasState = hasStateByte == 1;
        }

        ReadOnlyMemory<byte> state = hasState ? Keep(data, ref source) : default;

        int count = Varint.ReadCount(ref source);
        if (scratch is null || scratch.Length < count || (exact && scratch.Length != count))
        {
            scratch = new CallRecord[exact ? count : Math.Max(count, 4)];
        }

        CallRecord[] calls = scratch;
        for (int i = 0; i < count; i++)
        {
            ulong clientId = Varint.ReadFixed64(ref source);
            long seq = (long)Varint.Read(ref source);
            ulong ackDelta = Varint.Read(ref source);
            if (seq < 1 || ackDelta == 0 || ackDelta > (ulong)seq) throw new InvalidDataException("Seq o delta de ack invalidos.");
            long clientAck = seq - (long)ackDelta;
            byte flags = Varint.ReadByte(ref source);
            if (flags > 3) throw new InvalidDataException("Flags de llamada invalidos.");
            bool durable = (flags & 1) != 0;
            bool failed = (flags & 2) != 0;
            ReadOnlyMemory<byte> result = durable || failed ? Keep(data, ref source) : default;
            calls[i] = new CallRecord(clientId, seq, clientAck, durable, failed, result);
            if (!log) continue;

            ulong op = Varint.Read(ref source);
            ulong clockDelta = Varint.Read(ref source);
            if (op > uint.MaxValue || clockDelta > (ulong)timestamp) throw new InvalidDataException("Operacion o reloj de llamada invalidos.");
            calls[i] = calls[i] with { Op = (int)(uint)op, Clock = timestamp - (long)clockDelta, Args = Keep(data, ref source) };
        }

        ReadOnlyMemory<ReadOnlyMemory<byte>> events = format is FormatWithEvents or FormatLogWithEvents ? ReadEvents(data, ref source) : default;
        if (!source.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras la entrada.");
        return new KeyEntry<TKey>(timestamp, key, hasState, state, calls.AsMemory(0, count)) { Events = events, Log = log };
    }

    // Los eventos se retienen como un solo bloque (apuntado o copiado una vez, como Keep) y cada uno es un trozo: sin un array por evento.
    static ReadOnlyMemory<ReadOnlyMemory<byte>> ReadEvents(ReadOnlyMemory<byte> data, ref ReadOnlySpan<byte> source)
    {
        int count = Varint.ReadCount(ref source);
        if (count == 0) throw new InvalidDataException("Entrada con eventos sin eventos.");

        int start = data.Length - source.Length;
        ReadOnlySpan<byte> scan = source;
        for (int i = 0; i < count; i++) Varint.ReadBytes(ref scan);
        int length = source.Length - scan.Length;
        ReadOnlyMemory<byte> block = KeepBlock(data, start, length);
        source = scan;

        var events = new ReadOnlyMemory<byte>[count];
        ReadOnlySpan<byte> walk = block.Span;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> value = Varint.ReadBytes(ref walk);
            int offset = block.Length - walk.Length - value.Length;
            events[i] = block.Slice(offset, value.Length);
        }

        return events;
    }

    static ReadOnlyMemory<byte> KeepBlock(ReadOnlyMemory<byte> data, int start, int length)
    {
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length
            && data.Length <= 2 * length + 64)
        {
            return data.Slice(start, length);
        }

        return data.Slice(start, length).ToArray();
    }

    // El estado y los resultados aplicados viven mas que el entry. Si el entry es un array propio (el del lider, o el de un seguidor que
    // recibio un solo entry) y no mucho mayor que el valor, se apunta a el: retener el entry cuesta como mucho el valor mas 64 bytes. Si no
    // (bloque de varios entries de una trama, o un entry con mucho mas que el valor), se copia: retendria el resto hasta que el valor cambie.
    static ReadOnlyMemory<byte> Keep(ReadOnlyMemory<byte> data, ref ReadOnlySpan<byte> source)
    {
        ReadOnlySpan<byte> value = Varint.ReadBytes(ref source);
        if (value.IsEmpty) return default;

        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length
            && data.Length <= 2 * value.Length + 64)
        {
            int offset = data.Length - source.Length - value.Length;
            return data.Slice(offset, value.Length);
        }

        return value.ToArray();
    }
}
