using System.Buffers;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Flags en el byte de formato: bit 0 durable, bit 1 fallido. Result solo viaja si Durable || Failed.
public readonly record struct CallRecord(ulong ClientId, long Seq, long ClientAck, bool Durable, bool Failed, ReadOnlyMemory<byte> Result);

public readonly record struct KeyEntry<TKey>(long Timestamp, TKey Key, bool HasState, ReadOnlyMemory<byte> State, CallRecord[] Calls);

public static class KeyEntryCodec<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    const byte FormatTag = 1;

    public static void Write(IBufferWriter<byte> writer, in KeyEntry<TKey> entry)
        => Write(writer, entry.Timestamp, entry.Key, entry.HasState, entry.State, entry.Calls);

    // Sin KeyEntry: el lider escribe las llamadas del lote desde su lista, sin copiarlas a un array.
    public static void Write(IBufferWriter<byte> writer, long timestamp, TKey key, bool hasState, ReadOnlyMemory<byte> state, ReadOnlySpan<CallRecord> calls)
    {
        Varint.WriteByte(writer, FormatTag);
        Varint.Write(writer, (ulong)timestamp);
        TCodec.Write(writer, key);
        Varint.WriteByte(writer, hasState ? (byte)1 : (byte)0);
        if (hasState) Varint.WriteBytes(writer, state.Span);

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
        }
    }

    public static KeyEntry<TKey> Read(ReadOnlyMemory<byte> data)
    {
        ReadOnlySpan<byte> source = data.Span;
        if (Varint.ReadByte(ref source) != FormatTag) throw new InvalidDataException("Formato de entrada desconocido.");

        long timestamp = (long)Varint.Read(ref source);
        TKey key = TCodec.Read(ref source);
        byte hasStateByte = Varint.ReadByte(ref source);
        if (hasStateByte > 1) throw new InvalidDataException("Byte de estado invalido.");
        bool hasState = hasStateByte == 1;

        // Copias a proposito: el estado y los resultados aplicados viven mas que el entry, y apuntar al buffer del log impediria
        // liberar los entries compactados.
        ReadOnlyMemory<byte> state = hasState ? Varint.ReadBytes(ref source).ToArray() : default;

        int count = Varint.ReadCount(ref source);
        var calls = new CallRecord[count];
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
            ReadOnlyMemory<byte> result = durable || failed ? Varint.ReadBytes(ref source).ToArray() : default;
            calls[i] = new CallRecord(clientId, seq, clientAck, durable, failed, result);
        }

        if (!source.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras la entrada.");
        return new KeyEntry<TKey>(timestamp, key, hasState, state, calls);
    }
}
