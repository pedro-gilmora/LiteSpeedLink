using System.Threading.Channels;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public enum StreamItemKind : byte
{
    /// <summary>Un evento en <see cref="StreamItem.Position"/>.</summary>
    Event,

    /// <summary>Descartar lo recibido despues de <see cref="StreamItem.Position"/>: eventos de entries que este lider no tiene.</summary>
    Rewind,

    /// <summary>Fin: esta replica dejo de liderar (o nunca lo hizo); <see cref="StreamItem.LeaderHint"/> es el lider conocido (0 = ninguno).</summary>
    NotLeader,

    /// <summary>Fin: la ventana de eventos ya no cubre la reanudacion; leer el estado y suscribirse de nuevo desde ahora.</summary>
    Lost,

    /// <summary>Fin: el suscriptor no leyo a tiempo; reanudar desde la ultima posicion recibida.</summary>
    Overflow,
}

/// <summary>
/// Elemento de una suscripcion (spec 6.9). <see cref="Committed"/>: indice comprometido del lider al enviarlo; todo evento con indice
/// &lt;= el mayor recibido es definitivo, y al reanudar acota el Rewind.
/// </summary>
public readonly record struct StreamItem(StreamItemKind Kind, GrainPosition Position, long Committed, ReadOnlyMemory<byte> Data, int LeaderHint = 0);

/// <summary>
/// Suscripcion a los eventos de una clave en su lider. Con <see cref="Refusal"/> distinto de Ok no hay elementos (NotLeader/Electing como
/// una llamada). Si no, <see cref="Items"/> entrega hasta un elemento de fin (NotLeader, Lost u Overflow) y se completa. Dispose la da de baja.
/// </summary>
public sealed class GrainSubscription : IDisposable
{
    readonly Channel<StreamItem>? _channel;
    Action<GrainSubscription>? _remove;

    internal GrainSubscription(GrainReply refusal) => Refusal = refusal;

    internal GrainSubscription(Channel<StreamItem> channel, int capacity, bool committedOnly, GrainPosition? start, long startCommitted, Action<GrainSubscription> remove)
        => (_channel, Capacity, CommittedOnly, Start, StartCommitted, _remove, Refusal) =
            (channel, capacity, committedOnly, start, startCommitted, remove, new GrainReply(CallStatus.Ok, 0, 0, 0, default));

    public GrainReply Refusal { get; }

    /// <summary>Frontera inicial para reanudar sin repetir eventos anteriores a la suscripcion.</summary>
    public GrainPosition? Start { get; }

    /// <summary>Indice comprometido al crear la frontera inicial.</summary>
    public long StartCommitted { get; }

    public ChannelReader<StreamItem> Items => _channel?.Reader ?? throw new InvalidOperationException("The subscription was refused.");

    internal int Capacity { get; }

    internal bool CommittedOnly { get; }

    // Solo desde el executor de la replica. False: ya estaba terminada o desbordo (y se termino aqui con Overflow).
    internal bool Push(in StreamItem item)
    {
        if (_channel is null) return false;
        if (_channel.Reader.Count >= Capacity)
        {
            End(new StreamItem(StreamItemKind.Overflow, item.Position, item.Committed, default));
            return false;
        }

        return _channel.Writer.TryWrite(item);
    }

    // El hueco de mas del canal (capacidad + 1) es para este elemento de fin.
    internal void End(in StreamItem item)
    {
        if (_channel is null) return;
        _channel.Writer.TryWrite(item);
        _channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        _channel?.Writer.TryComplete();
        Interlocked.Exchange(ref _remove, null)?.Invoke(this);
    }
}
