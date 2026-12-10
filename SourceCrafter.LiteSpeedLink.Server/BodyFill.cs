using System.Buffers;

namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Cuerpo de una trama a medias que se copia a su buffer final segun llega (el transporte no retiene el mensaje). Se alquila de una vez con
/// el tamano anunciado: crecer segun llega (x8) costaba +20 % en un cuerpo de 1 MB por las copias, y el plazo ya cuenta solo lo recibido
/// (un emisor lento se corta tras la gracia) y ByteBudget acota lo reservado por conexion.
/// </summary>
internal struct BodyFill
{
    /// <summary>Longitud del cuerpo anunciada en la cabecera.</summary>
    public int Length { get; private set; }

    /// <summary>Bytes del cuerpo recibidos hasta ahora (los primeros de <see cref="Buffer"/>).</summary>
    public int Filled { get; private set; }

    /// <summary>Buffer alquilado (tras <see cref="Start"/>); al completarse pasa al llamador, que lo devuelve al pool.</summary>
    public byte[] Buffer { get; private set; }

    /// <summary><paramref name="available"/> son los bytes del cuerpo ya presentes en el pipe.</summary>
    public void Start(int announced, ReadOnlySequence<byte> available)
    {
        Length = announced;
        Filled = 0;
        Buffer = ArrayPool<byte>.Shared.Rent(announced);
        Append(ref available);
    }

    /// <summary>Copia lo que quepa de <paramref name="buffer"/> y lo consume; true cuando el cuerpo esta completo.</summary>
    public bool Append(ref ReadOnlySequence<byte> buffer)
    {
        int take = (int)Math.Min(buffer.Length, Length - Filled);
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
}
