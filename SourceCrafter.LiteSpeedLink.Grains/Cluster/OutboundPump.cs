using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Salida Raft de un host. Las replicas hacen <see cref="Stage"/> y luego <see cref="Send"/> desde sus executors; un solo ciclo
/// a la vez (CAS 0 -> 1, como <see cref="SerialExecutor"/>):
/// <list type="number">
/// <item>toma lo encolado (hasta <see cref="MaxMessagesPerCycle"/>);</item>
/// <item>si el almacen tiene algo staged, un <see cref="IRaftStateStore.CommitAsync"/>: como cada replica hace Stage antes de
/// encolar, todo estado duro de los mensajes tomados queda durable antes de que salga ninguno (lo encolado despues espera a un
/// commit posterior);</item>
/// <item>agrupa por par y envia una trama por par; un envio fallido se descarta (Raft reintenta).</item>
/// </list>
/// Si el commit falla el almacen queda inutil (fail-stop): el pump se cierra sin reintentar y avisa al host.
/// </summary>
public sealed class OutboundPump : IReplicaOutbox, IThreadPoolWorkItem
{
    public const int MaxMessagesPerCycle = 4096;

    // Una trama enorme (snapshot) no deja el buffer retenido para siempre.
    const int MaxRetainedFrameBytes = 4 * 1024 * 1024;

    readonly IRaftStateStore _store;
    readonly IRaftTransport _transport;
    readonly int _self;
    readonly Action<Exception> _onFault;
    readonly ConcurrentQueue<Outgoing> _queue = new();

    // Solo desde el ciclo en curso.
    readonly List<RaftEnvelope>[] _byPeer;
    readonly List<int> _peers = new();
    ArrayBufferWriter<byte> _writer = new();

    readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 1 mientras hay un ciclo programado o en curso; tras cerrar queda en 1 para siempre.
    int _scheduled;
    int _closed;
    long _framesSent;
    long _messagesSent;
    long _sendFailures;

    public OutboundPump(IRaftStateStore store, IRaftTransport transport, int selfIndex, int hostCount, Action<Exception> onFault)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(onFault);
        ArgumentOutOfRangeException.ThrowIfNegative(selfIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(selfIndex, hostCount);
        _store = store;
        _transport = transport;
        _self = selfIndex;
        _onFault = onFault;
        _byPeer = new List<RaftEnvelope>[hostCount];
        for (int i = 0; i < hostCount; i++)
        {
            _byPeer[i] = new List<RaftEnvelope>();
        }
    }

    public long FramesSent => Interlocked.Read(ref _framesSent);

    public long MessagesSent => Interlocked.Read(ref _messagesSent);

    public long SendFailures => Interlocked.Read(ref _sendFailures);

    public void Stage(int unit, int partition, HardState state) => _store.Stage(unit, partition, state);

    public void Send(int toNodeId, int unit, int partition, RaftMessage message)
    {
        int peer = toNodeId - 1;
        if (Volatile.Read(ref _closed) != 0 || (uint)peer >= (uint)_byPeer.Length || peer == _self)
        {
            return;
        }

        _queue.Enqueue(new Outgoing(peer, new RaftEnvelope(unit, partition, message)));
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    /// <summary>Deja de aceptar mensajes; completa cuando no queda ciclo en curso (ya no tocara el almacen ni el transporte).</summary>
    public Task CloseAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            _idle.TrySetResult();
        }

        return _idle.Task;
    }

    void IThreadPoolWorkItem.Execute() => _ = RunAsync();

    async Task RunAsync()
    {
        if (Volatile.Read(ref _closed) == 0)
        {
            try
            {
                await CycleAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Commit fallido (o fallo interno): fail-stop, nunca un reintento en bucle.
                Interlocked.Exchange(ref _closed, 1);
                _queue.Clear();
                _onFault(ex);
            }
        }

        // Exchange es barrera completa: un Send que encolo tras el ultimo TryDequeue o ve 0 y programa, o su mensaje se ve aqui.
        Interlocked.Exchange(ref _scheduled, 0);
        if (Volatile.Read(ref _closed) != 0)
        {
            // Quien gana el flag tras el cierre lo retiene para siempre y libera a CloseAsync.
            if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
            {
                _idle.TrySetResult();
            }

            return;
        }

        // Lo llegado durante el ciclo va en otro work item, detras de los executors ya encolados: mas mensajes por trama.
        if (!_queue.IsEmpty && Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    async Task CycleAsync()
    {
        try
        {
            int taken = 0;
            while (taken < MaxMessagesPerCycle && _queue.TryDequeue(out Outgoing outgoing))
            {
                List<RaftEnvelope> bucket = _byPeer[outgoing.Peer];
                if (bucket.Count == 0)
                {
                    _peers.Add(outgoing.Peer);
                }

                bucket.Add(outgoing.Envelope);
                taken++;
            }

            if (taken == 0)
            {
                return;
            }

            if (_store.HasStaged)
            {
                await _store.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            foreach (int peer in _peers)
            {
                List<RaftEnvelope> bucket = _byPeer[peer];
                _writer.ResetWrittenCount();
                RaftWire.WriteBatch(_writer, CollectionsMarshal.AsSpan(bucket));
                try
                {
                    await _transport.SendAsync(peer, _writer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
                    Interlocked.Increment(ref _framesSent);
                    Interlocked.Add(ref _messagesSent, bucket.Count);
                }
                catch
                {
                    // Par caido o red rota: la trama se pierde y Raft reintenta en el siguiente latido.
                    Interlocked.Increment(ref _sendFailures);
                }

                if (_writer.Capacity > MaxRetainedFrameBytes)
                {
                    _writer = new ArrayBufferWriter<byte>();
                }
            }
        }
        finally
        {
            foreach (int peer in _peers)
            {
                _byPeer[peer].Clear();
            }

            _peers.Clear();
        }
    }

    readonly record struct Outgoing(int Peer, RaftEnvelope Envelope);
}
