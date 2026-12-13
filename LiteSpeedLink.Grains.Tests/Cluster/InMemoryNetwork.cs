using SourceCrafter.LiteSpeedLink.Grains.Cluster;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Red en memoria para tests de cluster: entrega asincrona en el thread pool (cada trama se copia al enviar). Cortes, aislamiento y
/// <see cref="DropRate"/> pierden tramas en silencio; un host muerto hace fallar los envios desde y hacia el.
/// </summary>
public sealed class InMemoryNetwork
{
    readonly object _lock = new();
    readonly Dictionary<int, Endpoint> _endpoints = new();
    readonly HashSet<(int From, int To)> _cuts = new();
    readonly HashSet<int> _isolated = new();
    readonly HashSet<int> _killed = new();
    double _dropRate;

    public double DropRate
    {
        get => Volatile.Read(ref _dropRate);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 0d);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1d);
            Volatile.Write(ref _dropRate, value);
        }
    }

    // Mensajes tardios: copia de cada trama enviada (origen, destino, trama), entregable despues con Inject.
    public Action<int, int, byte[]>? Tap { get; set; }

    public void Inject(int from, int to, byte[] frame)
    {
        Endpoint target;
        lock (_lock) target = _endpoints[to];
        ThreadPool.UnsafeQueueUserWorkItem(new Delivery(this, from, target, frame), preferLocal: false);
    }

    // Un host reiniciado pide de nuevo su transporte: es el mismo punto y su Bind sustituye al receptor anterior.
    public IRaftTransport Transport(int hostIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hostIndex);
        lock (_lock)
        {
            if (!_endpoints.TryGetValue(hostIndex, out Endpoint? endpoint))
            {
                _endpoints.Add(hostIndex, endpoint = new Endpoint(this, hostIndex));
            }

            return endpoint;
        }
    }

    public void Cut(int a, int b, bool oneWay = false)
    {
        lock (_lock)
        {
            _cuts.Add((a, b));
            if (!oneWay)
            {
                _cuts.Add((b, a));
            }
        }
    }

    // Quita cortes y aislamientos; los hosts muertos siguen muertos hasta Revive.
    public void Heal()
    {
        lock (_lock)
        {
            _cuts.Clear();
            _isolated.Clear();
        }
    }

    public void Isolate(int host)
    {
        lock (_lock) _isolated.Add(host);
    }

    public void Kill(int host)
    {
        lock (_lock) _killed.Add(host);
    }

    public void Revive(int host)
    {
        lock (_lock) _killed.Remove(host);
    }

    // null: la trama se pierde. Lanza si alguno de los dos extremos esta muerto o el destino no existe.
    Endpoint? Route(int from, int to)
    {
        Endpoint? target;
        lock (_lock)
        {
            if (_killed.Contains(from) || _killed.Contains(to))
            {
                throw new IOException($"Host {(_killed.Contains(from) ? from : to)} is down.");
            }

            if (!_endpoints.TryGetValue(to, out target))
            {
                throw new IOException($"No endpoint for host {to}.");
            }

            if (_isolated.Contains(from) || _isolated.Contains(to) || _cuts.Contains((from, to)))
            {
                return null;
            }
        }

        double dropRate = DropRate;
        return dropRate > 0 && Random.Shared.NextDouble() < dropRate ? null : target;
    }

    bool IsDown(int from, int to)
    {
        lock (_lock) return _killed.Contains(from) || _killed.Contains(to);
    }

    sealed class Endpoint(InMemoryNetwork network, int index) : IRaftTransport
    {
        volatile Action<int, ReadOnlyMemory<byte>>? _receive;

        public int Index => index;

        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)
        {
            ArgumentNullException.ThrowIfNull(receive);
            if (selfIndex != index)
            {
                throw new ArgumentException($"Transport of host {index} bound as {selfIndex}.", nameof(selfIndex));
            }

            _receive = receive;
        }

        public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            network.Tap?.Invoke(index, toHostIndex, frame.ToArray());
            Endpoint? target = network.Route(index, toHostIndex);
            if (target is not null)
            {
                ThreadPool.UnsafeQueueUserWorkItem(new Delivery(network, index, target, frame.ToArray()), preferLocal: false);
            }

            return ValueTask.CompletedTask;
        }

        public void Receive(int from, byte[] frame) => _receive?.Invoke(from, frame);
    }

    sealed class Delivery(InMemoryNetwork network, int from, Endpoint target, byte[] frame) : IThreadPoolWorkItem
    {
        public void Execute()
        {
            // Un host que murio con la trama en vuelo no la recibe.
            if (network.IsDown(from, target.Index))
            {
                return;
            }

            try
            {
                target.Receive(from, frame);
            }
            catch
            {
                // El receptor no debe tumbar el thread pool; un host real perderia la trama igual.
            }
        }
    }
}
