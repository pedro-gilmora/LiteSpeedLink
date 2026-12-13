namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Bytes de cuerpos en curso de una conexion (como la ventana de conexion de HTTP/2): al pasar del presupuesto se deja de leer la conexion
/// (back-pressure TCP) hasta que terminen peticiones. Con la conexion vacia se admite siempre la siguiente, mayor o no: sin interbloqueo
/// con mensajes mayores que el presupuesto. Reservan a la vez varios lectores (los streams de una conexion QUIC); la liberacion llega de los handlers.
/// </summary>
/// <remarks>
/// Las esperas entran en orden de llegada: con alguna en cola nadie se adelanta (tampoco quien si cabria), y cada liberacion admite desde la
/// cabeza mientras quepa. Asi una reserva grande (hasta el presupuesto entero, que solo cabe con la conexion vacia) entra en cuanto terminan
/// los handlers que ya tenian bytes: los que retienen presupuesto son handlers o cuerpos ya admitidos, que avanzan sin esperar presupuesto.
/// </remarks>
internal sealed class ByteBudget(long limit)
{
    // Bytes en uso (bits bajos) y esperas en cola (bits altos) en una sola palabra: el camino rapido ve en la misma lectura si cabe y si hay cola.
    // ponytail: 2^23 esperas a la vez (el bit de signo es el 63; una por lector: streams de una conexion) y 2^40 bytes en uso.
    private const int WaiterShift = 40;
    private const long OneWaiter = 1L << WaiterShift, UsedMask = OneWaiter - 1;
    private long _state;
    // Cola de esperas; se crea con la primera espera (antes de contarla en la palabra) y solo se toca bajo su propio candado.
    private LinkedList<Waiter>? _queue;

    /// <summary>Camino rapido sin esperar ni asignar: una operacion atomica por peticion aqui y otra en <see cref="Release"/>.</summary>
    public ValueTask EnterAsync(int bytes, CancellationToken token)
    {
        long state = Volatile.Read(ref _state);

        while (state < OneWaiter && Fits(state, bytes))
        {
            long seen = Interlocked.CompareExchange(ref _state, state + bytes, state);
            if (seen == state) return default;
            state = seen;
        }

        return WaitAsync(bytes, token);
    }

    public void Release(int bytes)
    {
        if (Interlocked.Add(ref _state, -bytes) >= OneWaiter)
            lock (_queue!) AdmitLocked();
    }

    private bool Fits(long state, int bytes)
    {
        long used = state & UsedMask;
        return used == 0 || used + bytes <= limit;
    }

    private ValueTask WaitAsync(int bytes, CancellationToken token)
    {
        Waiter waiter;
        var queue = _queue ?? Interlocked.CompareExchange(ref _queue, [], null) ?? _queue!;

        lock (queue)
        {
            // Bajo el candado: o entra (sin cola y cabe) o se pone en cola y cuenta en la palabra en la misma operacion. Una liberacion que ya
            // vio esta espera en la palabra toma el candado despues y la encuentra en la cola: ningun despertar se pierde.
            long state = Volatile.Read(ref _state);

            while (true)
            {
                bool enter = state < OneWaiter && Fits(state, bytes);
                long seen = Interlocked.CompareExchange(ref _state, enter ? state + bytes : state + OneWaiter, state);
                if (seen != state)
                {
                    state = seen;
                    continue;
                }

                if (enter) return default;
                break;
            }

            waiter = new Waiter(this, bytes);
            waiter.Node = queue.AddLast(waiter);
        }

        return waiter.WaitAsync(token);
    }

    /// <summary>Admite desde la cabeza mientras quepa; la reserva pasa a la espera (que ya no compite al despertar).</summary>
    private void AdmitLocked()
    {
        while (_queue!.First is { } node)
        {
            var waiter = node.Value;
            long state = Volatile.Read(ref _state);

            while (true)
            {
                if (!Fits(state, waiter.Bytes)) return;

                long seen = Interlocked.CompareExchange(ref _state, state + waiter.Bytes - OneWaiter, state);
                if (seen == state) break;
                state = seen;
            }

            _queue.RemoveFirst();
            waiter.Admitted.TrySetResult();
        }
    }

    private sealed class Waiter(ByteBudget budget, int bytes)
    {
        public readonly int Bytes = bytes;
        public readonly TaskCompletionSource Admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Waiter>? Node;

        public async ValueTask WaitAsync(CancellationToken token)
        {
            await using var registration = token.UnsafeRegister(static (state, cancelled) => ((Waiter)state!).Cancel(cancelled), this);
            await Admitted.Task.ConfigureAwait(false);
        }

        // Cancelada antes de ser admitida: sale de la cola sin retener nada y la siguiente puede entrar. Admitida antes: la reserva es suya.
        private void Cancel(CancellationToken cancelled)
        {
            lock (budget._queue!)
            {
                if (Node?.List is null || !Admitted.TrySetCanceled(cancelled)) return;

                budget._queue!.Remove(Node);
                Interlocked.Add(ref budget._state, -OneWaiter);
                budget.AdmitLocked();
            }
        }
    }
}
