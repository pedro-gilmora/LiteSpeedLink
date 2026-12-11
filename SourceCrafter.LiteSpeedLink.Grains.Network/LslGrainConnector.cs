using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Client;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

using Microsoft.Extensions.Logging;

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
    GrainTopology _topology;
    // Por indice de host hasta la capacidad (MaxHosts); null en los que la lista aun no tiene (P4: ApplyTopology los abre).
    readonly GrainsPeerLink?[] _links;
    readonly ClusterCredentials _credentials;
    readonly long _cluster;
    readonly object _topologyGate = new();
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

    // Vigilancia de silencio (GrainsOptions.HostSilenceMs), por host: ultima peticion enviada y ultima respuesta (ms de TickCount64; solo se
    // escriben si cambian, asi que una rafaga no ensucia la linea en cada llamada), suscripciones abiertas, desde cuando tiene algo pendiente
    // (lo fija el barrido; 0 = nada) y sonda de silencio en curso.
    readonly long[] _lastSent, _lastHeard, _busySince;
    readonly int[] _subscriptions, _watching;
    readonly HostMark[] _marks;
    Timer? _watchdog;

    sealed record RouterHooks(Action<int> Lost, Action<int> Reachable, Action<GrainTopology> Topology);

    GrainsClient(GrainTopology topology, ClusterCredentials credentials)
    {
        _topology = topology;
        _credentials = credentials;
        _cluster = (long)topology.Genesis;
        _links = new GrainsPeerLink?[topology.Capacity];
        _suspectUntil = new long[topology.Capacity];
        _open = new bool[topology.Capacity];
        _probing = new int[topology.Capacity];
        _lastSent = new long[topology.Capacity];
        _lastHeard = new long[topology.Capacity];
        _busySince = new long[topology.Capacity];
        _subscriptions = new int[topology.Capacity];
        _watching = new int[topology.Capacity];
        _marks = new HostMark[topology.Capacity];
        for (int i = 0; i < _marks.Length; i++) _marks[i] = new HostMark(this, i);
        OpenLinks(topology);
    }

    void OpenLinks(GrainTopology topology)
    {
        for (int i = 0; i < topology.Count; i++)
        {
            if (_links[i] is null) Volatile.Write(ref _links[i], NewLink(topology, i));
        }
    }

    GrainsPeerLink NewLink(GrainTopology topology, int host)
    {
        GrainsPeerLink link = GrainsPeerLink.Connect(topology.Hosts[host].Address, _credentials);
        link.Connection.ConnectionLost += _ => Lost(host);
        return link;
    }

    /// <summary>
    /// P4: lista de hosts nueva (la misma que los hosts aplican con <see cref="GrainsNode.ApplyTopology"/>). Debe seguir a la vigente; si no,
    /// lanza y nada cambia. Abre los hosts nuevos y los routers recalculan donde buscar cada particion; claves, seqs y lo pendiente de
    /// repetir no cambian. Thread-safe.
    /// </summary>
    public void ApplyTopology(GrainsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        GrainTopology next = options.ToTopology();
        lock (_topologyGate)
        {
            GrainTopology current = _topology;
            if (next.Epoch == current.Epoch && next.Count == current.Count) return;
            next.EnsureFollows(current);
            OpenLinks(next);
            Volatile.Write(ref _topology, next);
            foreach (KeyValuePair<object, RouterHooks> router in _routers) router.Value.Topology(next);
        }
    }

    // Conexion con el host perdida, haya o no llamadas en vuelo (aviso del transporte): las llamadas colocadas siguientes van directas al
    // siguiente por rango (sin gastar el plazo de connect en el host caido) y los routers replicados lo tratan como una perdida.
    void Lost(int host)
    {
        Interlocked.Increment(ref _hostsLost);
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
                    await Link(host).GrainsPeer.DeliverAsync(_cluster, [], attempt.Token).ConfigureAwait(false);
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

    long _hostsLost, _failovers;

    /// <summary>Diagnostico: conexiones con un host perdidas (cada <see cref="HostLost"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long HostsLost => Interlocked.Read(ref _hostsLost);

    /// <summary>Diagnostico: cambios de lider vistos por los routers replicados de este cliente (cada <see cref="GrainRouter{TKey, TCodec}.Failover"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long Failovers => Interlocked.Read(ref _failovers);

    long _rejectedTopologies;

    /// <summary>P4c: listas de <see cref="FollowAsync"/> descartadas por no seguir a la vigente o por no ser validas.</summary>
    public long RejectedTopologies => Interlocked.Read(ref _rejectedTopologies);

    /// <summary>
    /// P4c: aplica cada lista de <paramref name="provider"/> (<see cref="ApplyTopology"/>) hasta <paramref name="token"/>. Una lista que no
    /// sigue a la vigente o no es valida se cuenta en <see cref="RejectedTopologies"/> y no cambia nada; la siguiente se vuelve a probar.
    /// </summary>
    public async Task FollowAsync(IGrainTopologyProvider provider, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        try
        {
            await foreach (GrainsOptions options in provider.WatchAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                try
                {
                    ApplyTopology(options);
                }
                catch (ArgumentException)
                {
                    Interlocked.Increment(ref _rejectedTopologies);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public long Epoch => Volatile.Read(ref _topology).Epoch;

    // Huella de genesis: va en el campo epoch de cada llamada (un host de otro cluster la rechaza).
    internal long ClusterId => _cluster;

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

    internal GrainTopology Topology => Volatile.Read(ref _topology);

    /// <summary>
    /// <paramref name="otherClusterCas"/>: CAs que tambien se aceptan, para rotar la del cluster sin parar (los tres pasos, cada uno con un
    /// reinicio rodante: todos confian en las dos; certificados nuevos de la CA nueva; se quita la vieja).
    /// </summary>
    public static GrainsClient Create(GrainsOptions options, X509Certificate2 certificate, X509Certificate2 clusterCa, ILogger? logger = null,
        IEnumerable<X509Certificate2>? otherClusterCas = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(clusterCa);
        return Create(options, ClusterCredentials.Of(options, certificate, clusterCa, host: false, otherClusterCas), logger);
    }

    /// <summary>Cliente de un cluster sin TLS (<see cref="GrainsSetup.Plaintext"/>: solo redes de confianza).</summary>
    public static GrainsClient CreatePlaintext(GrainsOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options = options.AsPlaintext();
        return Create(options, ClusterCredentials.Of(options, null, null, host: false), logger);
    }

    static GrainsClient Create(GrainsOptions options, ClusterCredentials credentials, ILogger? logger)
    {
        if (options.PlacedCallTimeoutMs < -1)
            throw new ArgumentException($"Grains.PlacedCallTimeoutMs must be -1 (no limit), 0 (no wait) or positive (was {options.PlacedCallTimeoutMs}).");
        if (options.HostSilenceMs < 0) throw new ArgumentException($"Grains.HostSilenceMs must be 0 (off) or positive (was {options.HostSilenceMs}).");
        PeerWire.Ensure();
        var client = new GrainsClient(options.ToTopology(), credentials) { PlacedCallTimeoutMs = options.PlacedCallTimeoutMs, HostSilenceMs = options.HostSilenceMs };
        if (client.HostSilenceMs > 0)
        {
            int period = Math.Max(client.HostSilenceMs / 2, 1);
            client._watchdog = new Timer(static s => ((GrainsClient)s!).Watch(), client, period, period);
        }

        GrainsMetrics.Add(client);
        if (logger is not null)
        {
            client._logger = logger;
            client._logWatch = new Timer(static s => ((GrainsClient)s!).WatchLog(), client, 1000, 1000);
        }

        return client;
    }

    // Logs (solo con logger): conexiones perdidas, cambios de lider y listas rechazadas, sumados por segundo.
    ILogger? _logger;
    Timer? _logWatch;
    int _logging;
    long _wHostsLost, _wFailovers, _wRejectedTopologies;

    void WatchLog()
    {
        if (_logger is not { } log || Interlocked.Exchange(ref _logging, 1) != 0) return;
        try
        {
            if (GrainsLog.Delta(HostsLost, ref _wHostsLost) is > 0 and var lost) GrainsLog.HostsLost(log, lost);
            if (GrainsLog.Delta(Failovers, ref _wFailovers) is > 0 and var failovers) GrainsLog.Failovers(log, failovers);
            if (GrainsLog.Delta(RejectedTopologies, ref _wRejectedTopologies) is > 0 and var lists) GrainsLog.RejectedTopologies(log, lists);
        }
        catch (Exception)
        {
            // Un proveedor de logs que lanza no para el cliente.
        }
        finally
        {
            Volatile.Write(ref _logging, 0);
        }
    }

    /// <summary><see cref="GrainsOptions.PlacedCallTimeoutMs"/> de la creacion.</summary>
    internal int PlacedCallTimeoutMs { get; private init; } = -1;

    /// <summary><see cref="GrainsOptions.HostSilenceMs"/> de la creacion.</summary>
    internal int HostSilenceMs { get; private init; }

    // Por peticion y por respuesta: lectura antes de escribir; TickCount64 avanza cada 1-16 ms, asi que en una rafaga casi nunca se escribe.
    internal void Sent(int host)
    {
        long now = Environment.TickCount64;
        if (Volatile.Read(ref _lastSent[host]) != now) Volatile.Write(ref _lastSent[host], now);
    }

    internal void Heard(int host)
    {
        long now = Environment.TickCount64;
        if (Volatile.Read(ref _lastHeard[host]) != now) Volatile.Write(ref _lastHeard[host], now);
    }

    // Estado de los mapeos del conector (uno por host, sin asignar por llamada).
    internal HostMark Mark(int host) => _marks[host];

    internal void Subscribed(int host, int delta) => Interlocked.Add(ref _subscriptions[host], delta);

    internal sealed class HostMark(GrainsClient client, int host)
    {
        public void Heard() => client.Heard(host);
    }

    // Barrido cada HostSilenceMs / 2: un host con algo pendiente (peticion enviada despues de su ultima respuesta, o suscripciones abiertas)
    // y sin nada suyo desde hace HostSilenceMs recibe la sonda. "Pendiente desde" lo fija el barrido, asi que vence entre 1x y 1,5x.
    // ponytail: una peticion enviada en el mismo milisegundo que la ultima respuesta no cuenta como pendiente hasta el siguiente envio;
    // la cubren los plazos de la llamada (AttemptTimeoutMs, PlacedCallTimeoutMs).
    void Watch()
    {
        if (_closing.IsCancellationRequested) return;
        long now = Environment.TickCount64;
        for (int host = 0; host < _links.Length; host++)
        {
            if (Volatile.Read(ref _links[host]) is null) continue;
            long heard = Volatile.Read(ref _lastHeard[host]);
            if (Volatile.Read(ref _lastSent[host]) <= heard && Volatile.Read(ref _subscriptions[host]) <= 0)
            {
                _busySince[host] = 0;
                continue;
            }

            if (_busySince[host] == 0) _busySince[host] = now;
            if (now - Math.Max(heard, _busySince[host]) < HostSilenceMs || Volatile.Read(ref _probing[host]) != 0
                || Interlocked.Exchange(ref _watching[host], 1) != 0) continue;
            _ = CheckSilentAsync(host);
        }
    }

    // Sonda sin efectos con plazo HostSilenceMs: si responde, el host esta vivo (un handler lento); si no, se cierra su conexion. Un fallo de
    // la propia conexion ya lo avisa el transporte (ConnectionLost).
    async Task CheckSilentAsync(int host)
    {
        try
        {
            GrainsPeerLink link = Link(host);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            attempt.CancelAfter(HostSilenceMs);
            try
            {
                await link.GrainsPeer.DeliverAsync(_cluster, [], attempt.Token).ConfigureAwait(false);
                Heard(host);
                return;
            }
            catch (OperationCanceledException) when (!_closing.IsCancellationRequested)
            {
            }
            catch (Exception)
            {
                return;
            }

            Drop(host, link);
        }
        finally
        {
            Volatile.Write(ref _watching[host], 0);
        }
    }

    // Host en silencio: su conexion se sustituye por una nueva (la siguiente llamada reconecta) y la vieja se libera, lo que falla todo lo
    // pendiente en ella; el host queda perdido como tras un corte (Lost). Liberar la propia conexion no lanza ConnectionLost.
    void Drop(int host, GrainsPeerLink link)
    {
        lock (_topologyGate)
        {
            if (_closing.IsCancellationRequested || !ReferenceEquals(_links[host], link)) return;
            Volatile.Write(ref _links[host], NewLink(_topology, host));
        }

        // Lo pendiente en la conexion vieja falla al liberarla: ya no cuenta para la vigilancia.
        Volatile.Write(ref _lastSent[host], 0);
        Lost(host);
        _ = DisposeQuietlyAsync(link);
    }

    static async Task DisposeQuietlyAsync(GrainsPeerLink link)
    {
        try
        {
            await link.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ya cerrada.
        }
    }

    /// <summary>
    /// Router de una unidad. <paramref name="partitions"/>, <paramref name="replicas"/> y <see cref="GrainRouterOptions.DedupRetentionMs"/>
    /// deben ser los del host (el generador los fija en compilacion a ambos lados). Cada router es un cliente de dedup propio.
    /// </summary>
    public GrainRouter<TKey, TCodec> Router<TKey, TCodec>(int unit, int partitions, int replicas, GrainRouterOptions routerOptions)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
    {
        lock (_topologyGate)
        {
            var router = new GrainRouter<TKey, TCodec>(_topology, unit, partitions, replicas, new LslGrainConnector<TKey, TCodec>(this, unit), routerOptions, NewClientId());
            router.Failover += _ => Interlocked.Increment(ref _failovers);
            _routers.Add(router, new RouterHooks(router.HostLost, router.HostReachable, router.UpdateTopology));
            return router;
        }
    }

    /// <summary>
    /// Router de una unidad colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>): <paramref name="partitions"/> es la del <c>[Grain]</c>
    /// del contrato (el generador la fija en compilacion; el host acepta cualquier clave).
    /// </summary>
    public PlacedRouter<TKey, TCodec> Placed<TKey, TCodec>(int unit, int partitions)
        where TCodec : struct, IKeyCodec<TKey>
        => new(this, unit, partitions);

    internal GrainsPeerLink Link(int host) => Volatile.Read(ref _links[host]) ?? throw new IOException($"Grains host {host} is not in this client's list.");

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

    internal bool IsClosing => _closing.IsCancellationRequested;

    internal void Opened(int host)
    {
        Volatile.Write(ref _open[host], true);
        Heard(host);
    }

    // Lectura antes de escribir: en el camino normal no se ensucia la linea de cache compartida.
    internal void Trust(int host)
    {
        Heard(host);
        if (Volatile.Read(ref _suspectUntil[host]) != 0) Volatile.Write(ref _suspectUntil[host], 0);
    }

    public async ValueTask DisposeAsync()
    {
        // Sin Dispose del CTS: una sonda aun en vuelo puede leer su token (no tiene timer que liberar).
        GrainsMetrics.Remove(this);
        if (_logWatch is not null)
        {
            await _logWatch.DisposeAsync().ConfigureAwait(false);
            WatchLog();
        }

        _closing.Cancel();
        if (_watchdog is not null) await _watchdog.DisposeAsync().ConfigureAwait(false);
        foreach (GrainsPeerLink? link in _links)
        {
            if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
        }
    }

    static ulong NewClientId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }
}

/// <summary>
/// <see cref="IGrainConnector{TKey}"/> sobre <see cref="IGrainsPeer.Invoke"/> y <see cref="IGrainsPeer.Read"/>: cuerpo
/// <c>[prefijo GrainWire][clave][args]</c> (lectura: <c>[clave][args]</c>) escrito directamente en la trama, sin array del cuerpo (como
/// <see cref="PlacedRequest"/>). Una conexion rota o un host que rechaza lanza (perdida del host para el router).
/// </summary>
internal sealed class LslGrainConnector<TKey, TCodec>(GrainsClient client, int unit) : IGrainConnector<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    [ThreadStatic] static ArrayBufferWriter<byte>? t_head;

    // Una excepcion al abrir la llamada sale sincrona; el router la trata igual que una asincrona (perdida del host).
    public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        GrainsPeerLink link = client.Link(hostIndex);
        client.Sent(hostIndex);
        return PooledMap<byte[], GrainReply>.Run(link.Connection.GetRawAsync(GrainsPeerLink.InvokeOpId,
            new Body(this, request.ClientId, request.Seq, request.ClientAck, request.Key, args), WriteCall, ReadReply, token), Reply, client.Mark(hostIndex));
    }

    // La respuesta cuenta como senal de vida del host (vigilancia de silencio de GrainsClient).
    static readonly Func<byte[], object?, GrainReply> Reply = static (response, mark) =>
    {
        ((GrainsClient.HostMark)mark!).Heard();
        return GrainWire.ReadResponse(response);
    };

    // Lo que escribe la llamada o la lectura (args: el array propio del sitio de llamada generado, valido si LSL lo escribe tras conectar o
    // lo reescribe en otra conexion). Va dos veces en las cajas async de LSL (GetRawAsync y su UnaryAsync), que en rafaga no salen del pool:
    // lo minimo, sin epoch ni unidad. El codec de la clave corre dentro de la escritura de la trama (un fallo romperia la conexion), pero no
    // puede fallar aqui: el router ya codifico la misma clave al calcular su particion.
    readonly record struct Body(LslGrainConnector<TKey, TCodec> Connector, ulong ClientId, long Seq, long ClientAck, TKey Key, ReadOnlyMemory<byte> Args);

    static readonly Action<IBufferWriter<byte>, Body> WriteCall = static (writer, body) =>
    {
        ArrayBufferWriter<byte> head = Head();
        GrainWire.WriteRequestPrefix(head, body.ClientId, body.Seq, body.ClientAck);
        TCodec.Write(head, body.Key);
        body.Connector.Write(writer, head.WrittenSpan, body.Args.Span);
    };

    // [clave][id de op][argumentos]: sin prefijo de sesion.
    static readonly Action<IBufferWriter<byte>, Body> WriteRead = static (writer, body) =>
    {
        ArrayBufferWriter<byte> head = Head();
        TCodec.Write(head, body.Key);
        body.Connector.Write(writer, head.WrittenSpan, body.Args.Span);
    };

    void Write(IBufferWriter<byte> writer, ReadOnlySpan<byte> head, ReadOnlySpan<byte> args) => PlacedRequest.WriteBody(writer, client.ClusterId, unit, head, args);

    static ArrayBufferWriter<byte> Head()
    {
        ArrayBufferWriter<byte> head = t_head ??= new ArrayBufferWriter<byte>(64);
        head.ResetWrittenCount();
        return head;
    }

    // byte[] de MemoryPack: [longitud, 4 bytes LE][respuesta de GrainWire], copiada a su array como hacia MemoryPack (el resultado de la
    // respuesta lo referencia; un byte[] tambien mantiene pequenas las cajas async de LSL).
    static readonly RawReader<byte[]> ReadReply = static body =>
    {
        int length = body.Length >= sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(body) : -1;
        if (length < 0 || length > body.Length - sizeof(int)) throw new InvalidDataException("Malformed grain reply.");
        return body.Slice(sizeof(int), length).ToArray();
    };

    public ValueTask<GrainReply> ReadAsync(int hostIndex, TKey key, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        GrainsPeerLink link = client.Link(hostIndex);
        client.Sent(hostIndex);
        return PooledMap<byte[], GrainReply>.Run(link.Connection.GetRawAsync(GrainsPeerLink.ReadOpId, new Body(this, 0, 0, 0, key, args), WriteRead, ReadReply, token),
            Reply, client.Mark(hostIndex));
    }

    // Una suscripcion abierta mantiene vigilado a su host aunque no lleguen eventos; cada elemento cuenta como senal de vida.
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SubscribeAsync(int hostIndex, TKey key, int op, GrainPosition? after,
        long committedSeen, GrainPosition? start, [EnumeratorCancellation] CancellationToken token)
    {
        var body = new ArrayBufferWriter<byte>();
        TCodec.Write(body, key);
        BinaryPrimitives.WriteInt32LittleEndian(body.GetSpan(sizeof(int)), op);
        body.Advance(sizeof(int));
        GrainWire.WriteSubscribeCursor(body, after, committedSeen, start);
        client.Sent(hostIndex);
        client.Subscribed(hostIndex, 1);
        try
        {
            await using var stream = client.Link(hostIndex).GrainsPeer.Subscribe(client.ClusterId, unit, body.WrittenSpan.ToArray(), token).GetAsyncEnumerator(token);
            while (true)
            {
                bool moved;
                try
                {
                    moved = await stream.MoveNextAsync().ConfigureAwait(false);
                }
                catch (StreamBufferOverflowException ex)
                {
                    throw new GrainStreamBufferOverflowException(ex);
                }
                if (!moved) yield break;
                client.Heard(hostIndex);
                yield return stream.Current;
            }
        }
        finally
        {
            client.Subscribed(hostIndex, -1);
        }
    }
}

/// <summary>Adapta los eventos del router al tipo del contrato usando el codec generado.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GrainStreamCallSite
{
    public static GrainStreamCallSite<TKey, TCodec, TEvent> Of<TKey, TCodec, TEvent>(
        GrainRouter<TKey, TCodec> router, TKey key, RawReader<TEvent> read, object connection)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey> => new(router, key, read);

    internal static async IAsyncEnumerable<GrainEvent<TEvent>> SubscribeAsync<TKey, TCodec, TEvent>(
        GrainRouter<TKey, TCodec> router, TKey key, int op, RawReader<TEvent> read,
        [EnumeratorCancellation] CancellationToken token)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
    {
        await foreach (StreamItem item in router.SubscribeAsync(key, op, null, token).ConfigureAwait(false))
            yield return new GrainEvent<TEvent>(item.Position, item.Kind == StreamItemKind.Rewind ? default! : read(item.Data.Span),
                item.Kind == StreamItemKind.Rewind);
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct GrainStreamCallSite<TKey, TCodec, TEvent>(
    GrainRouter<TKey, TCodec> router, TKey key, RawReader<TEvent> read)
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    public IAsyncEnumerable<GrainEvent<TEvent>> EnumerateAsync<TInput, TOutput>(long op, TInput input, CancellationToken token = default) =>
        GrainStreamCallSite.SubscribeAsync(router, key, checked((int)op), read, token);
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
