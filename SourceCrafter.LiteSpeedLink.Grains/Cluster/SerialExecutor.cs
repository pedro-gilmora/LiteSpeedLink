using System.Collections.Concurrent;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public interface IExecutorWork
{
    void Run();
}

/// <summary>
/// Cola sin cerrojos drenada por un solo work item del thread pool a la vez: todo lo encolado corre en serie. Tras cada lote
/// (hasta <see cref="MaxBatch"/> trabajos) llama a afterBatch. Una excepcion de un trabajo o de afterBatch va a onFault (que no
/// debe lanzar) y el drenaje sigue.
/// </summary>
public sealed class SerialExecutor : IThreadPoolWorkItem
{
    // Tope por lote: un executor cargado devuelve el hilo al pool entre lotes y afterBatch no espera a una cola sin fin.
    public const int MaxBatch = 256;

    readonly ConcurrentQueue<IExecutorWork> _queue = new();
    readonly Action _afterBatch;
    readonly Action<Exception> _onFault;

    // 1 mientras hay un drenaje programado o en curso.
    int _scheduled;

    public SerialExecutor(Action afterBatch, Action<Exception> onFault)
    {
        ArgumentNullException.ThrowIfNull(afterBatch);
        ArgumentNullException.ThrowIfNull(onFault);
        _afterBatch = afterBatch;
        _onFault = onFault;
    }

    public void Post(IExecutorWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _queue.Enqueue(work);
        if (Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        for (int i = 0; i < MaxBatch && _queue.TryDequeue(out IExecutorWork? work); i++)
        {
            try
            {
                work.Run();
            }
            catch (Exception ex)
            {
                _onFault(ex);
            }
        }

        try
        {
            _afterBatch();
        }
        catch (Exception ex)
        {
            _onFault(ex);
        }

        // Exchange es barrera completa: un Post que encolo tras el ultimo TryDequeue o ve 0 y reprograma, o su elemento se ve aqui.
        Interlocked.Exchange(ref _scheduled, 0);
        if (!_queue.IsEmpty && Interlocked.CompareExchange(ref _scheduled, 1, 0) == 0)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }
}
