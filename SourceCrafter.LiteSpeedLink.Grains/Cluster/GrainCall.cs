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
public class GrainCall<TKey, TState>(TKey key, TState state, long clock, ulong clientId, long seq)
{
    public TKey Key { get; } = key;

    public TState State { get; set; } = state;

    public long Clock { get; } = clock;

    public ulong ClientId { get; } = clientId;

    public long Seq { get; } = seq;

    /// <summary>
    /// Publica un evento ya serializado (spec 6.9): va en el entry de la llamada, con su estado, tambien si el handler lanza. Solo desde el
    /// handler de una unidad que publica (<see cref="GrainUnitOptions.PublishesEvents"/>); lo anadido tras completar su tarea no se graba.
    /// </summary>
    public virtual void AddEvent(ReadOnlyMemory<byte> data) => throw new InvalidOperationException("This grain unit publishes no events.");

    internal virtual ReadOnlySpan<ReadOnlyMemory<byte>> Events => default;
}

// Solo para unidades que publican: el resto no paga el campo de la lista en cada llamada.
sealed class EventGrainCall<TKey, TState>(TKey key, TState state, long clock, ulong clientId, long seq) : GrainCall<TKey, TState>(key, state, clock, clientId, seq)
{
    List<ReadOnlyMemory<byte>>? _events;

    public override void AddEvent(ReadOnlyMemory<byte> data) => (_events ??= new()).Add(data);

    internal override ReadOnlySpan<ReadOnlyMemory<byte>> Events => _events is null ? default : System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_events);
}

// Lo devuelto por una llamada sin [Durable] se ignora; si lanza, se graba Failed con el mensaje en UTF-8.
public delegate ValueTask<ReadOnlyMemory<byte>> GrainHandler<TKey, TState>(GrainCall<TKey, TState> call, ReadOnlyMemory<byte> args, CancellationToken token);
