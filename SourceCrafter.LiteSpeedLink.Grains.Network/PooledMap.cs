using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// <c>map(await pending)</c> sin maquina de estados por llamada: un objeto reutilizado (IValueTaskSource) que vuelve a su pool cuando el
/// consumidor lee el resultado. A diferencia de <c>PoolingAsyncValueTaskMethodBuilder</c> (una cache pequena por nucleo, que con 100
/// llamadas a la vez asignaba mas y tardaba mas), el pool crece hasta la concurrencia maxima y no asigna en regimen.
/// <para>Contrato de ValueTask: el resultado se lee una sola vez. ponytail: el pool no tiene tope (como mucho la concurrencia maxima).</para>
/// </summary>
internal sealed class PooledMap<TIn, TOut> : IValueTaskSource<TOut>
{
    static readonly ConcurrentQueue<PooledMap<TIn, TOut>> s_pool = new();

    ManualResetValueTaskSourceCore<TOut> _core;
    ConfiguredValueTaskAwaitable<TIn>.ConfiguredValueTaskAwaiter _awaiter;
    Func<TIn, object?, TOut> _map = null!;
    object? _state;
    readonly Action _completed;

    PooledMap()
    {
        _completed = Complete;
    }

    // map: delegado estatico (sin capturas), asi no asigna por llamada; state le llega tal cual.
    public static ValueTask<TOut> Run(ValueTask<TIn> pending, Func<TIn, object?, TOut> map, object? state = null)
    {
        if (pending.IsCompletedSuccessfully) return new ValueTask<TOut>(map(pending.Result, state));

        PooledMap<TIn, TOut> op = s_pool.TryDequeue(out PooledMap<TIn, TOut>? pooled) ? pooled : new PooledMap<TIn, TOut>();
        op._map = map;
        op._state = state;
        op._awaiter = pending.ConfigureAwait(false).GetAwaiter();
        var task = new ValueTask<TOut>(op, op._core.Version);
        if (op._awaiter.IsCompleted) op.Complete();
        else op._awaiter.UnsafeOnCompleted(op._completed);
        return task;
    }

    void Complete()
    {
        try
        {
            TIn value = _awaiter.GetResult();
            _awaiter = default;
            _core.SetResult(_map(value, _state));
        }
        catch (Exception e)
        {
            _awaiter = default;
            _core.SetException(e);
        }
    }

    public TOut GetResult(short token)
    {
        // Solo la lectura valida (version actual y ya completada) recicla: un mal uso nunca devuelve dos veces ni uno en curso al pool.
        bool recycle = token == _core.Version && _core.GetStatus(token) != ValueTaskSourceStatus.Pending;
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            if (recycle)
            {
                _core.Reset();
                _map = null!;
                _state = null;
                s_pool.Enqueue(this);
            }
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
