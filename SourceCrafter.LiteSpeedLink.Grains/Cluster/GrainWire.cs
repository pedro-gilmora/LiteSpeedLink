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
