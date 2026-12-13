using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Salida Raft de un host. Las replicas hacen <see cref="Stage"/> y luego <see cref="Send"/> desde sus executors; un solo ciclo
/// a la vez (CAS 0 -> 1, como <see cref="SerialExecutor"/>):
/// <list type="number">
/// <item>toma lo encolado (hasta <see cref="MaxMessagesPerCycle"/>);</item>
/// <item>si el almacen tiene algo staged, un <see cref="IRaftStateStore.CommitAsync"/>: como cada replica hace Stage antes de
/// encolar, todo estado duro de los mensajes tomados queda durable antes de que salga ninguno (lo encolado despues espera a un
/// commit posterior);</item>
/// <item>agrupa por par y envia el lote de cada par en orden, partido en tramas de hasta ~<see cref="MaxFrameBytes"/> (un sobre
/// mayor va solo en su trama); un envio fallido se descarta (Raft reintenta).</item>
/// </list>
/// Si el commit falla el almacen queda inutil (fail-stop): el pump se cierra sin reintentar y avisa al host.
/// </summary>
public sealed class OutboundPump : IReplicaOutbox, IThreadPoolWorkItem
{
    public const int MaxMessagesPerCycle = 4096;

    // Presupuesto de bytes de una trama: el transporte de red tiene un tope por mensaje (16 MB en LSL) y un lote de muchas particiones
    // (cada Append hasta RaftOptions.MaxAppendBytes) lo pasaria entero.
    public const int MaxFrameBytes = 4 * 1024 * 1024;

    // Una trama enorme (snapshot) no deja los buffers retenidos para siempre.
    const int MaxRetainedFrameBytes = 2 * MaxFrameBytes;

    readonly IRaftStateStore _store;
    readonly IRaftTransport _transport;
    readonly int _self;
    readonly Action<Exception> _onFault;
    // Los mensajes enviados vuelven aqui al acabar su ciclo (ya serializados); null = se sueltan.
    readonly RaftMessagePool? _messages;
    readonly ConcurrentQueue<Outgoing> _queue = new();

    // Solo desde el ciclo en curso.
    readonly List<RaftEnvelope>[] _byPeer;
    readonly List<int> _peers = new();
    // Trama del par en curso: hueco del contador y sobres.
    ArrayBufferWriter<byte> _items = new();

    readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 1 mientras hay un ciclo programado o en curso; tras cerrar queda en 1 para siempre.
    int _scheduled;
    int _closed;
    long _framesSent;
    long _messagesSent;
    long _sendFailures;

    // P4c: aviso de cada trama enviada a un par (el host sabe a quien no ha escrito y le hace ping).
    public Action<int>? Sent { get; init; }

    public OutboundPump(IRaftStateStore store, IRaftTransport transport, int selfIndex, int hostCount, Action<Exception> onFault, RaftMessagePool? messages = null)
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
        _messages = messages;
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

            // El estado duro y el log se escriben antes de cualquier envio. Si el log pide fsync (LocalLogSync), los Append/Snapshot de lider
            // salen ya y el fsync corre a la vez que el de los seguidores (Raft 10.2.1): el lider solo se cuenta para la mayoria con lo que
            // el almacen le confirma durable (RaftNode.LogDurable). Respuestas, votos y el resto esperan al fsync.
            bool syncPending = _store.HasStaged && await _store.WriteAsync(CancellationToken.None).ConfigureAwait(false);
            if (!syncPending)
            {
                await SendAsync(Phase.All).ConfigureAwait(false);
            }
            else
            {
                await SendAsync(Phase.Early).ConfigureAwait(false);
                await _store.SyncLogAsync(CancellationToken.None).ConfigureAwait(false);
                await SendAsync(Phase.Late).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (int peer in _peers)
            {
                List<RaftEnvelope> bucket = _byPeer[peer];
                if (_messages is not null)
                {
                    foreach (RaftEnvelope envelope in bucket)
                    {
                        _messages.Return(envelope.Message);
                    }
                }

                bucket.Clear();
            }

            _peers.Clear();
        }
    }

    enum Phase : byte { All, Early, Late }

    // Lo que no afirma nada de la durabilidad del log propio: el contenido de un Append o Snapshot de lider es su log, y su commit ya
    // cuenta al lider solo hasta lo durable.
    static bool IsEarly(RaftMessage message) => message.Type is RaftMessageType.Append or RaftMessageType.Snapshot;

    async ValueTask SendAsync(Phase phase)
    {
        foreach (int peer in _peers)
        {
            List<RaftEnvelope> bucket = _byPeer[peer];
            StartFrame();
            int count = 0;
            for (int i = 0; i < bucket.Count; i++)
            {
                if (phase != Phase.All && IsEarly(bucket[i].Message) != (phase == Phase.Early))
                {
                    continue;
                }

                int mark = _items.WrittenCount;
                RaftWire.WriteEnvelope(_items, bucket[i]);
                if (count > 0 && _items.WrittenCount - CountReserve > MaxFrameBytes)
                {
                    // Este sobre no cabe: sale la trama con los anteriores y el pasa al principio de la siguiente.
                    await SendFrameAsync(peer, count, mark).ConfigureAwait(false);
                    byte[] tail = _items.WrittenSpan[mark..].ToArray();
                    StartFrame();
                    _items.Write(tail);
                    count = 0;
                }

                count++;
            }

            if (count > 0)
            {
                await SendFrameAsync(peer, count, _items.WrittenCount).ConfigureAwait(false);
            }

            if (_items.Capacity > MaxRetainedFrameBytes) _items = new ArrayBufferWriter<byte>();
        }
    }

    // Hueco para el contador (varint de 32 bits, hasta 5 bytes) delante de los sobres: la trama sale de _items sin copiarla a otro buffer.
    const int CountReserve = 5;

    void StartFrame()
    {
        _items.ResetWrittenCount();
        _items.GetSpan(CountReserve);
        _items.Advance(CountReserve);
    }

    // Trama con los count primeros sobres de _items (hasta el byte length): el contador se escribe pegado a ellos, al final del hueco.
    async ValueTask SendFrameAsync(int peer, int count, int length)
    {
        Span<byte> prefix = stackalloc byte[CountReserve];
        int size = Varint.Write(prefix, (ulong)count);
        Memory<byte> written = MemoryMarshal.AsMemory(_items.WrittenMemory);
        prefix[..size].CopyTo(written.Span[(CountReserve - size)..]);
        ReadOnlyMemory<byte> frame = written[(CountReserve - size)..length];
        Sent?.Invoke(peer);
        try
        {
            await _transport.SendAsync(peer, frame, CancellationToken.None).ConfigureAwait(false);
            Interlocked.Increment(ref _framesSent);
            Interlocked.Add(ref _messagesSent, count);
        }
        catch
        {
            // Par caido o red rota: la trama se pierde y Raft reintenta en el siguiente latido.
            Interlocked.Increment(ref _sendFailures);
        }
    }

    readonly record struct Outgoing(int Peer, RaftEnvelope Envelope);
}
