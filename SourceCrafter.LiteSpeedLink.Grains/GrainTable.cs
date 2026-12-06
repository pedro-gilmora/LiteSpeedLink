using System.Collections.Concurrent;

namespace SourceCrafter.LiteSpeedLink;

public sealed class GrainTable<TKey, TGrain> : IAsyncDisposable where TKey : notnull where TGrain : class
{
    readonly ConcurrentDictionary<TKey, GrainActivation<TGrain>> _activations = new();
    readonly int _idleTimeoutMs, _turnTimeoutMs;
    readonly Timer _timer;
    int _disposed;
    // La liberacion en curso o hecha: quien llega despues la espera (el servidor drena al parar y el contenedor vuelve a liberar).
    Task? _disposal;
    // DisposeCoreAsync sella la tabla, bajo _sealGate, al dejarla vacia; solo una llamada que choca con el cierre despues del sello
    // libera su instancia ella misma (Live).
    readonly object _sealGate = new();
    bool _sealed;

    public GrainTable(int idleTimeoutMs, int turnTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(idleTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(turnTimeoutMs, Timeout.Infinite);
        _idleTimeoutMs = idleTimeoutMs;
        _turnTimeoutMs = turnTimeoutMs;
        var period = Math.Max(idleTimeoutMs / 2, 1000);
        _timer = new Timer(static state => ((GrainTable<TKey, TGrain>)state!).EvictIdle(), this, period, period);
    }

    public int Count => _activations.Count;

    public ValueTask<GrainTurn<TGrain>> EnterAsync<THost>(TKey key, THost host, Func<THost, TGrain> create, bool exclusive, CancellationToken token)
    {
        var activation = Acquire(key, host, create);

        if (!exclusive) return new(new GrainTurn<TGrain>(activation, false));

        var wait = activation.Turn.WaitAsync(_turnTimeoutMs, token);

        return wait.IsCompletedSuccessfully && wait.Result
            ? new(new GrainTurn<TGrain>(activation, true))
            : WaitTurnAsync(activation, wait, key);
    }

    /// <summary>
    /// Entrada de un grain persistente: antes de la primera llamada de cada activacion (exclusiva o entrelazada) se liga el estado con
    /// <paramref name="activate"/> y se lee una sola vez; ninguna llamada entra hasta que termina la lectura. Si la lectura falla, o el
    /// estado queda en conflicto de etag, la activacion se desaloja y la siguiente llamada crea otra que vuelve a leer (como Orleans).
    /// </summary>
    public ValueTask<GrainTurn<TGrain>> EnterAsync<THost>(TKey key, THost host, Func<THost, TGrain> create,
        Func<THost, TKey, TGrain, PersistentState> activate, bool exclusive, CancellationToken token)
    {
        var activation = Acquire(key, host, create);

        if (Volatile.Read(ref activation.Loading) is not { IsCompletedSuccessfully: true } || activation.Doomed)
            return ActivateAsync(key, host, create, activate, exclusive, token, activation, null);

        if (!exclusive) return new(new GrainTurn<TGrain>(activation, false));

        var wait = activation.Turn.WaitAsync(_turnTimeoutMs, token);

        return wait.IsCompletedSuccessfully && wait.Result && !activation.Doomed
            ? new(new GrainTurn<TGrain>(activation, true))
            : ActivateAsync(key, host, create, activate, exclusive, token, activation, wait);
    }

    // Espera la lectura (o la lanza) y, si es exclusiva, el turno; wait: el turno ya pedido. Una activacion desalojada se cambia por otra,
    // pero solo con su turno tomado: la llamada exclusiva que esta dentro termina antes de que empiece la nueva activacion.
    async ValueTask<GrainTurn<TGrain>> ActivateAsync<THost>(TKey key, THost host, Func<THost, TGrain> create,
        Func<THost, TKey, TGrain, PersistentState> activate, bool exclusive, CancellationToken token, GrainActivation<TGrain> activation, Task<bool>? wait)
    {
        while (true)
        {
            // Visto desalojable una vez, se desaloja aunque la llamada de dentro vuelva a leer: la decision no se deshace.
            var evict = false;

            try
            {
                if (wait is null)
                {
                    await Load(key, host, activate, activation).WaitAsync(token).ConfigureAwait(false);

                    evict = activation.Doomed;

                    if (!exclusive && !evict) return new GrainTurn<TGrain>(activation, false);

                    wait = activation.Turn.WaitAsync(_turnTimeoutMs, token);
                }

                if (!await wait.ConfigureAwait(false)) throw new TimeoutException($"Grain '{key}': turn not acquired within {_turnTimeoutMs} ms.");

                wait = null;

                // Solo una exclusiva llega aqui sin desalojo pendiente.
                if (!evict && !activation.Doomed) return new GrainTurn<TGrain>(activation, true);
            }
            catch
            {
                activation.Leave();
                throw;
            }

            activation.Evicted = true;
            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
            activation.Turn.Release();
            activation.Leave();
            activation = Acquire(key, host, create);
        }
    }
    // Una lectura por activacion, compartida por todas las llamadas que llegan antes de que termine; no depende del token de ninguna.
    Task Load<THost>(TKey key, THost host, Func<THost, TKey, TGrain, PersistentState> activate, GrainActivation<TGrain> activation)
    {
        if (Volatile.Read(ref activation.Loading) is { } loading) return loading;

        TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (Interlocked.CompareExchange(ref activation.Loading, loaded.Task, null) is { } other) return other;

        _ = ReadAsync(key, host, activate, activation, loaded);
        return loaded.Task;
    }

    async Task ReadAsync<THost>(TKey key, THost host, Func<THost, TKey, TGrain, PersistentState> activate, GrainActivation<TGrain> activation,
        TaskCompletionSource loaded)
    {
        try
        {
            var state = activation.State = activate(host, key, activation.Grain);
            await state.ReadStateAsync().ConfigureAwait(false);
            loaded.SetResult();
        }
        catch (Exception e)
        {
            // Todas las llamadas que esperaban la lectura fallan con ella; la siguiente crea otra activacion.
            activation.Failed = true;
            activation.Evicted = true;
            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));

            // Sin nadie esperando (la llamada que la pidio se cancelo), nadie la soltaria: se libera aqui.
            if (Interlocked.CompareExchange(ref activation.Refs, -1, 0) == 0) GrainActivation<TGrain>.DisposeDetached(activation.Grain);

            loaded.SetException(e);
        }
    }

    async ValueTask<GrainTurn<TGrain>> WaitTurnAsync(GrainActivation<TGrain> activation, Task<bool> wait, TKey key)
    {
        bool acquired;

        try
        {
            acquired = await wait.ConfigureAwait(false);
        }
        catch
        {
            Interlocked.Decrement(ref activation.Refs);
            throw;
        }

        if (acquired) return new GrainTurn<TGrain>(activation, true);

        Interlocked.Decrement(ref activation.Refs);
        throw new TimeoutException($"Grain '{key}': turn not acquired within {_turnTimeoutMs} ms.");
    }

    // Devuelve la activacion de la clave con una referencia tomada; Refs == -1 significa desalojada: se quita y se reintenta.
    GrainActivation<TGrain> Acquire<THost>(TKey key, THost host, Func<THost, TGrain> create)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        while (true)
        {
            if (!_activations.TryGetValue(key, out var activation))
            {
                // Nace con la referencia del llamador, asi el desalojo no puede ganarle entre TryAdd y el incremento.
                var fresh = new GrainActivation<TGrain>(create(host)) { Refs = 1 };

                if (_activations.TryAdd(key, fresh)) return Live(key, fresh);

                // Otro llamador inserto primero: la instancia creada no se publica, se libera.
                GrainActivation<TGrain>.DisposeDetached(fresh.Grain);
                continue;
            }

            for (int refs = Volatile.Read(ref activation.Refs), seen; refs >= 0; refs = seen)
                if ((seen = Interlocked.CompareExchange(ref activation.Refs, refs + 1, refs)) == refs)
                    return Live(key, activation);

            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
        }
    }

    // Segunda comprobacion tras tomar la referencia (los Interlocked de ambos lados ordenan la carrera con DisposeAsync): si la
    // liberacion ya empezo, se suelta la referencia y la activacion se queda en la tabla, que DisposeCoreAsync recorre hasta vaciar: la
    // libera y espera su DisposeAsync. Tras el sello (la liberacion ya termino) no queda nadie que la espere y la libera el ultimo en
    // soltarla. ponytail: ese caso (una llamada que paso la primera comprobacion y aun creaba su instancia cuando la tabla termino) no se
    // espera; esperarlo exigiria contar las entradas en el camino caliente.
    GrainActivation<TGrain> Live(TKey key, GrainActivation<TGrain> activation)
    {
        if (Volatile.Read(ref _disposed) == 0) return activation;

        if (Interlocked.Decrement(ref activation.Refs) == 0)
        {
            lock (_sealGate)
            {
                if (_sealed && Interlocked.CompareExchange(ref activation.Refs, -1, 0) == 0)
                {
                    _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
                    GrainActivation<TGrain>.DisposeDetached(activation.Grain);
                }
            }
        }

        throw new ObjectDisposedException(GetType().FullName);
    }

    // Comparte camino con el temporizador: nunca lanza. Quien mueve Refs de 0 a -1 es el unico que libera la instancia.
    // Una entrada que entra y sale entre la lectura de LastUsed y el CAS puede adelantar el desalojo; es inocuo porque nadie la retiene.
    public int EvictIdle()
    {
        var now = Environment.TickCount64;
        var evicted = 0;

        foreach (var (key, activation) in _activations)
        {
            // Una desalojada (estado en conflicto o lectura fallida) sale sin esperar al plazo ocioso; si ya se libero (-1), solo se quita.
            var doomed = activation.Doomed;

            if (!doomed && now - Volatile.Read(ref activation.LastUsed) <= _idleTimeoutMs) continue;

            if (Interlocked.CompareExchange(ref activation.Refs, -1, 0) != 0)
            {
                if (doomed && Volatile.Read(ref activation.Refs) == -1)
                    _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));

                continue;
            }

            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
            GrainActivation<TGrain>.DisposeDetached(activation.Grain);
            evicted++;
        }

        return evicted;
    }

    // Rechaza entradas nuevas y deja terminar las llamadas en curso (exclusivas o no) hasta el plazo de turno, contado una vez
    // para toda la tabla; vencido, libera igualmente. Las llamadas siguientes esperan a la primera.
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return new(WaitDisposal());

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _disposal, done.Task);
        _ = DisposeCoreAsync(done);
        return new(done.Task);
    }

    // Entre el Exchange y la publicacion de la tarea solo se crea su TaskCompletionSource: quien llega ahi gira hasta verla.
    Task WaitDisposal()
    {
        var spin = new SpinWait();
        Task? disposal;
        while ((disposal = Volatile.Read(ref _disposal)) is null) spin.SpinOnce();
        return disposal;
    }

    async Task DisposeCoreAsync(TaskCompletionSource done)
    {
        try
        {
            await _timer.DisposeAsync().ConfigureAwait(false);

            var deadline = Environment.TickCount64 + _turnTimeoutMs;

            // Hasta vaciarla: una llamada que choca con el cierre deja su activacion en la tabla quiza despues de recorrerla (Live).
            while (true)
            {
                foreach (var (key, activation) in _activations)
                {
                    // El turno espera sin sondeo a la llamada exclusiva en curso; se devuelve enseguida para no bloquear a las ya encoladas.
                    if (Volatile.Read(ref activation.Refs) > 0 && await activation.Turn.WaitAsync(Remaining(deadline)).ConfigureAwait(false))
                        activation.Turn.Release();

                    while (Volatile.Read(ref activation.Refs) > 0 && Remaining(deadline) != 0)
                        await Task.Delay(10).ConfigureAwait(false);

                    var refs = Interlocked.Exchange(ref activation.Refs, -1);
                    _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));

                    // Ya liberada por otro camino (desalojo, lectura fallida).
                    if (refs == -1) continue;

                    try
                    {
                        if (activation.Grain is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        else (activation.Grain as IDisposable)?.Dispose();
                    }
                    catch
                    {
                        // Una instancia que falla al liberarse no impide liberar las demas.
                    }
                }

                lock (_sealGate)
                {
                    if (_activations.IsEmpty)
                    {
                        _sealed = true;
                        break;
                    }
                }
            }

            done.SetResult();
        }
        catch (Exception ex)
        {
            done.SetException(ex);
        }
    }

    int Remaining(long deadline) =>
        _turnTimeoutMs == Timeout.Infinite ? Timeout.Infinite : (int)Math.Max(0, deadline - Environment.TickCount64);
}

