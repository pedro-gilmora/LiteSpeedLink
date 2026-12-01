using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Client;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Cliente de grains del cluster: una conexion <see cref="IGrainsPeer"/> por host de la topologia, compartida por todos sus routers
/// (replicados y colocados; TLS mutuo con <c>certificate</c>; cada host se valida contra <c>clusterCa</c> y su nombre en la topologia).
/// Los routers se liberan antes que el cliente.
/// <para>
/// Contrato de <see cref="GrainRouter{TKey, TCodec}.CallAsync"/>: <c>args</c> = <c>[id de op, 4 bytes LE][argumentos]</c>, en un buffer nuevo por
/// llamada (el router lo guarda sin copiar hasta confirmarlo).
/// </para>
/// </summary>
public sealed class GrainsClient : IAsyncDisposable
{
    readonly GrainTopology _topology;
    readonly GrainsPeerLink[] _links;
    // Llamadas colocadas: fin de la sospecha de cada host (0 = no sospechoso), compartido por todos sus routers.
    readonly long[] _suspectUntil;
    // Llamadas colocadas: conexion con el host abierta por una sonda y no perdida desde entonces (ver PlacedRouter).
    readonly bool[] _open;
    // Routers replicados de este cliente, con clave debil: uno liberado y sin referencias sale solo de la tabla.
    readonly ConditionalWeakTable<object, RouterHooks> _routers = new();
    // Sondas de reconexion en curso (1 = una por host) y su cancelacion al liberar el cliente.
    readonly int[] _probing;
    readonly CancellationTokenSource _closing = new();
    int _suspectMs = 2000;

    sealed record RouterHooks(Action<int> Lost, Action<int> Reachable);

    GrainsClient(GrainTopology topology, GrainsPeerLink[] links)
    {
        _topology = topology;
        _links = links;
        _suspectUntil = new long[links.Length];
        _open = new bool[links.Length];
        _probing = new int[links.Length];
        for (int i = 0; i < links.Length; i++)
        {
            int host = i;
            links[i].Connection.ConnectionLost += _ => Lost(host);
        }
    }

    // Conexion con el host perdida, haya o no llamadas en vuelo (aviso del transporte): las llamadas colocadas siguientes van directas al
    // siguiente por rango (sin gastar el plazo de connect en el host caido) y los routers replicados lo tratan como una perdida.
    void Lost(int host)
    {
        Volatile.Write(ref _open[host], false);
        Suspect(host);
        foreach (KeyValuePair<object, RouterHooks> router in _routers) router.Value.Lost(host);
        HostLost?.Invoke(host);
        if (Interlocked.Exchange(ref _probing[host], 1) == 0) _ = ProbeAsync(host);
    }

    // Tras una perdida, reabre la conexion con una sonda sin efectos (Deliver sin tramas) cada ProbeIntervalMs durante SuspectMs. Si responde,
    // el host esta vivo (p. ej. volvio de un reinicio rodante): los routers replicados dejan de sospechar de el ya (sus llamadas siguen
    // protegidas por los estados de Raft y el plazo del intento). Si no, sigue sospechoso, que es lo que evita seguir pistas viejas hacia un
    // host caido. Las llamadas colocadas solo confian en una respuesta real (Trust). Nada de esto toca el camino de una llamada.
    async Task ProbeAsync(int host)
    {
        const int ProbeIntervalMs = 100;
        try
        {
            long until = Environment.TickCount64 + SuspectMs;
            while (!_closing.IsCancellationRequested && Environment.TickCount64 < until)
            {
                // Cada intento acotado por lo que queda de ventana: un host que acepta y no responde no retiene la sonda.
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
                attempt.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, until - Environment.TickCount64)));
                try
                {
                    await _links[host].GrainsPeer.DeliverAsync(_topology.Epoch, [], attempt.Token).ConfigureAwait(false);
                    Opened(host);
                    foreach (KeyValuePair<object, RouterHooks> router in _routers) router.Value.Reachable(host);
                    return;
                }
                catch (Exception) when (!_closing.IsCancellationRequested)
                {
                }

