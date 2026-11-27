namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Una ejecucion de handler sobre la activacion viva de la clave. <see cref="State"/> es esa activacion: las mutaciones quedan
/// (tambien si el handler lanza); asignarla la sustituye. <see cref="Clock"/> es el sello de admision (tiempo del log).
/// </summary>
public sealed class GrainCall<TKey, TState>(TKey key, TState state, long clock, ulong clientId, long seq)
{
    public TKey Key { get; } = key;

    public TState State { get; set; } = state;

    public long Clock { get; } = clock;

    public ulong ClientId { get; } = clientId;

    public long Seq { get; } = seq;
}

// Lo devuelto por una llamada sin [Durable] se ignora; si lanza, se graba Failed con el mensaje en UTF-8.
public delegate ValueTask<ReadOnlyMemory<byte>> GrainHandler<TKey, TState>(GrainCall<TKey, TState> call, ReadOnlyMemory<byte> args, CancellationToken token);
