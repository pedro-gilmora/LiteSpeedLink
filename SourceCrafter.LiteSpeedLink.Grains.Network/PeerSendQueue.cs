using System.Runtime.CompilerServices;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Envios a un par: tramas entregadas, tiradas por cola llena, perdidas en envios fallidos, envios con plazo vencido (el del envio o el de
/// connect + handshake, <see cref="GrainsOptions.ConnectTimeoutMs"/>) y tramas que nunca caben en un Deliver (se tiran sin enviar ni
/// reiniciar la conexion).
/// </summary>
public readonly record struct PeerSendStats(long Sent, long Dropped, long Failed, long Timeouts, long OversizeFrames);

/// <summary>
/// Envio a un par: una cola propia y hasta <c>window</c> Deliver en vuelo (<see cref="GrainsOptions.PeerWindow"/>, 1 por defecto), asi un par
/// lento o caido no frena a los demas ni al commit (el pump solo encola). La cola copia cada trama (el pump reutiliza su buffer; la copia va a
/// un array ya entregado de la misma longitud si lo hay) y guarda como mucho <see cref="Capacity"/> tramas y <see cref="MaxQueuedBytes"/>
/// bytes: llena, se tiran las mas viejas (Raft reintenta). Cada Deliver lleva las tramas acumuladas (hasta ~<see cref="MaxBatchBytes"/>), en
/// orden de cola, y vence en <see cref="SendTimeoutMs"/>. Con mas de uno en vuelo los lotes salen en orden pero pueden llegar desordenados:
/// Raft lo tolera (un Append viejo se rechaza o no cambia nada).
/// <para>
/// Sin asignaciones por Deliver en regimen: cada envio de la ventana es un elemento de trabajo persistente que no espera al Deliver (su
/// continuacion vuelve a programarlo), con la lista del lote, el array de tramas (si el lote mide lo mismo) y el CTS del plazo
/// (<c>TryReset</c>) reutilizados. Medido en loopback: 2-4 Deliver en vuelo por par no mejoraron el tiempo (ver PLAN, P2c2).
/// </para>
/// </summary>
internal sealed class PeerSendQueue : IAsyncDisposable
{
    public const int Capacity = 1024;
    public const long MaxQueuedBytes = 64L * 1024 * 1024;
    public const int SendTimeoutMs = 2000;
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    // Tras un connect o Deliver fallido el siguiente intento espera BackoffMs x 2^(fallos-1), hasta MaxBackoffMs; el primer exito la
    // reinicia. Sin ella, con tramas siempre en cola (latidos de Raft), un par caido se reconectaba en cada lote. Un par que vuelve se
    // alcanza como mucho MaxBackoffMs despues: dentro del timeout de eleccion de Raft (1-2 s), y su latido (100 ms) lo repite.
    public const int BackoffMs = 100;
    public const int MaxBackoffMs = 1000;

    // Una trama mayor nunca cabe en el Deliver (tope del mensaje LSL menos la cabecera de MemoryPack: epoch, contador y longitud).
    public const int MaxFrameBytes = Framing.MaxMessageSize - 64;

    readonly Func<GrainsPeerLink> _connect;
    // Aviso de conexion perdida de LSL en cada conexion abierta hacia el par (una vez por conexion; corre en su lector).
    readonly Action<Exception>? _lost;
    readonly long _epoch;
    // Cerrojo del estado de la cola (_frames, _queuedBytes, _free, _closed, _backoff, _drained, _link, _failures).
    readonly Queue<byte[]> _frames = new();
    readonly Sender[] _senders;
    // Envios de la ventana sin trabajo; los demas estan en vuelo, programados o esperando tras un fallo.
    readonly Stack<Sender> _free;
    long _queuedBytes;
    bool _closed;
    // Tras un fallo, el envio que lo vio espera la pausa y ningun otro empieza ni conecta hasta que vuelve (solo el la levanta).
    Sender? _backoff;
    TaskCompletionSource? _drained;
    // Se escribe bajo el cerrojo; Link la lee sin el.
    GrainsPeerLink? _link;
    // Fallos seguidos (uno por conexion caida, no por envio): fijan la espera antes del siguiente intento.
    int _failures;
    long _sent;
    long _dropped;
    long _failed;
    long _timeouts;
    long _oversize;

    public PeerSendQueue(Func<GrainsPeerLink> connect, long epoch, Action? lost = null, int window = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, 1);
        _connect = connect;
        if (lost is not null) _lost = _ => lost();
        _epoch = epoch;
        _senders = new Sender[window];
        _free = new Stack<Sender>(window);
        for (int i = window - 1; i >= 0; i--) _free.Push(_senders[i] = new Sender(this));
    }

    public PeerSendStats Stats => new(Interlocked.Read(ref _sent), Interlocked.Read(ref _dropped), Interlocked.Read(ref _failed), Interlocked.Read(ref _timeouts),
        Interlocked.Read(ref _oversize));

    public void Enqueue(ReadOnlySpan<byte> frame)
    {
        if (frame.Length > MaxFrameBytes)
        {
            // ponytail: un sobre (en la practica un snapshot) por encima del tope de Deliver no se puede enviar; se cuenta y Raft lo
            // reintentara igual de grande. Techo: ~16 MB de snapshot por particion hasta trocear snapshots (P3).
            Interlocked.Increment(ref _oversize);
            return;
        }

        byte[] copy = Rent(frame.Length);
        frame.CopyTo(copy);
        lock (_frames)
        {
            if (_closed) return;

            while (_frames.Count > 0 && (_frames.Count == Capacity || _queuedBytes + copy.Length > MaxQueuedBytes))
            {
                _queuedBytes -= _frames.Dequeue().Length;
                Interlocked.Increment(ref _dropped);
            }

            _frames.Enqueue(copy);
            _queuedBytes += copy.Length;
            StartSender();
        }
    }

    // Bajo el cerrojo: un envio libre toma el siguiente lote fuera del hilo del pump (serializar y escribir la trama no lo retrasa).
    void StartSender()
    {
        if (_backoff is null && _free.TryPop(out Sender? sender)) ThreadPool.UnsafeQueueUserWorkItem(sender, preferLocal: false);
    }

    // Bajo el cerrojo.
    void Release(Sender sender)
    {
        _free.Push(sender);
        if (_free.Count == _senders.Length) _drained?.TrySetResult();
    }

    // La conexion vigente, o null si un envio espera tras un fallo (nadie reconecta antes de que vuelva) o la cola esta cerrada. Se crea fuera
    // del cerrojo del pump (opciones TLS); si dos envios la crean a la vez, se queda la primera y la otra se libera.
    GrainsPeerLink? Link()
    {
        if (Volatile.Read(ref _link) is { } current) return current;
        lock (_frames)
        {
            if (_backoff is not null || _closed) return null;
            if (_link is not null) return _link;
        }

        GrainsPeerLink created = _connect();
        GrainsPeerLink? installed;
        lock (_frames)
        {
            if (_link is null && _backoff is null && !_closed)
            {
                if (_lost is not null) created.Connection.ConnectionLost += _lost;
                Volatile.Write(ref _link, created);
                return created;
            }

            installed = _link;
        }

        _ = created.DisposeAsync().AsTask();
        return installed;
    }

    public async ValueTask DisposeAsync()
    {
        Task drained;
        lock (_frames)
        {
            if (_closed) return;
            _closed = true;
            _frames.Clear();
            _queuedBytes = 0;
            bool busy = _free.Count < _senders.Length;
            drained = busy ? (_drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;
            // Cancela los envios en curso y las esperas tras un fallo. Puede coincidir con Finish cambiando el CTS: ObjectDisposedException se
            // ignora, y un CTS nuevo sin cancelar no llega a usarse (el envio ve _closed).
            if (busy) foreach (Sender sender in _senders) sender.Cancel();
        }

        await drained.ConfigureAwait(false);
        if (_link is { } link) await link.DisposeAsync().ConfigureAwait(false);
        foreach (Sender sender in _senders) sender.DisposeTimeout();
    }

    // Un Deliver de la ventana: toma el lote (en orden) e inicia su Deliver; el siguiente lo inicia su continuacion.
    sealed class Sender : IThreadPoolWorkItem
    {
        // Lote sin conexion (otro envio espera tras un fallo): cuenta como perdido pero no es un fallo de conexion propio.
        static readonly Exception Refused = new IOException("The peer link is backing off after a failure.");

        readonly PeerSendQueue _queue;
        readonly List<byte[]> _batch = new();
        readonly Action _continuation;
        byte[][] _sendFrames = [];
        CancellationTokenSource _timeout = new();
        ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _awaiter;
        // La conexion del Deliver en curso: solo el primer envio que ve caer la conexion vigente la sustituye y espera.
        GrainsPeerLink? _link;

        public Sender(PeerSendQueue queue)
        {
            _queue = queue;
            _continuation = () => Delivered(synchronous: false);
        }

        public void Cancel()
        {
            try
            {
                _timeout.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void DisposeTimeout() => _timeout.Dispose();

        void IThreadPoolWorkItem.Execute()
        {
            PeerSendQueue queue = _queue;
            lock (queue._frames)
            {
                if (queue._closed || queue._backoff is not null || queue._frames.Count == 0)
                {
                    queue.Release(this);
                    return;
                }

                long bytes = 0;
                do
                {
                    byte[] frame = queue._frames.Dequeue();
                    queue._queuedBytes -= frame.Length;
                    _batch.Add(frame);
                    bytes += frame.Length;
                }
                while (queue._frames.TryPeek(out byte[]? next) && bytes + next.Length <= MaxBatchBytes);

                // Queda mas: otro envio libre de la ventana toma el siguiente lote.
                if (queue._frames.Count > 0) queue.StartSender();
            }

            // MemoryPack serializa el array entero: hace falta su longitud exacta; se reutiliza si el lote mide lo mismo.
            if (_sendFrames.Length != _batch.Count) _sendFrames = new byte[_batch.Count][];
            _batch.CopyTo(_sendFrames);
            _batch.Clear();
            _timeout.CancelAfter(SendTimeoutMs);
            _link = null;
            try
            {
                // Sin conexion durante la espera de otro envio (o con la cola cerrada): el lote ya tomado se pierde como en un fallo (Raft
                // reintenta), sin sustituir conexion ni sumar otra espera.
                if (queue.Link() is not { } link)
                {
                    Finish(Refused, synchronous: true);
                    return;
                }

                _link = link;
                _awaiter = _link.GrainsPeer.DeliverAsync(queue._epoch, _sendFrames, _timeout.Token).ConfigureAwait(false).GetAwaiter();
            }
            catch (Exception ex)
            {
                Finish(ex, synchronous: true);
                return;
            }

            if (_awaiter.IsCompleted) Delivered(synchronous: true);
            else _awaiter.UnsafeOnCompleted(_continuation);
        }

        void Delivered(bool synchronous)
        {
            Exception? error = null;
            try
            {
                _awaiter.GetResult();
            }
            catch (Exception ex)
            {
                error = ex;
            }

            _awaiter = default;
            Finish(error, synchronous);
        }

        void Finish(Exception? error, bool synchronous)
        {
            PeerSendQueue queue = _queue;
            int count = _sendFrames.Length;
            // Entregadas: LSL ya las serializo, asi que vuelven al repuesto. Tras un fallo o plazo no se reutilizan (pueden seguir en uso).
            if (error is null) queue.Return(_sendFrames);
            Array.Clear(_sendFrames);
            bool timedOut = error is TimeoutException;
            if (!_timeout.TryReset())
            {
                timedOut |= _timeout.IsCancellationRequested;
                _timeout.Dispose();
                _timeout = new CancellationTokenSource();
            }

            GrainsPeerLink? used = _link, stale = null;
            _link = null;
            bool closed = false;
            int backoffMs = 0;
            if (error is null)
            {
                // Sin el cerrojo del pump en el camino normal (lo toma en cada trama): solo tras un fallo hay contador que reiniciar.
                if (Volatile.Read(ref queue._failures) != 0)
                {
                    lock (queue._frames) queue._failures = 0;
                }
            }
            else
            {
                lock (queue._frames)
                {
                    closed = queue._closed;
                    if (!closed && !ReferenceEquals(error, Refused) && queue._backoff is null
                        && (used is null ? queue._link is null : ReferenceEquals(used, queue._link)))
                    {
                        // ponytail: conexion nueva tras cualquier fallo o plazo vencido (una conexion atascada, p. ej. en el handshake, no se
                        // recupera sola; liberarla cierra tambien el socket a medio abrir). Techo: un par solo lento paga un handshake por plazo.
                        // Los demas envios en vuelo por la misma conexion, o durante la espera, solo pierden sus tramas: no la sustituyen ni
                        // suman espera.
                        stale = queue._link;
                        Volatile.Write(ref queue._link, null);
                        backoffMs = Math.Min(BackoffMs << Math.Min(queue._failures++, 4), MaxBackoffMs);
                        queue._backoff = this;
                    }
                }
            }

            if (error is null)
            {
                Interlocked.Add(ref queue._sent, count);
            }
            else if (!closed)
            {
                // Par caido, lento o conexion rota: las tramas se pierden (Raft reintenta en el siguiente latido).
                Interlocked.Add(ref queue._failed, count);
                if (timedOut) Interlocked.Increment(ref queue._timeouts);
            }

            if (stale is not null) _ = stale.DisposeAsync().AsTask();
            if (backoffMs > 0)
            {
                _ = BackoffAsync(backoffMs);
                return;
            }

            // Siguiente lote: en este hilo si el Deliver completo en una continuacion (pila nueva); si completo en linea, vuelve al pool
            // para no anidar envios que fallan sincronamente.
            if (synchronous) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            else ((IThreadPoolWorkItem)this).Execute();
        }

        // Ningun envio empieza durante la espera; DisposeAsync cancela _timeout y la corta.
        async Task BackoffAsync(int ms)
        {
            try
            {
                await Task.Delay(ms, _timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            lock (_queue._frames)
            {
                if (_queue._backoff == this) _queue._backoff = null;
            }

            ((IThreadPoolWorkItem)this).Execute();
        }
    }

    // Repuesto de tramas ya entregadas, por longitud exacta (Deliver serializa el array entero, asi que no vale uno mayor). En regimen las
    // tramas de un par repiten tamano (mismo Append, misma respuesta), asi que la copia de Enqueue no asigna. Pocas y pequenas.
    const int SpareSlots = 16;
    const int MaxSpareBytes = 64 * 1024;
    readonly byte[]?[] _spare = new byte[SpareSlots][];
    int _spareNext;

    byte[] Rent(int length)
    {
        if (length <= MaxSpareBytes)
        {
            lock (_spare)
            {
                for (int i = 0; i < _spare.Length; i++)
                {
                    if (_spare[i] is { } spare && spare.Length == length)
                    {
                        _spare[i] = null;
                        return spare;
                    }
                }
            }
        }

        return new byte[length];
    }

    void Return(byte[][] frames)
    {
        lock (_spare)
        {
            foreach (byte[] frame in frames)
            {
                if (frame.Length > MaxSpareBytes) continue;

                int slot = Array.IndexOf(_spare, null);
                if (slot < 0)
                {
                    slot = _spareNext;
                    _spareNext = (_spareNext + 1) % SpareSlots;
                }

                _spare[slot] = frame;
            }
        }
    }
}
