using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Cliente de grains replicados: una conexion <see cref="IGrainsPeer"/> por host de la topologia, compartida por todos sus routers
/// (TLS mutuo con <c>certificate</c>; cada host se valida contra <c>clusterCa</c> y su nombre en la topologia). Los routers se
/// liberan antes que el cliente.
/// <para>
/// Contrato de <see cref="GrainRouter{TKey, TCodec}.CallAsync"/>: <c>args</c> = <c>[op varint][argumentos]</c>, en un buffer nuevo por
/// llamada (el router lo guarda sin copiar hasta confirmarlo).
/// </para>
/// </summary>
public sealed class GrainsClient : IAsyncDisposable
{
    readonly GrainTopology _topology;
    readonly GrainsPeerLink[] _links;

    GrainsClient(GrainTopology topology, GrainsPeerLink[] links)
    {
        _topology = topology;
        _links = links;
    }

    public long Epoch => _topology.Epoch;

    public static GrainsClient Create(GrainsOptions options, X509Certificate2 certificate, X509Certificate2 clusterCa)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(clusterCa);
        if (!certificate.HasPrivateKey) throw new ArgumentException($"The client certificate '{certificate.Subject}' has no private key.", nameof(certificate));

        PeerWire.Ensure();
        GrainTopology topology = options.ToTopology();
        var links = new GrainsPeerLink[topology.Count];
        for (int i = 0; i < links.Length; i++)
        {
            (string host, int port) = GrainsAddress.Parse(topology.Hosts[i].Address);
            links[i] = new GrainsPeerLink(host, port, certificate, ClusterTrust.Policy(clusterCa));
        }

        return new GrainsClient(topology, links);
    }

    /// <summary>
    /// Router de una unidad. <paramref name="partitions"/>, <paramref name="replicas"/> y <see cref="GrainRouterOptions.DedupRetentionMs"/>
    /// deben ser los del host (el generador los fija en compilacion a ambos lados). Cada router es un cliente de dedup propio.
    /// </summary>
    public GrainRouter<TKey, TCodec> Router<TKey, TCodec>(int unit, int partitions, int replicas, GrainRouterOptions routerOptions)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        => new(_topology, unit, partitions, replicas, new LslGrainConnector<TKey, TCodec>(this, unit), routerOptions, NewClientId());

    internal GrainsPeerLink Link(int host) => _links[host];

    public async ValueTask DisposeAsync()
    {
        foreach (GrainsPeerLink link in _links) await link.DisposeAsync().ConfigureAwait(false);
    }

    static ulong NewClientId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }
}

/// <summary>
/// <see cref="IGrainConnector{TKey}"/> sobre <see cref="IGrainsPeer.Invoke"/>: cuerpo <c>[prefijo GrainWire][clave][args]</c> en un
/// array propio (MemoryPack lo copia a la trama). Una conexion rota o un host que rechaza lanza (perdida del host para el router).
/// </summary>
internal sealed class LslGrainConnector<TKey, TCodec>(GrainsClient client, int unit) : IGrainConnector<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    [ThreadStatic] static ArrayBufferWriter<byte>? t_head;

    public async ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        byte[] response = await client.Link(hostIndex).GrainsPeer.InvokeAsync(client.Epoch, unit, Body(request, args.Span), token).ConfigureAwait(false);
        return GrainWire.ReadResponse(response);
    }

    static byte[] Body(in CallRequest<TKey> request, ReadOnlySpan<byte> args)
    {
        ArrayBufferWriter<byte> head = t_head ??= new ArrayBufferWriter<byte>(64);
        head.ResetWrittenCount();
        GrainWire.WriteRequestPrefix(head, request.ClientId, request.Seq, request.ClientAck);
        TCodec.Write(head, request.Key);

        var body = new byte[head.WrittenCount + args.Length];
        head.WrittenSpan.CopyTo(body);
        args.CopyTo(body.AsSpan(head.WrittenCount));
        return body;
    }
}
