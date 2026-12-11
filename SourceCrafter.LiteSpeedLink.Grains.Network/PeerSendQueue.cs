using System.Runtime.CompilerServices;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Envios a un par: tramas entregadas, tiradas por cola llena, perdidas en envios fallidos, envios con plazo vencido (el del envio o el de
/// connect + handshake, <see cref="GrainsOptions.ConnectTimeoutMs"/>) y tramas que nunca caben en un Deliver (se tiran sin enviar ni
/// reiniciar la conexion).
/// </summary>
public readonly record struct PeerSendStats(long Sent, long Dropped, long Failed, long Timeouts, long OversizeFrames);

/// <summary>
/// Envio a un par: una cola propia y un solo Deliver en vuelo, asi un par lento o caido no frena a los demas ni al commit (el pump
/// solo encola). La cola copia cada trama (el pump reutiliza su buffer; la copia va a un array ya entregado de la misma longitud si lo hay) y guarda como mucho <see cref="Capacity"/> tramas y
/// <see cref="MaxQueuedBytes"/> bytes: llena, se tiran las mas viejas (Raft reintenta). Cada Deliver lleva las tramas acumuladas (hasta
/// ~<see cref="MaxBatchBytes"/>) y vence en <see cref="SendTimeoutMs"/>.
/// <para>
/// Sin asignaciones por Deliver en regimen: el drenaje es un elemento de trabajo persistente (esta cola) que no espera al envio (su
/// continuacion vuelve a programarlo), con la lista del lote, el array de tramas (si el lote mide lo mismo) y el CTS del plazo
/// (<c>TryReset</c>) reutilizados. Medido: 2-4 Deliver en vuelo por par no mejoraron el tiempo (ver PLAN, P2c2).
/// </para>
/// </summary>
internal sealed class PeerSendQueue : IAsyncDisposable, IThreadPoolWorkItem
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
    // Cerrojo del estado de la cola (_frames, _queuedBytes, _sending, _closed, _drained).
    readonly Queue<byte[]> _frames = new();
    readonly List<byte[]> _batch = new();
    readonly Action _continuation;
    long _queuedBytes;
    // Un Deliver en vuelo o el drenaje programado: como mucho uno a la vez.
    bool _sending;
    bool _closed;
    TaskCompletionSource? _drained;
    // Solo desde el envio en curso.
    GrainsPeerLink? _link;
    CancellationTokenSource _timeout = new();
    byte[][] _sendFrames = [];
    ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter _awaiter;
    // Fallos seguidos (solo desde el envio en curso): fijan la espera antes del siguiente intento.
    int _failures;
    long _sent;
    long _dropped;
    long _failed;
    long _timeouts;
    long _oversize;

    public PeerSendQueue(Func<GrainsPeerLink> connect, long epoch, Action? lost = null)
    {
        _connect = connect;
        if (lost is not null) _lost = _ => lost();
        _epoch = epoch;
        _continuation = () => Delivered(synchronous: false);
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
            if (_sending) return;

            // Fuera del hilo del pump: serializar y escribir la trama no lo retrasa.
            _sending = true;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    // Toma el lote (en orden) e inicia su Deliver; el siguiente lo inicia la continuacion.
    void IThreadPoolWorkItem.Execute()
    {
        lock (_frames)
        {
            if (_closed || _frames.Count == 0)
            {
                _sending = false;
                _drained?.TrySetResult();
                return;
            }

            long bytes = 0;
            do
            {
                byte[] frame = _frames.Dequeue();
                _queuedBytes -= frame.Length;
                _batch.Add(frame);
                bytes += frame.Length;
            }
            while (_frames.TryPeek(out byte[]? next) && bytes + next.Length <= MaxBatchBytes);
        }

        // MemoryPack serializa el array entero: hace falta su longitud exacta; se reutiliza si el lote mide lo mismo.
        if (_sendFrames.Length != _batch.Count) _sendFrames = new byte[_batch.Count][];
        _batch.CopyTo(_sendFrames);
        _batch.Clear();
        _timeout.CancelAfter(SendTimeoutMs);
        try
        {
            if (_link is null)
            {
                _link = _connect();
                if (_lost is not null) _link.Connection.ConnectionLost += _lost;
            }
            _awaiter = _link.GrainsPeer.DeliverAsync(_epoch, _sendFrames, _timeout.Token).ConfigureAwait(false).GetAwaiter();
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
        int count = _sendFrames.Length;
        // Entregadas: LSL ya las serializo, asi que vuelven al repuesto. Tras un fallo o plazo no se reutilizan (pueden seguir en uso).
        if (error is null) Return(_sendFrames);
        Array.Clear(_sendFrames);
        bool timedOut = error is TimeoutException;
        if (!_timeout.TryReset())
        {
            timedOut |= _timeout.IsCancellationRequested;
            _timeout.Dispose();
            _timeout = new CancellationTokenSource();
        }

        bool closed;
        lock (_frames) closed = _closed;
        int backoffMs = 0;
        if (error is null)
        {
            Interlocked.Add(ref _sent, count);
            _failures = 0;
        }
        else if (!closed)
        {
            // Par caido, lento o conexion rota: las tramas se pierden (Raft reintenta en el siguiente latido).
            Interlocked.Add(ref _failed, count);
            if (timedOut) Interlocked.Increment(ref _timeouts);

            // ponytail: conexion nueva tras cualquier fallo o plazo vencido (una conexion atascada, p. ej. en el handshake, no se
            // recupera sola; liberarla cierra tambien el socket a medio abrir). Techo: un par solo lento paga un handshake por plazo.
            GrainsPeerLink? stale = _link;
            _link = null;
            if (stale is not null) _ = stale.DisposeAsync().AsTask();
            backoffMs = Math.Min(BackoffMs << Math.Min(_failures++, 4), MaxBackoffMs);
        }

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

    // El drenaje sigue en curso durante la espera (un solo envio a la vez); DisposeAsync cancela _timeout y la corta.
    async Task BackoffAsync(int ms)
    {
        try
        {
            await Task.Delay(ms, _timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        ((IThreadPoolWorkItem)this).Execute();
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
            drained = _sending ? (_drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task : Task.CompletedTask;
            // Cancela el envio en curso. Puede coincidir con Finish cambiando el CTS: ObjectDisposedException se ignora, y un CTS nuevo
            // cancelado no llega a usarse (el drenaje ve _closed).
            if (_sending) CancelTimeout();
        }

        await drained.ConfigureAwait(false);
        if (_link is { } link) await link.DisposeAsync().ConfigureAwait(false);
        _timeout.Dispose();
    }

    void CancelTimeout()
    {
        try
        {
            _timeout.Cancel();
        }
        catch (ObjectDisposedException)
        {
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