                await Task.Delay(ProbeIntervalMs, _closing.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Volatile.Write(ref _probing[host], 0);
        }
    }

    /// <summary>
    /// Diagnostico: la conexion con un host (indice de topologia) se perdio, haya o no llamadas en vuelo; ya esta sospechoso. Corre en el
    /// lector del transporte: no bloquear ni lanzar.
    /// </summary>
    public event Action<int>? HostLost;

    public long Epoch => _topology.Epoch;

    /// <summary>
    /// Llamadas colocadas (<c>[GrainCluster]</c>): tras un fallo de conexion el host no se elige este tiempo (o hasta que responda); al
    /// vencer, una sola llamada lo vuelve a probar. Por defecto 2000 ms, como <see cref="GrainRouterOptions.SuspectMs"/>.
    /// </summary>
    public int SuspectMs
    {
        get => Volatile.Read(ref _suspectMs);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Volatile.Write(ref _suspectMs, value);
        }
    }

    internal GrainTopology Topology => _topology;

    public static GrainsClient Create(GrainsOptions options, X509Certificate2 certificate, X509Certificate2 clusterCa)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(clusterCa);
        return Create(options, ClusterCredentials.Of(options, certificate, clusterCa, host: false));
    }

    /// <summary>Cliente de un cluster sin TLS (<see cref="GrainsSetup.Plaintext"/>: solo redes de confianza).</summary>
    public static GrainsClient CreatePlaintext(GrainsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options = options.AsPlaintext();
        return Create(options, ClusterCredentials.Of(options, null, null, host: false));
    }

    static GrainsClient Create(GrainsOptions options, ClusterCredentials credentials)
    {
        PeerWire.Ensure();
        GrainTopology topology = options.ToTopology();
        var links = new GrainsPeerLink[topology.Count];
        for (int i = 0; i < links.Length; i++) links[i] = GrainsPeerLink.Connect(topology.Hosts[i].Address, credentials);

        return new GrainsClient(topology, links);
    }

    /// <summary>
    /// Router de una unidad. <paramref name="partitions"/>, <paramref name="replicas"/> y <see cref="GrainRouterOptions.DedupRetentionMs"/>
    /// deben ser los del host (el generador los fija en compilacion a ambos lados). Cada router es un cliente de dedup propio.
    /// </summary>
    public GrainRouter<TKey, TCodec> Router<TKey, TCodec>(int unit, int partitions, int replicas, GrainRouterOptions routerOptions)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
    {
        var router = new GrainRouter<TKey, TCodec>(_topology, unit, partitions, replicas, new LslGrainConnector<TKey, TCodec>(this, unit), routerOptions, NewClientId());
        _routers.Add(router, new RouterHooks(router.HostLost, router.HostReachable));
        return router;
    }

    /// <summary>
    /// Router de una unidad colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>): <paramref name="partitions"/> es la del <c>[Grain]</c>
    /// del contrato (el generador la fija en compilacion; el host acepta cualquier clave).
    /// </summary>
    public PlacedRouter<TKey, TCodec> Placed<TKey, TCodec>(int unit, int partitions)
        where TCodec : struct, IKeyCodec<TKey>
        => new(this, unit, partitions);

    internal GrainsPeerLink Link(int host) => _links[host];

    // Primer host por rango no sospechoso. Vencida la sospecha de uno, la llamada que gana el CAS lo prueba (la ventana se renueva para
    // las demas, que siguen en el siguiente) y su respuesta la limpia. Todos sospechosos: el dueno.
    internal int Target(int[] ranks)
    {
        long now = Environment.TickCount64;
        foreach (int host in ranks)
        {
            long until = Volatile.Read(ref _suspectUntil[host]);
            if (until == 0) return host;
            if (now >= until && Interlocked.CompareExchange(ref _suspectUntil[host], now + SuspectMs, until) == until) return host;
        }

        return ranks[0];
    }

    // Tras un fallo al conectar: si queda algun host por probar (sin sospecha o con la sospecha vencida); si no, la llamada falla ya.
    internal bool AnyAvailable(int[] ranks)
    {
        long now = Environment.TickCount64;
        foreach (int host in ranks)
        {
            long until = Volatile.Read(ref _suspectUntil[host]);
            if (until == 0 || now >= until) return true;
        }

        return false;
    }

    internal void Suspect(int host) => Volatile.Write(ref _suspectUntil[host], Math.Max(1, Environment.TickCount64 + SuspectMs));

    // Conservador ante carreras: un aviso de perdida tardio solo cuesta otra sonda, y una conexion cerrada sin aviso (trama de cierre
    // del host) deja la marca puesta, asi que un fallo al reconectar dentro de la llamada cuenta como quizas ejecutada (falla).
    internal bool IsOpen(int host) => Volatile.Read(ref _open[host]);

    internal void Opened(int host) => Volatile.Write(ref _open[host], true);

    // Lectura antes de escribir: en el camino normal no se ensucia la linea de cache compartida.
    internal void Trust(int host)
    {
        if (Volatile.Read(ref _suspectUntil[host]) != 0) Volatile.Write(ref _suspectUntil[host], 0);
    }

    public async ValueTask DisposeAsync()
    {
        // Sin Dispose del CTS: una sonda aun en vuelo puede leer su token (no tiene timer que liberar).
        _closing.Cancel();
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

    // Una excepcion al abrir la llamada sale sincrona; el router la trata igual que una asincrona (perdida del host).
    public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token) =>
        PooledMap<byte[], GrainReply>.Run(
            client.Link(hostIndex).GrainsPeer.InvokeAsync(client.Epoch, unit, Body(request, args.Span), token), static (response, _) => GrainWire.ReadResponse(response));

    static byte[] Body(in CallRequest<TKey> request, ReadOnlySpan<byte> args)
    {
        ArrayBufferWriter<byte> head = t_head ??= new ArrayBufferWriter<byte>(64);
        head.ResetWrittenCount();
        GrainWire.WriteRequestPrefix(head, request.ClientId, request.Seq, request.ClientAck);
        TCodec.Write(head, request.Key);
        return Concat(head, args);
    }

    public ValueTask<GrainReply> ReadAsync(int hostIndex, TKey key, ReadOnlyMemory<byte> args, CancellationToken token) =>
        PooledMap<byte[], GrainReply>.Run(
            client.Link(hostIndex).GrainsPeer.ReadAsync(client.Epoch, unit, ReadBody(key, args.Span), token), static (response, _) => GrainWire.ReadResponse(response));

    // [clave][id de op][argumentos]: sin prefijo de sesion.
    static byte[] ReadBody(TKey key, ReadOnlySpan<byte> args)
    {
        ArrayBufferWriter<byte> head = t_head ??= new ArrayBufferWriter<byte>(64);
        head.ResetWrittenCount();
        TCodec.Write(head, key);
        return Concat(head, args);
    }

    static byte[] Concat(ArrayBufferWriter<byte> head, ReadOnlySpan<byte> args)
    {
        var body = new byte[head.WrittenCount + args.Length];
        head.WrittenSpan.CopyTo(body);
        args.CopyTo(body.AsSpan(head.WrittenCount));
        return body;
    }
}

