using System.Buffers;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public readonly record struct GrainReply(CallStatus Status, long Watermark, int LeaderHint, int RetryAfterMs, ReadOnlyMemory<byte> Result);

// Formatos de la spec §13. El cuerpo viaja dentro de una llamada LSL con estado Success; el estado de grano va en el cuerpo.
public static class GrainWire
{
    public static void WriteRequestPrefix(IBufferWriter<byte> writer, ulong clientId, long seq, long clientAck)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(seq, 1);
        if (clientAck < 0 || clientAck >= seq) throw new ArgumentOutOfRangeException(nameof(clientAck), "ClientAck fuera de [0, Seq).");
        Varint.WriteFixed64(writer, clientId);
        Varint.Write(writer, (ulong)seq);
        Varint.Write(writer, (ulong)(seq - clientAck));
    }

    public static void ReadRequestPrefix(ref ReadOnlySpan<byte> source, out ulong clientId, out long seq, out long clientAck)
    {
        clientId = Varint.ReadFixed64(ref source);
        ulong rawSeq = Varint.Read(ref source);
        ulong ackDelta = Varint.Read(ref source);
        if (rawSeq < 1 || rawSeq > long.MaxValue || ackDelta == 0 || ackDelta > rawSeq)
            throw new InvalidDataException("Seq o delta de ack invalidos.");
        seq = (long)rawSeq;
        clientAck = seq - (long)ackDelta;
    }

    public static void WriteResponse(IBufferWriter<byte> writer, in GrainReply reply)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reply.Watermark);
        Varint.WriteByte(writer, (byte)reply.Status);
        Varint.Write(writer, (ulong)reply.Watermark);
        switch (reply.Status)
        {
            case CallStatus.Ok:
            case CallStatus.Failed:
                if (!reply.Result.IsEmpty)
                {
                    reply.Result.Span.CopyTo(writer.GetSpan(reply.Result.Length));
                    writer.Advance(reply.Result.Length);
                }
                break;
            case CallStatus.NotLeader:
                WriteLong(writer, reply.LeaderHint);
                break;
            case CallStatus.Electing:
                WriteLong(writer, reply.RetryAfterMs);
                WriteLong(writer, reply.LeaderHint);
                break;
            case CallStatus.Pending:
                WriteLong(writer, reply.RetryAfterMs);
                break;
            case CallStatus.Retry:
            case CallStatus.Expired:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(reply), "Estado de llamada desconocido.");
        }
    }

    // El resultado de Ok y Failed es el resto del cuerpo: se devuelve como rebanada, sin copia.
    public static GrainReply ReadResponse(ReadOnlyMemory<byte> body)
    {
        ReadOnlySpan<byte> source = body.Span;
        byte status = Varint.ReadByte(ref source);
        if (status > (byte)CallStatus.Expired) throw new InvalidDataException("Estado de llamada invalido.");
        var callStatus = (CallStatus)status;
        long watermark = ReadLong(ref source);

        if (callStatus is CallStatus.Ok or CallStatus.Failed)
            return new GrainReply(callStatus, watermark, 0, 0, body.Slice(body.Length - source.Length));

        int leaderHint = 0, retryAfterMs = 0;
        if (callStatus == CallStatus.NotLeader) leaderHint = ReadInt(ref source);
        else if (callStatus is CallStatus.Electing or CallStatus.Pending) retryAfterMs = ReadInt(ref source);
        // Electing lleva tambien la pista: el lider recien elegido aun sin lease se indica a si mismo.
        if (callStatus == CallStatus.Electing) leaderHint = ReadInt(ref source);
        if (!source.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras la respuesta.");
        return new GrainReply(callStatus, watermark, leaderHint, retryAfterMs, default);
    }

    public static void WriteSubscribeCursor(IBufferWriter<byte> writer, GrainPosition? after, long committedSeen, GrainPosition? start = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(committedSeen);
        if (after is null && start is null && committedSeen != 0) throw new ArgumentException("A cursor is required for a committed index.", nameof(after));
        Varint.WriteByte(writer, (byte)((after.HasValue ? 1 : 0) | (start.HasValue ? 2 : 0)));
        if (after is { } position) WritePosition(writer, position);
        if (start is { } frontier) WriteStartPosition(writer, frontier);
        WriteLong(writer, committedSeen);
    }

    public static void ReadSubscribeCursor(ref ReadOnlySpan<byte> source, out GrainPosition? after, out long committedSeen)
        => ReadSubscribeCursor(ref source, out after, out committedSeen, out _);

    public static void ReadSubscribeCursor(ref ReadOnlySpan<byte> source, out GrainPosition? after, out long committedSeen, out GrainPosition? start)
    {
        byte flags = Varint.ReadByte(ref source);
        if (flags > 3) throw new InvalidDataException("Unknown subscription flags.");
        after = (flags & 1) != 0 ? ReadPosition(ref source) : null;
        start = (flags & 2) != 0 ? ReadStartPosition(ref source) : null;
        committedSeen = ReadLong(ref source);
        if (!source.IsEmpty || (after is null && start is null && committedSeen != 0)) throw new InvalidDataException("Invalid subscription cursor.");
    }

    public static void WriteSubscribeStart(IBufferWriter<byte> writer, GrainPosition start, long committed)
    {
        WriteStartPosition(writer, start);
        WriteLong(writer, committed);
    }

    public static void ReadSubscribeStart(ref ReadOnlySpan<byte> source, out GrainPosition start, out long committed)
    {
        start = ReadStartPosition(ref source);
        committed = ReadLong(ref source);
        if (!source.IsEmpty) throw new InvalidDataException("Bytes after the subscription frontier.");
    }

    static void WriteStartPosition(IBufferWriter<byte> writer, GrainPosition start)
    {
        if (start.Term <= 0 || start.Index <= 0 || start.Ordinal != int.MaxValue) throw new ArgumentOutOfRangeException(nameof(start));
        WriteLong(writer, start.Term);
        WriteLong(writer, start.Index);
    }

    static GrainPosition ReadStartPosition(ref ReadOnlySpan<byte> source)
    {
        long term = ReadLong(ref source), index = ReadLong(ref source);
        if (term == 0 || index == 0) throw new InvalidDataException("Invalid subscription frontier.");
        return new GrainPosition(term, index, int.MaxValue);
    }

    public static void WriteStreamItem(IBufferWriter<byte> writer, in StreamItem item)
    {
        if ((byte)item.Kind > (byte)StreamItemKind.Overflow) throw new ArgumentOutOfRangeException(nameof(item));
        if (item.Kind != StreamItemKind.Event && !item.Data.IsEmpty) throw new ArgumentException("Only events carry a payload.", nameof(item));
        if (item.Kind != StreamItemKind.NotLeader && item.LeaderHint != 0) throw new ArgumentException("Only NotLeader carries a hint.", nameof(item));
        if (item.Kind == StreamItemKind.NotLeader && item.Position != default) throw new ArgumentException("NotLeader has no position.", nameof(item));
        if (item.Kind == StreamItemKind.Event && item.Position == default) throw new ArgumentException("An event needs a position.", nameof(item));
        Varint.WriteByte(writer, (byte)item.Kind);
        if (item.Kind == StreamItemKind.NotLeader)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(item.LeaderHint);
            WriteLong(writer, 0);
            WriteLong(writer, item.LeaderHint);
            WriteLong(writer, 0);
            WriteLong(writer, item.Committed);
        }
        else
        {
            WritePosition(writer, item.Position);
            WriteLong(writer, item.Committed);
            if (item.Kind == StreamItemKind.Event && !item.Data.IsEmpty)
            {
                item.Data.Span.CopyTo(writer.GetSpan(item.Data.Length));
                writer.Advance(item.Data.Length);
            }
        }
    }

    public static StreamItem ReadStreamItem(ReadOnlyMemory<byte> body)
    {
        ReadOnlySpan<byte> source = body.Span;
        byte kind = Varint.ReadByte(ref source);
        if (kind > (byte)StreamItemKind.Overflow) throw new InvalidDataException("Unknown stream item.");
        GrainPosition position;
        int hint = 0;
        if (kind == (byte)StreamItemKind.NotLeader)
        {
            long term = ReadLong(ref source);
            hint = ReadInt(ref source);
            int ordinal = ReadInt(ref source);
            if (term != 0 || ordinal != 0) throw new InvalidDataException("Invalid leader hint.");
            position = default;
        }
        else position = ReadPosition(ref source);
        long committed = ReadLong(ref source);
        if (kind != (byte)StreamItemKind.Event && !source.IsEmpty) throw new InvalidDataException("Unexpected stream item payload.");
        if (kind == (byte)StreamItemKind.Event && position == default) throw new InvalidDataException("An event needs a position.");
        return new StreamItem((StreamItemKind)kind, position, committed,
            kind == (byte)StreamItemKind.Event ? body.Slice(body.Length - source.Length) : default, hint);
    }

    static void WritePosition(IBufferWriter<byte> writer, GrainPosition position)
    {
        if (position.Term < 0 || position.Index < 0 || position.Ordinal < 0
            || (position.Term == 0) != (position.Index == 0) || (position.Index == 0 && position.Ordinal != 0))
            throw new ArgumentOutOfRangeException(nameof(position));
        WriteLong(writer, position.Term);
        WriteLong(writer, position.Index);
        WriteLong(writer, position.Ordinal);
    }

    static GrainPosition ReadPosition(ref ReadOnlySpan<byte> source)
    {
        long term = ReadLong(ref source);
        long index = ReadLong(ref source);
        int ordinal = ReadInt(ref source);
        if ((term == 0) != (index == 0) || (index == 0 && ordinal != 0)) throw new InvalidDataException("Invalid stream position.");
        return new GrainPosition(term, index, ordinal);
    }

    // Enteros de la capa de transporte: no negativos, con rango comprobado al leer para no truncar en silencio.
    internal static void WriteLong(IBufferWriter<byte> writer, long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Varint.Write(writer, (ulong)value);
    }

    internal static long ReadLong(ref ReadOnlySpan<byte> source)
    {
        ulong value = Varint.Read(ref source);
        if (value > long.MaxValue) throw new InvalidDataException("Entero fuera de rango.");
        return (long)value;
    }

    internal static int ReadInt(ref ReadOnlySpan<byte> source)
    {
        ulong value = Varint.Read(ref source);
        if (value > int.MaxValue) throw new InvalidDataException("Entero fuera de rango.");
        return (int)value;
    }
}
