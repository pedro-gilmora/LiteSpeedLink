namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Resultado de <see cref="PartitionReplica{TKey, TCodec, TState, TStateCodec}.ReadAsync"/>: con <c>Reply.Status</c> Ok, los bytes
/// comprometidos de la clave (<paramref name="Found"/> false: la clave no tiene estado) y el tiempo de log aplicado; si no, la negativa.
/// </summary>
public readonly record struct KeyRead(GrainReply Reply, ReadOnlyMemory<byte> State, bool Found, long Clock);

/// <summary>
/// Una ejecucion de handler sobre la activacion viva de la clave. <see cref="State"/> es esa activacion: las mutaciones quedan
/// (tambien si el handler lanza); asignarla la sustituye. <see cref="Clock"/> es el sello de admision (tiempo del log).
/// </summary>
public class GrainCall<TKey, TState>(TKey key, TState state, long clock, ulong clientId, long seq) : IGrainCallContext
{
    public TKey Key { get; } = key;

    public TState State { get; set; } = state;

    public long Clock { get; private set; } = clock;

    public ulong ClientId { get; private set; } = clientId;

    public long Seq { get; private set; } = seq;

    Random? _random;

    // La reaplicacion Log reusa una llamada por clave: los handlers Log son sincronos, nadie la retiene entre llamadas.
    internal void Rebind(TState state, long clock, ulong clientId, long seq)
    {
        State = state;
        Clock = clock;
        ClientId = clientId;
        Seq = seq;
        _random = null;
    }

    /// <summary>
    /// Azar determinista de esta llamada (semilla de su cliente y seq): la reaplicacion de una unidad Log ve la misma secuencia (spec 6.11).
    /// </summary>
    public Random Random => _random ??= new Random(unchecked((int)(ClientId ^ (ClientId >> 32)) * 31 + (int)(Seq ^ (Seq >> 32))));

    /// <summary>
    /// Publica un evento ya serializado (spec 6.9): va en el entry de la llamada, con su estado, tambien si el handler lanza. Solo desde el
    /// handler de una unidad que publica (<see cref="GrainUnitOptions.PublishesEvents"/>); lo anadido tras completar su tarea no se graba.
    /// </summary>
    public virtual void AddEvent(ReadOnlyMemory<byte> data) => throw new InvalidOperationException("This grain unit publishes no events.");

    /// <summary>Reaplicacion de una unidad Log: el resultado y los eventos ya estan en el entry; el codigo generado no los serializa.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public virtual bool Replaying => false;

    internal virtual ReadOnlySpan<ReadOnlyMemory<byte>> Events => default;
}

// Solo para unidades que publican: el resto no paga el campo de la lista en cada llamada.
sealed class EventGrainCall<TKey, TState>(TKey key, TState state, long clock, ulong clientId, long seq) : GrainCall<TKey, TState>(key, state, clock, clientId, seq)
{
    List<ReadOnlyMemory<byte>>? _events;

    public override void AddEvent(ReadOnlyMemory<byte> data) => (_events ??= new()).Add(data);

    internal override ReadOnlySpan<ReadOnlyMemory<byte>> Events => _events is null ? default : System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_events);
}

/// <summary>
/// Escritor por hilo del codigo generado para el resultado y los eventos de un handler: <see cref="Rent"/>, escribir y <see cref="Take"/>
/// (la copia exacta que se guarda) sin await entre medias, asi que el buffer no se asigna por llamada. Uno grande no queda en el hilo.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public static class GrainBuffer
{
    [ThreadStatic] static System.Buffers.ArrayBufferWriter<byte>? t_buffer;

    public static System.Buffers.ArrayBufferWriter<byte> Rent()
    {
        System.Buffers.ArrayBufferWriter<byte> buffer = t_buffer ??= new System.Buffers.ArrayBufferWriter<byte>(256);
        buffer.ResetWrittenCount();
        return buffer;
    }

    public static byte[] Take(System.Buffers.ArrayBufferWriter<byte> buffer)
    {
        byte[] bytes = buffer.WrittenSpan.ToArray();
        if (buffer.Capacity > 64 * 1024) t_buffer = null;
        return bytes;
    }
}

// Lo devuelto por una llamada sin [Durable] se ignora; si lanza, se graba Failed con el mensaje en UTF-8.
public delegate ValueTask<ReadOnlyMemory<byte>> GrainHandler<TKey, TState>(GrainCall<TKey, TState> call, ReadOnlyMemory<byte> args, CancellationToken token);
