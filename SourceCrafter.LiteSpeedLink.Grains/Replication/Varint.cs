using System.Buffers;
using System.Buffers.Binary;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Formato de entradas y snapshots: varint LEB128 sin signo para longitudes, secuencias y tiempos; enteros de longitud fija little-endian.
public static class Varint
{
    const int MaxVarintBytes = 10;

    public static void Write(IBufferWriter<byte> writer, ulong value) => writer.Advance(Write(writer.GetSpan(MaxVarintBytes), value));

    // Escribe en destination (hasta 10 bytes) y devuelve los bytes usados.
    public static int Write(Span<byte> destination, ulong value)
    {
        int n = 0;
        while (value >= 0x80)
        {
            destination[n++] = (byte)(value | 0x80);
            value >>= 7;
        }
        destination[n++] = (byte)value;
        return n;
    }

    public static ulong Read(ref ReadOnlySpan<byte> source)
    {
        ulong value = 0;
        for (int i = 0; i < source.Length; i++)
        {
            byte b = source[i];
            // El decimo byte solo puede aportar el bit 63; cualquier otro bit desbordaria ulong.
            if (i == MaxVarintBytes - 1 && b > 1) break;
            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                source = source[(i + 1)..];
                return value;
            }
        }
        throw new InvalidDataException("Varint truncado o desbordado.");
    }

    // Longitud de un bloque de bytes seguido de su contenido.
    public static void WriteBytes(IBufferWriter<byte> writer, ReadOnlySpan<byte> bytes)
    {
        Write(writer, (ulong)bytes.Length);
        if (bytes.IsEmpty) return;
        bytes.CopyTo(writer.GetSpan(bytes.Length));
        writer.Advance(bytes.Length);
    }

    public static ReadOnlySpan<byte> ReadBytes(ref ReadOnlySpan<byte> source)
    {
        int length = ReadCount(ref source);
        ReadOnlySpan<byte> bytes = source[..length];
        source = source[length..];
        return bytes;
    }

    // Cuenta o longitud; cada elemento ocupa al menos un byte, asi que no puede superar lo que queda por leer.
    public static int ReadCount(ref ReadOnlySpan<byte> source)
    {
        ulong count = Read(ref source);
        if (count > (ulong)source.Length) throw new InvalidDataException("Longitud fuera de rango.");
        return (int)count;
    }

    public static void WriteByte(IBufferWriter<byte> writer, byte value)
    {
        writer.GetSpan(1)[0] = value;
        writer.Advance(1);
    }

    public static byte ReadByte(ref ReadOnlySpan<byte> source)
    {
        if (source.IsEmpty) throw new InvalidDataException("Entrada truncada.");
        byte value = source[0];
        source = source[1..];
        return value;
    }

    public static void WriteFixed64(IBufferWriter<byte> writer, ulong value)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(writer.GetSpan(8), value);
        writer.Advance(8);
    }

    public static ulong ReadFixed64(ref ReadOnlySpan<byte> source)
    {
        if (source.Length < 8) throw new InvalidDataException("Entrada truncada.");
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(source);
        source = source[8..];
        return value;
    }
}
