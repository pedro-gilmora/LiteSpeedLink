using System.Buffers;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public readonly record struct RaftEnvelope(int Unit, int Partition, RaftMessage Message);

// Lote por ciclo de host: [count]([unit][partition][message])*. Todo entero es varint sin signo salvo Index (zigzag: las respuestas
// a un termino obsoleto usan -1). Los lectores copian los bytes de datos: no apuntan al buffer de entrada.
public static class RaftWire
{
    public static void WriteBatch(IBufferWriter<byte> writer, ReadOnlySpan<RaftEnvelope> envelopes)
    {
        Varint.Write(writer, (ulong)envelopes.Length);
        foreach (RaftEnvelope envelope in envelopes)
        {
            WriteEnvelope(writer, envelope);
        }
    }

    // Un sobre sin el contador del lote: el pump los acumula y parte el lote de un par en tramas de tamano acotado (WriteFrame).
    internal static void WriteEnvelope(IBufferWriter<byte> writer, in RaftEnvelope envelope)
    {
        GrainWire.WriteLong(writer, envelope.Unit);
        GrainWire.WriteLong(writer, envelope.Partition);
        WriteMessage(writer, envelope.Message);
    }

    // Lote con count sobres ya escritos con WriteEnvelope: mismo formato que WriteBatch.
    internal static void WriteFrame(IBufferWriter<byte> writer, int count, ReadOnlySpan<byte> envelopes)
    {
        Varint.Write(writer, (ulong)count);
        envelopes.CopyTo(writer.GetSpan(envelopes.Length));
        writer.Advance(envelopes.Length);
    }

    public static void ReadBatch(ReadOnlyMemory<byte> data, List<RaftEnvelope> into)
    {
        into.Clear();
        try
        {
            ReadOnlySpan<byte> source = data.Span;
            int count = Varint.ReadCount(ref source);
            for (int i = 0; i < count; i++)
            {
                int unit = GrainWire.ReadInt(ref source);
                int partition = GrainWire.ReadInt(ref source);
                into.Add(new RaftEnvelope(unit, partition, ReadMessage(ref source)));
            }
            if (!source.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras el lote.");
        }
        catch
        {
            into.Clear();
            throw;
        }
    }

    public static void WriteMessage(IBufferWriter<byte> writer, RaftMessage message)
    {
        Varint.WriteByte(writer, (byte)message.Type);
        GrainWire.WriteLong(writer, message.From);
        GrainWire.WriteLong(writer, message.To);
        GrainWire.WriteLong(writer, message.Term);
        GrainWire.WriteLong(writer, message.LogTerm);
        Varint.Write(writer, (ulong)((message.Index << 1) ^ (message.Index >> 63)));

        RaftEntry[] entries = message.Entries;
        Varint.Write(writer, (ulong)entries.Length);
        foreach (RaftEntry entry in entries)
        {
            GrainWire.WriteLong(writer, entry.Term);
            GrainWire.WriteLong(writer, entry.Index);
            Varint.WriteByte(writer, (byte)entry.Kind);
            Varint.WriteBytes(writer, entry.Data.Span);
        }

        GrainWire.WriteLong(writer, message.Commit);
        Varint.WriteByte(writer, message.Reject ? (byte)1 : (byte)0);
        GrainWire.WriteLong(writer, message.RejectHint);
        GrainWire.WriteLong(writer, message.Round);
        GrainWire.WriteLong(writer, message.Incarnation);

        RaftSnapshot? snapshot = message.Snapshot;
        Varint.WriteByte(writer, snapshot is null ? (byte)0 : (byte)1);
        if (snapshot is null) return;
        GrainWire.WriteLong(writer, snapshot.LastIndex);
        GrainWire.WriteLong(writer, snapshot.LastTerm);
        Varint.WriteBytes(writer, snapshot.Data.Span);
    }

    public static RaftMessage ReadMessage(ref ReadOnlySpan<byte> source)
    {
        byte type = Varint.ReadByte(ref source);
        if (type > (byte)RaftMessageType.TimeoutNow) throw new InvalidDataException("Tipo de mensaje Raft invalido.");

        var message = new RaftMessage { Type = (RaftMessageType)type };
        message.From = GrainWire.ReadInt(ref source);
        message.To = GrainWire.ReadInt(ref source);
        message.Term = GrainWire.ReadLong(ref source);
        message.LogTerm = GrainWire.ReadLong(ref source);
        ulong zigzag = Varint.Read(ref source);
        message.Index = (long)(zigzag >> 1) ^ -(long)(zigzag & 1);

        // Cada entrada ocupa al menos 4 bytes (term, index, kind, longitud): se rechaza antes de reservar el array.
        ulong rawCount = Varint.Read(ref source);
        if (rawCount > (ulong)source.Length / 4) throw new InvalidDataException("Numero de entradas fuera de rango.");
        int count = (int)rawCount;
        var entries = count == 0 ? Array.Empty<RaftEntry>() : new RaftEntry[count];
        for (int i = 0; i < count; i++)
        {
            long term = GrainWire.ReadLong(ref source);
            long index = GrainWire.ReadLong(ref source);
            byte kind = Varint.ReadByte(ref source);
            if (kind > (byte)RaftEntryKind.Noop) throw new InvalidDataException("Tipo de entrada Raft invalido.");
            entries[i] = new RaftEntry(term, index, (RaftEntryKind)kind, CopyBytes(ref source));
        }
        message.Entries = entries;

        message.Commit = GrainWire.ReadLong(ref source);
        message.Reject = ReadBool(ref source);
        message.RejectHint = GrainWire.ReadLong(ref source);
        message.Round = GrainWire.ReadLong(ref source);
        message.Incarnation = GrainWire.ReadLong(ref source);

        if (ReadBool(ref source))
        {
            long lastIndex = GrainWire.ReadLong(ref source);
            long lastTerm = GrainWire.ReadLong(ref source);
            message.Snapshot = new RaftSnapshot(lastIndex, lastTerm, CopyBytes(ref source));
        }
        return message;
    }

    static ReadOnlyMemory<byte> CopyBytes(ref ReadOnlySpan<byte> source)
    {
        ReadOnlySpan<byte> bytes = Varint.ReadBytes(ref source);
        return bytes.IsEmpty ? default : bytes.ToArray();
    }

    static bool ReadBool(ref ReadOnlySpan<byte> source)
    {
        byte value = Varint.ReadByte(ref source);
        if (value > 1) throw new InvalidDataException("Byte booleano invalido.");
        return value == 1;
    }
}
