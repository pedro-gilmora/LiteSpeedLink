using System.Buffers;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>Reutilizar un <see cref="ArrayBufferWriter{T}"/> sin quedarse con su pico.</summary>
internal static class BufferWriters
{
    private const int KeepUpTo = 64 * 1024;

    /// <summary>
    /// Si <paramref name="writer"/> pasa de 64 KB y <paramref name="peak"/> (el mayor uso desde la comprobacion anterior) no llega a su cuarta
    /// parte, lo cambia por uno de ese tamano: un pico puntual se suelta y un uso grande conserva su buffer aunque alterne con otros pequenos.
    /// Se comprueba una vez por ronda (un Flush, un lote de la replica), no por uso: por uso, cada uso pequeno tras uno grande lo soltaria y el
    /// siguiente grande lo volveria a asignar. No vacia el writer: si no lo cambia, lo ya devuelto sigue igual.
    /// </summary>
    public static void Shrink(ref ArrayBufferWriter<byte> writer, int peak)
    {
        if (writer.Capacity > KeepUpTo && peak < writer.Capacity / 4)
            writer = new ArrayBufferWriter<byte>(Math.Max(peak, 1));
    }
}
