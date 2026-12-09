using System.Buffers;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Cuerpo de una trama a medias: reserva lo recibido, no lo anunciado. Hasta 64 KB se alquila de una vez con su tamano; por encima crece
/// por octavas (8 veces lo recibido) segun llega, con tope en el anunciado.
/// </summary>
internal sealed class BodyFill
{
    private const int Initial = 64 * 1024;

    /// <summary>Longitud del cuerpo anunciada en la cabecera.</summary>
    public int Length { get; private set; }

    /// <summary>Bytes del cuerpo recibidos hasta ahora (los primeros de <see cref="Buffer"/>).</summary>
    public int Filled { get; private set; }

    /// <summary>Buffer alquilado; al completarse pasa al llamador, que lo devuelve al pool.</summary>
    public byte[] Buffer { get; private set; } = [];

    /// <summary><paramref name="available"/> son los bytes del cuerpo ya presentes en el pipe.</summary>
    public void Start(int announced, ReadOnlySequence<byte> available)
    {
        Length = announced;
        Filled = 0;
        Buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(announced, Math.Max(Initial, available.Length)));
        Append(ref available);
    }

    /// <summary>Copia lo que quepa de <paramref name="buffer"/> y lo consume; true cuando el cuerpo esta completo.</summary>
    public bool Append(ref ReadOnlySequence<byte> buffer)
    {
        int take = (int)Math.Min(buffer.Length, Length - Filled);
        if (Filled + take > Buffer.Length) Grow(Filled + take);
        buffer.Slice(0, take).CopyTo(Buffer.AsSpan(Filled));
        Filled += take;
        buffer = buffer.Slice(take);
        return Filled == Length;
    }

    /// <summary>Devuelve el buffer al pool: la trama se abandona antes de llegar a un handler.</summary>
    public void Return()
    {
        ArrayPool<byte>.Shared.Return(Buffer);
        Buffer = [];
    }

    // ponytail: crecer x8 deja hasta 8 veces lo recibido en memoria (+64 KB) a cambio de copias de ~1/7 del cuerpo; una lista de segmentos evitaria la copia. El techo de memoria sigue siendo el anunciado que reserva ByteBudget.
    private void Grow(int needed)
    {
        var grown = ArrayPool<byte>.Shared.Rent((int)Math.Min(Length, Math.Max(8L * Filled, needed)));
        Buffer.AsSpan(0, Filled).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(Buffer);
        Buffer = grown;
    }
}
