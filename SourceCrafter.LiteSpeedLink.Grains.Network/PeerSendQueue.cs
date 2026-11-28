namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Envios a un par: tramas entregadas, tiradas por cola llena, perdidas en envios fallidos, envios con plazo vencido y tramas que
/// nunca caben en un Deliver (se tiran sin enviar ni reiniciar la conexion).
/// </summary>
public readonly record struct PeerSendStats(long Sent, long Dropped, long Failed, long Timeouts, long OversizeFrames);

/// <summary>
/// Envio a un par: una cola propia y un solo Deliver en vuelo, asi un par lento o caido no frena a los demas ni al commit (el pump
/// solo encola). La cola copia cada trama (el pump reutiliza su buffer) y guarda como mucho <see cref="Capacity"/> tramas y
/// <see cref="MaxQueuedBytes"/> bytes: llena, se tiran las mas viejas (Raft reintenta). Cada Deliver lleva las tramas acumuladas (hasta
/// ~<see cref="MaxBatchBytes"/>) y vence en <see cref="SendTimeoutMs"/>.
/// </summary>
internal sealed class PeerSendQueue : IAsyncDisposable
{
    public const int Capacity = 1024;
    public const long MaxQueuedBytes = 64L * 1024 * 1024;
    public const int SendTimeoutMs = 2000;
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    // Una trama mayor nunca cabe en el Deliver (tope del mensaje LSL menos la cabecera de MemoryPack: epoch, contador y longitud).
    public const int MaxFrameBytes = Framing.MaxMessageSize - 64;

    readonly Func<GrainsPeerLink> _connect;
    readonly long _epoch;
    readonly Queue<byte[]> _frames = new();
    readonly CancellationTokenSource _closing = new();
    // Solo desde el drenaje en curso.
    GrainsPeerLink? _link;
    Task _drain = Task.CompletedTask;
    long _queuedBytes;
    bool _draining;
    bool _closed;
    long _sent;
    long _dropped;
    long _failed;
    long _timeouts;
    long _oversize;

    public PeerSendQueue(Func<GrainsPeerLink> connect, long epoch)
    {
        _connect = connect;
        _epoch = epoch;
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

        byte[] copy = frame.ToArray();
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
            if (_draining) return;

            // Fuera del hilo del pump: serializar y escribir la trama no lo retrasa.
            _draining = true;
            _drain = Task.Run(DrainAsync);
        }
    }

    async Task DrainAsync()
    {
        var batch = new List<byte[]>();
        while (true)
        {
            lock (_frames)
            {
                if (_closed || _frames.Count == 0)
                {
                    _draining = false;
                    return;
                }

                long bytes = 0;
                do
                {
                    byte[] frame = _frames.Dequeue();
                    _queuedBytes -= frame.Length;
                    batch.Add(frame);
                    bytes += frame.Length;
                }
                while (_frames.TryPeek(out byte[]? next) && bytes + next.Length <= MaxBatchBytes);
            }

            byte[][] frames = [.. batch];
            batch.Clear();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            attempt.CancelAfter(SendTimeoutMs);
            try
            {
                _link ??= _connect();
                await _link.GrainsPeer.DeliverAsync(_epoch, frames, attempt.Token).ConfigureAwait(false);
                Interlocked.Add(ref _sent, frames.Length);
            }
            catch (Exception) when (!_closing.IsCancellationRequested)
            {
                // Par caido, lento o conexion rota: las tramas se pierden (Raft reintenta en el siguiente latido).
                Interlocked.Add(ref _failed, frames.Length);
                if (attempt.IsCancellationRequested) Interlocked.Increment(ref _timeouts);

                // ponytail: conexion nueva tras cualquier fallo o plazo vencido (una conexion atascada, p. ej. en el handshake, no se
                // recupera sola; liberarla cierra tambien el socket a medio abrir). Techo: un par solo lento paga un handshake por plazo.
                GrainsPeerLink? stale = _link;
                _link = null;
                if (stale is not null) _ = stale.DisposeAsync().AsTask();
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task drain;
        lock (_frames)
        {
            if (_closed) return;
            _closed = true;
            _frames.Clear();
            _queuedBytes = 0;
            drain = _drain;
        }

        _closing.Cancel();
        await drain.ConfigureAwait(false);
        if (_link is { } link) await link.DisposeAsync().ConfigureAwait(false);
        _closing.Dispose();
    }
}