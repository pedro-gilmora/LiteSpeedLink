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
    Action<int, ReadOnlyMemory<byte>>? _receive;

    public LslRaftTransport(GrainTopology topology, int selfIndex, X509Certificate2 certificate, X509Certificate2 clusterCa,
        int connectTimeoutMs = GrainsOptions.DefaultConnectTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(clusterCa);
        ArgumentOutOfRangeException.ThrowIfNegative(selfIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(selfIndex, topology.Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectTimeoutMs);
        PeerWire.Ensure();
        _self = selfIndex;
        _queues = new PeerSendQueue?[topology.Count];
        for (int i = 0; i < _queues.Length; i++)
        {
            if (i == selfIndex) continue;
            (string host, int port) = GrainsAddress.Parse(topology.Hosts[i].Address);
            _queues[i] = new PeerSendQueue(() => GrainsPeerLink.Connect(host, port, certificate, clusterCa, connectTimeoutMs), topology.Epoch);
        }
    }

    public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)
    {
        ArgumentNullException.ThrowIfNull(receive);
        if (selfIndex != _self) throw new ArgumentException($"Transport built for host {_self}, bound as {selfIndex}.", nameof(selfIndex));
        if (Interlocked.CompareExchange(ref _receive, receive, null) is not null) throw new InvalidOperationException("Transport already bound.");
    }

    public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
    {
        if ((uint)toHostIndex >= (uint)_queues.Length || _queues[toHostIndex] is not { } queue)
            throw new ArgumentOutOfRangeException(nameof(toHostIndex));

        queue.Enqueue(frame.Span);
        return default;
    }

    /// <summary>Envios a <paramref name="peer"/>: tramas entregadas, tiradas por cola llena, perdidas en envios fallidos y plazos vencidos.</summary>
    public PeerSendStats Stats(int peer) => _queues[peer]?.Stats ?? default;

    // Desde el listener, con el remitente ya autenticado y el epoch comprobado.
    internal void Receive(int from, byte[] frame) => Volatile.Read(ref _receive)?.Invoke(from, frame);

    public async ValueTask DisposeAsync()
    {
        foreach (PeerSendQueue? queue in _queues)
        {
            if (queue is not null) await queue.DisposeAsync().ConfigureAwait(false);
        }
    }
}