public readonly struct GrainTurn<TGrain> : IDisposable
{
    readonly GrainActivation<TGrain> _activation;
    readonly bool _exclusive;

    internal GrainTurn(GrainActivation<TGrain> activation, bool exclusive)
    {
        _activation = activation;
        _exclusive = exclusive;
    }

    public TGrain Grain => _activation.Grain;

    public void Dispose()
    {
        Volatile.Write(ref _activation.LastUsed, Environment.TickCount64);
        if (_exclusive) _activation.Turn.Release();
        _activation.Leave();
    }
}

sealed class GrainActivation<TGrain>(TGrain grain)
{
    public readonly TGrain Grain = grain;
    public readonly SemaphoreSlim Turn = new(1, 1);
    public int Refs;
    public long LastUsed = Environment.TickCount64;

    // Solo grains persistentes: estado ligado y su lectura, una por activacion; Failed si la lectura fallo. Evicted es de un solo
    // sentido: fuera de la tabla, ni volver a leer el estado la recupera.
    public PersistentState? State;
    public Task? Loading;
    public volatile bool Failed;
    public volatile bool Evicted;

    public bool Doomed => Failed || Evicted || State is { Stale: true };

    // Suelta una referencia; la ultima de una activacion desalojada libera la instancia (quien mueve Refs de 0 a -1).
    public void Leave()
    {
        if (Interlocked.Decrement(ref Refs) == 0 && Doomed && Interlocked.CompareExchange(ref Refs, -1, 0) == 0) DisposeDetached(Grain);
    }

    public static void DisposeDetached(TGrain grain)
    {
        try
        {
            if (grain is IAsyncDisposable asyncDisposable) _ = Observe(asyncDisposable.DisposeAsync());
            else (grain as IDisposable)?.Dispose();
        }
        catch
        {
        }

        static async Task Observe(ValueTask disposal)
        {
            try { await disposal.ConfigureAwait(false); } catch { }
        }
    }
}
