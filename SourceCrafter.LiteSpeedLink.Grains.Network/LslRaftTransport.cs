using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// <see cref="IRaftTransport"/> sobre <see cref="IGrainsPeer"/>: <see cref="SendAsync"/> solo copia la trama en la cola del par
/// (<see cref="PeerSendQueue"/>) y completa ya, asi el pump nunca espera a la red. La entrada llega por el listener de
/// <see cref="GrainsNode"/>, que fija el remitente por el certificado. Presenta <c>certificate</c> como certificado de cliente y
/// valida a cada par contra <c>clusterCa</c> y su nombre de la topologia.
/// </summary>
public sealed class LslRaftTransport : IRaftTransport, IAsyncDisposable
{
    readonly int _self;
    readonly PeerSendQueue?[] _queues;
    readonly ClusterCredentials _credentials;
    readonly long _cluster;
    readonly int _window;
    Action<int, ReadOnlyMemory<byte>>? _receive;

    public LslRaftTransport(GrainTopology topology, int selfIndex, X509Certificate2 certificate, X509Certificate2 clusterCa,
        int connectTimeoutMs = GrainsOptions.DefaultConnectTimeoutMs, int peerWindow = 1)
        : this(topology, selfIndex, ClusterCredentials.Of(new GrainsOptions { ConnectTimeoutMs = connectTimeoutMs }, certificate, clusterCa, host: true), peerWindow)
    {
    }

    internal LslRaftTransport(GrainTopology topology, int selfIndex, ClusterCredentials credentials, int peerWindow = 1)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentOutOfRangeException.ThrowIfNegative(selfIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(selfIndex, topology.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(peerWindow, 1);
        PeerWire.Ensure();
        _self = selfIndex;
        _credentials = credentials;
        _cluster = (long)topology.Genesis;
        _window = peerWindow;
        _queues = new PeerSendQueue?[topology.Capacity];
        AddHosts(topology);
    }

    /// <summary>P4: abre la cola de cada host de <paramref name="topology"/> que aun no tiene (los anadidos). Las existentes siguen.</summary>
    internal void AddHosts(GrainTopology topology)
    {
        if ((long)topology.Genesis != _cluster) throw new ArgumentException("The topology belongs to another cluster.", nameof(topology));
        lock (_queues)
        {
            for (int i = 0; i < topology.Count; i++)
            {
                if (i == _self || _queues[i] is not null) continue;
                string address = topology.Hosts[i].Address;
                _ = GrainsAddress.Parse(address);
                int peer = i;
                Volatile.Write(ref _queues[i], new PeerSendQueue(() => GrainsPeerLink.Connect(address, _credentials), _cluster, () => PeerLost?.Invoke(peer), _window));
            }
        }
    }

    /// <summary>
    /// La conexion de salida hacia un par (indice de topologia) se perdio (aviso de LSL, haya o no envios en curso): p. ej. el host murio.
    /// Corre en el lector del transporte: no bloquear ni lanzar.
    /// </summary>
    public event Action<int>? PeerLost;

    public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)
    {
        ArgumentNullException.ThrowIfNull(receive);
        if (selfIndex != _self) throw new ArgumentException($"Transport built for host {_self}, bound as {selfIndex}.", nameof(selfIndex));
        if (Interlocked.CompareExchange(ref _receive, receive, null) is not null) throw new InvalidOperationException("Transport already bound.");
    }

    public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        if ((uint)toHostIndex >= (uint)_queues.Length || Volatile.Read(ref _queues[toHostIndex]) is not { } queue)
            throw new ArgumentOutOfRangeException(nameof(toHostIndex));

        queue.Enqueue(frame.Span);
        return default;
    }

    /// <summary>Envios a <paramref name="peer"/>: tramas entregadas, tiradas por cola llena, perdidas en envios fallidos y plazos vencidos.</summary>
    public PeerSendStats Stats(int peer) => (uint)peer < (uint)_queues.Length ? Volatile.Read(ref _queues[peer])?.Stats ?? default : default;

    // Desde el listener, con el remitente ya autenticado y su huella de cluster comprobada.
    internal void Receive(int from, byte[] frame) => Volatile.Read(ref _receive)?.Invoke(from, frame);

    public async ValueTask DisposeAsync()
    {
        PeerSendQueue?[] queues;
        lock (_queues) queues = [.. _queues];
        foreach (PeerSendQueue? queue in queues)
        {
            if (queue is not null) await queue.DisposeAsync().ConfigureAwait(false);
        }
    }
}
