namespace SourceCrafter.LiteSpeedLink.Grains.Network;

public readonly record struct PeerSendStats(long Sent, long Dropped, long Failed, long Timeouts);

/// <summary>
/// Envio a un par: una cola propia y un solo Deliver en vuelo, asi un par lento o caido no frena a los demas ni al commit (el pump
/// solo encola). La cola copia cada trama (el pump reutiliza su buffer) y guarda como mucho <see cref="Capacity"/>: llena, se tira la
/// mas vieja (Raft reintenta). Cada Deliver lleva las tramas acumuladas (hasta ~<see cref="MaxBatchBytes"/>) y vence en
/// <see cref="SendTimeoutMs"/>.
/// </summary>
internal sealed class PeerSendQueue : IAsyncDisposable
{
    public const int Capacity = 1024;
    public const int SendTimeoutMs = 2000;
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    readonly Func<GrainsPeerLink> _connect;
    readonly long _epoch;
    readonly Queue<byte[]> _frames = new();
    readonly CancellationTokenSource _closing = new();
    // Solo desde el drenaje en curso.
    GrainsPeerLink? _link;
    Task _drain = Task.CompletedTask;
    bool _draining;
    bool _closed;
    long _sent;
    long _dropped;
    long _failed;
    long _timeouts;

    public PeerSendQueue(Func<GrainsPeerLink> connect, long epoch)
    {
        _connect = connect;
        _epoch = epoch;
    }

    public PeerSendStats Stats => new(Interlocked.Read(ref _sent), Interlocked.Read(ref _dropped), Interlocked.Read(ref _failed), Interlocked.Read(ref _timeouts));

    public void Enqueue(ReadOnlySpan<byte> frame)
    {
        byte[] copy = frame.ToArray();
        lock (_frames)
        {
            if (_closed) return;

            if (_frames.Count == Capacity)
            {
                _frames.Dequeue();
                Interlocked.Increment(ref _dropped);
            }

            _frames.Enqueue(copy);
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
                // recupera sola). Techo: un par solo lento paga un handshake por plazo vencido.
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
            drain = _drain;
        }

        _closing.Cancel();
        await drain.ConfigureAwait(false);
        if (_link is { } link) await link.DisposeAsync().ConfigureAwait(false);
        _closing.Dispose();
    }
}
