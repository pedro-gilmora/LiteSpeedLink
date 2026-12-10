namespace SourceCrafter.LiteSpeedLink;

/// <summary>
/// Bytes de cuerpos en curso de una conexion (como la ventana de conexion de HTTP/2): al pasar del presupuesto se deja de leer la conexion
/// (back-pressure TCP) hasta que terminen peticiones. Con la conexion vacia se admite siempre la siguiente, mayor o no: sin interbloqueo
/// con mensajes mayores que el presupuesto. Reservan a la vez varios lectores (los streams de una conexion QUIC); la liberacion llega de los handlers.
/// </summary>
internal sealed class ByteBudget(long limit)
{
    // Bytes en uso (bits bajos) y esperas registradas (bits altos) en una sola palabra: comprobar que no cabe y registrarse es una operacion
    // atomica, asi cada registro es exactamente una espera y un permiso del semaforo (ni se pierde un despertar ni sobran permisos).
    // ponytail: 2^24 esperas a la vez (una por lector: streams de una conexion) y 2^40 bytes en uso.
    private const int WaiterShift = 40;
    private const long OneWaiter = 1L << WaiterShift, UsedMask = OneWaiter - 1;
    private long _state;
    private SemaphoreSlim? _released;

    /// <summary>Camino rapido sin esperar ni asignar: una operacion atomica por peticion aqui y otra en <see cref="Release"/>.</summary>
    public ValueTask EnterAsync(int bytes, CancellationToken token)
    {
        if (TryEnter(bytes, register: false)) return default;

        return WaitAsync(bytes, token);
    }

    public void Release(int bytes)
    {
        // Con esperas registradas se recogen todas (And) y se despiertan: cada una reintenta y, si aun no cabe, se registra otra vez.
        if (Interlocked.Add(ref _state, -bytes) >= OneWaiter && Interlocked.And(ref _state, UsedMask) >> WaiterShift is var waiters and > 0)
            Volatile.Read(ref _released)!.Release((int)waiters);
    }

    /// <summary>Reserva si cabe (con la conexion vacia, siempre); si no, con <paramref name="register"/> se registra como espera en la misma operacion.</summary>
    private bool TryEnter(int bytes, bool register)
    {
        long state = Volatile.Read(ref _state);

        while (true)
        {
            long used = state & UsedMask;
            bool fits = used == 0 || used + bytes <= limit;
            if (!fits && !register) return false;

            long seen = Interlocked.CompareExchange(ref _state, fits ? state + bytes : state + OneWaiter, state);
            if (seen == state) return fits;
            state = seen;
        }
    }

    private async ValueTask WaitAsync(int bytes, CancellationToken token)
    {
        // Antes de registrarse: la liberacion que vea el registro ya encuentra el semaforo.
        var released = Volatile.Read(ref _released) ?? Interlocked.CompareExchange(ref _released, new SemaphoreSlim(0), null) ?? _released;

        // ponytail: una espera cancelada (solo al parar el servidor) deja su registro, y su permiso despierta en vano a otra espera, que reintenta.
        while (!TryEnter(bytes, register: true))
            await released.WaitAsync(token).ConfigureAwait(false);
    }

    public void Dispose() => _released?.Dispose();
}
