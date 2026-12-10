using System.Buffers;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>Reutilizar un <see cref="ArrayBufferWriter{T}"/> sin quedarse con su pico.</summary>
internal static class BufferWriters
{
    private const int KeepUpTo = 64 * 1024;

    /// <summary>
    /// Vacia <paramref name="writer"/> para reutilizarlo. Si pasa de 64 KB y su ultimo uso no llego a la cuarta parte, se cambia por uno del
    /// tamano de ese uso: un pico puntual se suelta tras el siguiente uso pequeno y un uso grande y estable conserva su buffer.
    /// </summary>
    public static void ResetOrShrink(ref ArrayBufferWriter<byte> writer)
    {
        if (writer.Capacity > KeepUpTo && writer.WrittenCount < writer.Capacity / 4)
            writer = new ArrayBufferWriter<byte>(Math.Max(writer.WrittenCount, 1));
        else
            writer.ResetWrittenCount();
    }
}