/// <summary>
/// La "conexion" de una operacion replicada en el cliente generado: misma forma que <c>GetRaw(Async)</c> de LSL, asi que el cliente usa
/// sus propios escritor y lector de la operacion. Los args van a un buffer nuevo por llamada (<c>[id de op, 4 bytes LE][argumentos]</c>),
/// que el router guarda hasta confirmarlo; la llamada va al lider de la particion de la clave.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct GrainCallSite<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    readonly GrainRouter<TKey, TCodec> _router;
    readonly TKey _key;
    readonly bool _durable;
    // >= 0: lectura [ReadOnly] con esa antiguedad maxima; -1: llamada (input o [Durable]).
    readonly int _read;

    public GrainCallSite(GrainRouter<TKey, TCodec> router, TKey key, bool durable)
    {
        _router = router;
        _key = key;
        _durable = durable;
        _read = -1;
    }

    public GrainCallSite(GrainRouter<TKey, TCodec> router, TKey key, int maxStalenessMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxStalenessMs);
        _router = router;
        _key = key;
        _read = maxStalenessMs;
    }

    /// <summary>
    /// <paramref name="id"/> es el id de operacion de LSL (FNV-1a de la firma, 32 bits): viaja y el host despacha por el, asi que anadir o
    /// renombrar operaciones nunca hace que un cliente viejo ejecute otra.
    /// </summary>
    public ValueTask<TOut> GetRawAsync<TState, TOut>(long id, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default)
    {
        // Escritor reutilizado por hilo y args en un array de tamano exacto (el router lo guarda hasta confirmarlo).
        ArrayBufferWriter<byte> args = t_args ??= new ArrayBufferWriter<byte>(256);
        args.ResetWrittenCount();
        BinaryPrimitives.WriteInt32LittleEndian(args.GetSpan(sizeof(int)), checked((int)id));
        args.Advance(sizeof(int));
        write(args, state);
        byte[] owned = args.WrittenSpan.ToArray();
        // Un argumento grande no deja su buffer retenido en el hilo.
        if (args.Capacity > 64 * 1024) t_args = null;
        return ReadAsync(_read >= 0 ? _router.ReadAsync(_key, _read, owned, token) : _router.CallAsync(_key, _durable, owned, token), read);
    }

    [ThreadStatic] static ArrayBufferWriter<byte>? t_args;

    /// <summary>Variante sincrona de los contratos sincronos: bloquea, como <c>GetRaw</c> de LSL sobre una conexion async.</summary>
    public TOut GetRaw<TState, TOut>(long id, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default)
    {
        ValueTask<TOut> pending = GetRawAsync(id, state, write, read, token);
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }

    static ValueTask<TOut> ReadAsync<TOut>(ValueTask<ReadOnlyMemory<byte>> call, RawReader<TOut> read) =>
        PooledMap<ReadOnlyMemory<byte>, TOut>.Run(call, static (result, reader) => ((RawReader<TOut>)reader!)(result.Span), read);
}

[EditorBrowsable(EditorBrowsableState.Never)]
public static class GrainCallSite
{
    /// <summary>
    /// <paramref name="connection"/> es la conexion LSL de la unidad y no se usa: se pasa para que la clase cliente generada, cuyas
    /// operaciones van todas al cluster, lea su parametro de constructor (sin CS9113 en codigo generado).
    /// </summary>
    public static GrainCallSite<TKey, TCodec> Of<TKey, TCodec, TConnection>(GrainRouter<TKey, TCodec> router, TKey key, bool durable, TConnection connection)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        => new(router, key, durable);

    /// <summary>Lectura <c>[ReadOnly(MaxStalenessMs)]</c>: como <see cref="Of"/>, por la ruta de lectura del router.</summary>
    public static GrainCallSite<TKey, TCodec> OfRead<TKey, TCodec, TConnection>(GrainRouter<TKey, TCodec> router, TKey key, int maxStalenessMs, TConnection connection)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        => new(router, key, maxStalenessMs);
}
