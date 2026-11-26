using System.Collections.Concurrent;

namespace SourceCrafter.LiteSpeedLink;

public sealed class GrainTable<TKey, TGrain> : IAsyncDisposable where TKey : notnull where TGrain : class
{
    readonly ConcurrentDictionary<TKey, GrainActivation<TGrain>> _activations = new();
    readonly int _idleTimeoutMs, _turnTimeoutMs;
    readonly Timer _timer;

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
        while (true)
        {
            if (!_activations.TryGetValue(key, out var activation))
            {
                // Nace con la referencia del llamador, asi el desalojo no puede ganarle entre TryAdd y el incremento.
                var fresh = new GrainActivation<TGrain>(create(host)) { Refs = 1 };

                if (_activations.TryAdd(key, fresh)) return fresh;

                // Otro llamador inserto primero: la instancia creada no se publica, se libera.
                DisposeDetached(fresh.Grain);
                continue;
            }

            for (int refs = Volatile.Read(ref activation.Refs), seen; refs >= 0; refs = seen)
                if ((seen = Interlocked.CompareExchange(ref activation.Refs, refs + 1, refs)) == refs)
                    return activation;

            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
        }
    }

    // Comparte camino con el temporizador: nunca lanza. Quien mueve Refs de 0 a -1 es el unico que libera la instancia.
    // Una entrada que entra y sale entre la lectura de LastUsed y el CAS puede adelantar el desalojo; es inocuo porque nadie la retiene.
    public int EvictIdle()
    {
        var now = Environment.TickCount64;
        var evicted = 0;

        foreach (var (key, activation) in _activations)
        {
            if (now - Volatile.Read(ref activation.LastUsed) <= _idleTimeoutMs
                || Interlocked.CompareExchange(ref activation.Refs, -1, 0) != 0)
                continue;

            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));
            DisposeDetached(activation.Grain);
            evicted++;
        }

        return evicted;
    }

    // ponytail: una entrada concurrente con DisposeAsync puede crear una activacion que ya no se libera; el host deja de aceptar
    // llamadas antes de disponer la tabla. Si hiciera falta, marcar la tabla como dispuesta y rechazar EnterAsync.
    public async ValueTask DisposeAsync()
    {
        await _timer.DisposeAsync().ConfigureAwait(false);

        foreach (var (key, activation) in _activations)
        {
            if (Interlocked.Exchange(ref activation.Refs, -1) == -1) continue;

            _activations.TryRemove(new KeyValuePair<TKey, GrainActivation<TGrain>>(key, activation));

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
    }

    static void DisposeDetached(TGrain grain)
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
        Interlocked.Decrement(ref _activation.Refs);
    }
}

sealed class GrainActivation<TGrain>(TGrain grain)
{
    public readonly TGrain Grain = grain;
    public readonly SemaphoreSlim Turn = new(1, 1);
    public int Refs;
    public long LastUsed = Environment.TickCount64;
}
