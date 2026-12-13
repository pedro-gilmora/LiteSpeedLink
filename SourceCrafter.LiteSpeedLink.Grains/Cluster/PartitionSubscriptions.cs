using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Suscripciones a eventos de una particion (spec 6.9), solo en el lider y del termino en que se admitieron. Sin hilos propios: el llamador
/// las toca desde un solo hilo (el executor de <see cref="PartitionReplica{TKey, TCodec, TState, TStateCodec}"/>, o la simulacion).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PartitionSubscriptions<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    readonly RaftNode _node;
    readonly PartitionMachine<TKey, TCodec> _machine;
    readonly int _buffer;
    readonly Action<TKey, GrainSubscription> _remove;
    readonly Dictionary<TKey, List<GrainSubscription>> _subscribers = new();
    readonly List<StreamEvent> _backlog = new();
    readonly List<RaftEntry> _uncommitted = new();
    long _term;

    /// <param name="remove">Baja pedida por <see cref="GrainSubscription.Dispose"/> (cualquier hilo); debe llegar a <see cref="Remove"/>.</param>
    public PartitionSubscriptions(RaftNode node, PartitionMachine<TKey, TCodec> machine, int buffer, Action<TKey, GrainSubscription> remove)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(buffer, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(buffer, int.MaxValue - 1);
        (_node, _machine, _buffer, _remove) = (node, machine, buffer, remove);
    }

    public int Count => _subscribers.Count;

    /// <summary>
    /// Suscripcion a los eventos de <paramref name="key"/>, solo en el lider listo (la misma comprobacion que una lectura linealizable). Sin
    /// <paramref name="after"/>, desde ahora. Con el, reanuda tras esa posicion si este log la contiene (por Log Matching el historial del
    /// suscriptor es un prefijo de este); si no, Rewind al ultimo evento comprometido con indice &lt;= <paramref name="committedSeen"/> (todo lo
    /// comprometido esta igual en este log) y repite desde ahi; y Lost si la ventana ya no cubre ese punto.
    /// <paramref name="committedOnly"/>: solo eventos aplicados (un commit de retraso, nunca un Rewind).
    /// </summary>
    public GrainSubscription Subscribe(TKey key, GrainPosition? after, long committedSeen, bool committedOnly, GrainPosition? startFrontier, long now)
    {
        Admission refusal = _machine.Read(key, 0, now, out _, out _, out _);
        if (refusal.Status != CallStatus.Ok)
        {
            return new GrainSubscription(new GrainReply(refusal.Status, 0, refusal.LeaderHint, refusal.RetryAfterMs, default));
        }

        var channel = Channel.CreateBounded<StreamItem>(new BoundedChannelOptions(_buffer + 1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        long commit = _node.CommitIndex;
        GrainPosition? start = startFrontier ?? (after is null
            ? new GrainPosition(_node.Term, committedOnly ? commit : _node.Log.LastIndex, int.MaxValue)
            : null);
        var subscription = new GrainSubscription(channel, _buffer, committedOnly, start,
            startFrontier.HasValue ? committedSeen : commit, s => _remove(key, s));

        PartitionState<TKey, TCodec> state = _machine.State;
        _backlog.Clear();
        if ((after ?? startFrontier) is { } resume)
        {
            GrainPosition from = resume;
            bool consistent = resume.Index == 0
                || (_node.Log.TryTerm(resume.Index, out long logTerm) ? logTerm == resume.Term
                    : state.TryGetEventTerm(key, resume.Index, out long windowTerm) && windowTerm == resume.Term);
            if (!consistent)
            {
                long maxIndex = Math.Min(committedSeen, resume.Index);
                int maxOrdinal = maxIndex == resume.Index ? resume.Ordinal : int.MaxValue;
                if (!state.TryRewindPoint(key, maxIndex, out from, start, maxOrdinal))
                {
                    subscription.End(new StreamItem(StreamItemKind.Lost, resume, commit, default));
                    return subscription;
                }

                if (after is not null) subscription.Push(new StreamItem(StreamItemKind.Rewind, from, commit, default));
            }

            if (!state.EventsAfter(key, from.Index, from.Ordinal, _backlog, _buffer + 1, start))
            {
                subscription.End(new StreamItem(StreamItemKind.Lost, resume, commit, default));
                return subscription;
            }

            if (!committedOnly && _backlog.Count <= _buffer) CollectUncommitted(key, from, start);
            foreach (StreamEvent e in _backlog)
            {
                if (!subscription.Push(new StreamItem(StreamItemKind.Event, e.Position, commit, e.Data)))
                {
                    _backlog.Clear();
                    return subscription;
                }
            }

            _backlog.Clear();
        }

        if (_subscribers.Count == 0) _term = _node.Term;
        ref List<GrainSubscription>? list = ref CollectionsMarshal.GetValueRefOrAddDefault(_subscribers, key, out _);
        (list ??= new()).Add(subscription);
        return subscription;
    }

    // Eventos de la clave en los entries aun sin comprometer de este lider, tras from (tentativos: al reanudar los ve igual que en vivo).
    void CollectUncommitted(TKey key, GrainPosition from, GrainPosition? start)
    {
        // ponytail: scanning is linear in uncommitted entries; index events by key if long isolated logs make replay stall the executor.
        long next = Math.Max(_node.CommitIndex + 1, from.Index);
        while (next <= _node.Log.LastIndex && _backlog.Count <= _buffer)
        {
            _uncommitted.Clear();
            _node.Log.Slice(next, 64, _uncommitted);
            if (_uncommitted.Count == 0) break;
            foreach (RaftEntry entry in _uncommitted)
            {
                if (entry.Kind != RaftEntryKind.Normal) continue;
                KeyEntry<TKey> keyEntry = KeyEntryCodec<TKey, TCodec>.Read(entry.Data);
                if (!keyEntry.Key.Equals(key)) continue;
                ReadOnlySpan<ReadOnlyMemory<byte>> events = keyEntry.Events.Span;
                for (int i = 0; i < events.Length && _backlog.Count <= _buffer; i++)
                {
                    var position = new GrainPosition(entry.Term, entry.Index, i);
                    if ((entry.Index > from.Index || (entry.Index == from.Index && i > from.Ordinal))
                        && PartitionState<TKey, TCodec>.IsAfterStart(position, start)) _backlog.Add(new StreamEvent(position, events[i]));
                }
                if (_backlog.Count > _buffer) break;
            }
            if (_uncommitted[^1].Index == _node.Log.LastIndex) break;
            next = _uncommitted[^1].Index + 1;
        }

        _uncommitted.Clear();
    }

    /// <summary>Eventos de un entry propuesto (<paramref name="committed"/> false) o aplicado: a los suscriptores de la clave de ese tipo.</summary>
    public void Push(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events, bool committed)
    {
        if (_subscribers.Count == 0 || !_subscribers.TryGetValue(key, out List<GrainSubscription>? list)) return;
        long commit = _node.CommitIndex;
        for (int s = list.Count - 1; s >= 0; s--)
        {
            GrainSubscription subscription = list[s];
            if (subscription.CommittedOnly != committed) continue;
            for (int i = 0; i < events.Length; i++)
            {
                if (!subscription.Push(new StreamItem(StreamItemKind.Event, new GrainPosition(term, index, i), commit, events[i])))
                {
                    list.RemoveAt(s);
                    break;
                }
            }
        }

        if (list.Count == 0) _subscribers.Remove(key);
    }

    public void Remove(TKey key, GrainSubscription subscription)
    {
        if (_subscribers.TryGetValue(key, out List<GrainSubscription>? list) && list.Remove(subscription) && list.Count == 0) _subscribers.Remove(key);
    }

    /// <summary>Tras cada paso del nodo: si dejo de liderar o cambio de termino, termina todas con NotLeader(lider conocido).</summary>
    public void CheckLeadership()
    {
        if (_subscribers.Count > 0 && (_node.Role != RaftRole.Leader || _node.Term != _term)) EndAll(_node.Leader);
    }

    // Fin de todas las suscripciones (perdida del liderazgo o del termino, caida, cierre): el cliente reanuda en el lider indicado.
    public void EndAll(int leaderHint)
    {
        if (_subscribers.Count == 0) return;
        foreach (List<GrainSubscription> list in _subscribers.Values)
            foreach (GrainSubscription subscription in list)
                subscription.End(new StreamItem(StreamItemKind.NotLeader, default, _node.CommitIndex, default, leaderHint));
        _subscribers.Clear();
    }
}
