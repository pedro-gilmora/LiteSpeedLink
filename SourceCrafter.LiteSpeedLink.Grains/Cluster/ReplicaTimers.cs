namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Lo que una replica ofrece a los plazos de su host: Due(deadline) cuando vence el plazo armado con ese valor; false si ya no era el armado.
internal interface IDeadlineTarget
{
    bool Due(long deadline);
}

/// <summary>
/// Plazos de las replicas de un host: una cola de prioridad bajo un cerrojo que el timer del host vacia cada
/// <see cref="GrainsHostOptions.TickIntervalMs"/>. Cada replica arma solo su plazo mas cercano (latido, eleccion o aparcado) y solo cuando
/// adelanta al armado; un plazo que se aleja (eleccion tras un latido) no se re-arma: vence, la replica ve que no hay nada y arma el nuevo.
/// Las entradas superadas por uno anterior se tiran al salir (la replica compara el valor).
/// </summary>
public sealed class ReplicaTimers
{
    readonly PriorityQueue<IDeadlineTarget, long> _queue = new();
    long _fired;

    /// <summary>Diagnostico: replicas despertadas por un plazo vencido.</summary>
    public long Wakeups => Interlocked.Read(ref _fired);

    internal void Schedule(IDeadlineTarget target, long deadline)
    {
        lock (_queue)
        {
            _queue.Enqueue(target, deadline);
        }
    }

    // Desde el timer del host; las entregas van fuera del cerrojo.
    internal void Fire(long now)
    {
        while (true)
        {
            IDeadlineTarget? target;
            long deadline;
            lock (_queue)
            {
                if (!_queue.TryPeek(out target, out deadline) || deadline > now)
                {
                    return;
                }

                _queue.Dequeue();
            }

            if (target.Due(deadline))
            {
                Interlocked.Increment(ref _fired);
            }
        }
    }
}
