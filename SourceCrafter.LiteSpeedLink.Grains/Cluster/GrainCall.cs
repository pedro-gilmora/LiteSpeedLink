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
