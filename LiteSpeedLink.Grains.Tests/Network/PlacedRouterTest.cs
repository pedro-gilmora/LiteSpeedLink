using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

using FluentAssertions;

using LiteSpeedLink.Tests;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// <see cref="PlacedRouter{TKey, TCodec}"/> contra hosts falsos en 127.0.0.1-3 (sin TLS salvo donde se dice): que hosts se prueban y
/// que llamadas se repiten en otro host ante cada fallo.
/// </summary>
public sealed class PlacedRouterTest
{
    const int Unit = 77;
    const int Partitions = 16;
    const long UserOp = 12345;

    // Solo contra cuelgues: holgado para la suite en paralelo (una llamada sana tarda milisegundos).
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    static ValueTask<long> Call(PlacedRouter<long, LongCodec> router, long key, CancellationToken token = default) =>
        new PlacedCallSite<long, LongCodec>(router, key).GetRawAsync<long, long>(UserOp, key,
            static (writer, k) =>
            {
                BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(8), k);
                writer.Advance(8);
            },
            static span => BinaryPrimitives.ReadInt64LittleEndian(span), token);

    static int[] RanksOf(GrainsOptions options, long key)
    {
        var topology = new GrainTopology(options.Epoch, [.. options.Hosts.Select(h => new GrainHostInfo(h.Address, null))]);
        var ranks = new int[topology.Count];
        Placement.Replicas(topology, Unit, Placement.Partition<long, LongCodec>(key, Partitions), ranks);
        return ranks;
    }

    /// <summary>
    /// El dueno corta su conexion sin llamada en vuelo y despues acepta sin responder nunca: el aviso de LSL lo deja sospechoso antes de la
    /// siguiente llamada, que va directa al siguiente por rango (sin el aviso, iria al dueno y se quedaria esperando).
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ALostConnectionSkipsTheHostBeforeTheNextCall()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);
        var lost = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.HostLost += host => lost.TrySetResult(host);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        peers[ranks[0]].Requests.Should().ContainSingle();

        peers[ranks[0]].Behavior = FakePeer.Mode.Stuck;
        peers[ranks[0]].DropAll();
        (await lost.Task.WaitAsync(Timeout)).Should().Be(ranks[0]);

        int requests = peers[ranks[0]].Requests.Count;
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        // La sonda de reconexion del cliente puede abrir conexion con el dueno (no es una llamada); la llamada no vuelve a el.
        peers[ranks[0]].Requests.Count.Should().Be(requests, "the lost owner is not tried again");
        peers[ranks[1]].Requests.Should().ContainSingle();
    }

    /// <summary>
    /// TLS: el dueno acepta y corta antes del handshake, que falla como IOException (no AuthenticationException): la llamada aun no
    /// salio, asi que va al siguiente por rango. La sonda que abre la conexion solo se envia una vez por conexion.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AFailedTlsHandshakeMovesToTheNextHost()
    {
        await using var peers = new FakePeers(3, Ca);
        GrainsOptions options = peers.Options();
        await using GrainsClient grains = GrainsClient.Create(options, ClientCert, Ca);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        peers[ranks[0]].Behavior = FakePeer.Mode.Reject;
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);

        peers[ranks[0]].Accepted.Should().BeGreaterThan(0);
        peers[ranks[0]].Requests.Should().BeEmpty();
        peers[ranks[1]].Requests.Should().HaveCount(2);
        peers[ranks[1]].Probes.Should().Be(1, "an open connection is not probed again");
    }

    /// <summary>
    /// El dueno responde a la llamada con la trama de cierre (LSL: no procesada; la reintenta en conexiones nuevas y al agotar los
    /// reintentos lanza UnprocessedRequestException): no se ejecuto, asi que va al siguiente por rango.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AnUnprocessedRequestMovesToTheNextHost()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        peers[ranks[0]].Behavior = FakePeer.Mode.CloseFrame;
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);

        peers[ranks[0]].Requests.Should().NotBeEmpty("the owner read the call and closed without processing it");
        peers[ranks[1]].Requests.Should().ContainSingle();
    }

    /// <summary>
    /// Dueno medio abierto (lee la llamada y no responde nunca; el keepalive TCP no lo ve): la llamada vence en PlacedCallTimeoutMs con
    /// TimeoutException (quizas se ejecuto: no se repite) y el dueno queda sospechoso, asi que la siguiente va al siguiente por rango.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AHungOwnerTimesOutAndTheNextCallMovesOn()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        options.PlacedCallTimeoutMs = 300;
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        peers[ranks[0]].Behavior = FakePeer.Mode.Silent;
        Func<Task> call = () => Call(router, key).AsTask().WaitAsync(Timeout);
        (await call.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("did not answer");

        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        peers[ranks[0]].Requests.Should().ContainSingle("a call that may have run is not repeated");
        peers[ranks[1]].Requests.Should().ContainSingle();
    }

    /// <summary>
    /// Dueno congelado (no responde a nada, ni a la sonda; el kernel sigue aceptando, asi que el keepalive TCP no lo ve): con la llamada en
    /// vuelo, tras HostSilenceMs el cliente le envia la sonda; sin respuesta cierra la conexion y lo da por perdido. La llamada falla con
    /// IOException (quizas se ejecuto) mucho antes de PlacedCallTimeoutMs y la siguiente va al siguiente por rango. Una conexion abierta y
    /// ociosa no se sondea.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AHungOwnerIsDroppedAfterItsSilence()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        options.HostSilenceMs = 200;
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        var lost = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.HostLost += host => lost.TrySetResult(host);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        await Task.Delay(1000);
        peers[ranks[0]].Probes.Should().Be(1, "an idle open connection is not probed");
        lost.Task.IsCompleted.Should().BeFalse();

        peers[ranks[0]].Behavior = FakePeer.Mode.Hung;
        var elapsed = Stopwatch.StartNew();
        Func<Task> call = () => Call(router, key).AsTask().WaitAsync(Timeout);
        await call.Should().ThrowAsync<IOException>();
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the silence drops the host long before the 30 s call timeout");
        (await lost.Task.WaitAsync(Timeout)).Should().Be(ranks[0]);

        (await Call(router, key).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        peers[ranks[0]].Requests.Should().HaveCount(2, "the call that may have run is not repeated");
        peers[ranks[1]].Requests.Should().ContainSingle();
    }

    /// <summary>
    /// Una suscripcion abierta y sin eventos mantiene vigilado a su host: tras cada HostSilenceMs sin nada suyo se le envia la sonda. Mientras
    /// la responde sigue vivo; congelado, se cierra la conexion y el host se da por perdido (la suscripcion se reabre en otra replica).
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AnIdleSubscriptionKeepsItsHostWatched()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        options.HostSilenceMs = 200;
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        var lost = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        grains.HostLost += host => lost.TrySetResult(host);
        await using GrainRouter<long, LongCodec> router = grains.Router<long, LongCodec>(Unit, Partitions, 3, new GrainRouterOptions { AttemptTimeoutMs = 60_000 });

        const long key = 1;
        int target = RanksOf(options, key)[0];
        using var stop = new CancellationTokenSource();
        Task subscription = Task.Run(async () =>
        {
            try
            {
                await foreach (StreamItem _ in router.SubscribeAsync(key, 7, null, stop.Token)) { }
            }
            catch (OperationCanceledException)
            {
            }
        });

        Eventually(() => !peers[target].Others.IsEmpty, 10_000);
        await Task.Delay(1000);
        peers[target].Probes.Should().BeGreaterThan(1, "an idle subscription keeps its host watched");
        lost.Task.IsCompleted.Should().BeFalse("a host that answers the probe is alive");

        peers[target].Behavior = FakePeer.Mode.Hung;
        (await lost.Task.WaitAsync(Timeout)).Should().Be(target);
        stop.Cancel();
        await subscription.WaitAsync(Timeout);
    }

    /// <summary>A lo sumo una vez: el dueno lee la llamada y corta sin responder (quizas la ejecuto); la llamada falla y no va a otro host.</summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ACallLostInFlightIsNotRepeated()
    {
        await using var peers = new FakePeers(3);
        GrainsOptions options = peers.Options();
        await using GrainsClient grains = GrainsClient.CreateRaw(options);
        PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);

        const long key = 1;
        int[] ranks = RanksOf(options, key);
        peers[ranks[0]].Behavior = FakePeer.Mode.Drop;
        Func<Task> call = () => Call(router, key).AsTask().WaitAsync(Timeout);
        (await call.Should().ThrowAsync<IOException>()).Which.GetType().Name.Should().NotBe("UnprocessedRequestException");

        peers[ranks[0]].Requests.Should().ContainSingle();
        peers[ranks[1]].Requests.Should().BeEmpty();
        peers[ranks[2]].Requests.Should().BeEmpty();
    }

    static readonly X509Certificate2 Ca = TestCertificates.CreateAuthority("CN=Grains Placed Router CA");
    static readonly X509Certificate2 ClientCert = TestCertificates.CreateClient(Ca, "client", "grains-client");

    /// <summary>
    /// Fija lo copiado a mano del codigo generado: la llamada colocada (escrita a mano: <c>GrainsPeerLink.InvokeOpId</c> y el formato de
    /// MemoryPack de <c>PlacedRequest</c>) llega byte a byte igual que <c>GrainsPeer.InvokeAsync</c> generado con el mismo cuerpo, y viaja
    /// por la conexion del cliente generado (<c>Connection</c> lee su campo <c>__connection</c>): la sonda, que usa el
    /// <c>GrainsPeer</c> generado, y la llamada comparten una sola conexion.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task PlacedCallsMatchTheGeneratedInvokeAndConnection()
    {
        await using var peers = new FakePeers(1, Ca);
        GrainsOptions options = peers.Options();
        await using (GrainsClient grains = GrainsClient.Create(options, ClientCert, Ca))
        {
            PlacedRouter<long, LongCodec> router = grains.Placed<long, LongCodec>(Unit, Partitions);
            (await Call(router, 5).AsTask().WaitAsync(Timeout)).Should().Be(FakePeer.Result);
        }

        peers[0].Accepted.Should().Be(1, "the probe (generated GrainsPeer) and the placed call share the generated connection");
        peers[0].Probes.Should().Be(1);

        // El cuerpo de la llamada colocada: [id de op][clave].
        var body = new byte[sizeof(int) + sizeof(long)];
        BinaryPrimitives.WriteInt32LittleEndian(body, (int)UserOp);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(sizeof(int)), 5);
        await using (var link = new GrainsPeerLink("127.0.0.1", peers[0].Port, ClientCert, TestCertificates.TrustOnly(Ca)))
        {
            // El campo epoch del cable lleva la huella de genesis del cluster (P4).
            long cluster = (long)new GrainTopology(options.Epoch, [.. options.Hosts.Select(h => new GrainHostInfo(h.Address, null))]).Genesis;
            (await link.GrainsPeer.InvokeAsync(cluster, Unit, body).AsTask().WaitAsync(Timeout)).Should().NotBeEmpty();
        }

        byte[][] requests = [.. peers[0].Requests];
        requests.Should().HaveCount(2);
        requests[0].Should().Equal(requests[1], "the hand-written placed request is the generated Invoke request");
    }

    /// <summary>
    /// PG-7: las llamadas y lecturas replicadas tambien escriben el cuerpo en la trama (<c>GrainsPeerLink.InvokeOpId</c> y <c>ReadOpId</c>,
    /// copiados a mano): llegan byte a byte igual que <c>GrainsPeer.InvokeAsync</c> y <c>ReadAsync</c> generados con el mismo cuerpo.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ReplicatedCallsMatchTheGeneratedInvokeAndRead()
    {
        await using var peers = new FakePeers(1, Ca);
        peers[0].Reply = static _ =>
        {
            var reply = new ArrayBufferWriter<byte>();
            GrainWire.WriteResponse(reply, new GrainReply(SourceCrafter.LiteSpeedLink.Replication.CallStatus.Ok, 1, 0, 0, default));
            return reply.WrittenSpan.ToArray();
        };
        GrainsOptions options = peers.Options();
        byte[] args = [0x39, 0x30, 0, 0, 7];
        await using (GrainsClient grains = GrainsClient.Create(options, ClientCert, Ca))
        {
            GrainRouter<long, LongCodec> router = grains.Router<long, LongCodec>(Unit, Partitions, 1, new GrainRouterOptions());
            await router.CallAsync(5, false, args, default).AsTask().WaitAsync(Timeout);
            await Unanswered(token => router.ReadAsync(5, 0, args, token).AsTask(), peers[0], 1);
        }

        const int Head = Framing.OpIdSize + sizeof(long) + sizeof(int) + sizeof(int);
        byte[] call = peers[0].Requests.Single();
        byte[] read = Reads(peers[0]).Single();
        call[^args.Length..].Should().Equal(args);
        read[^args.Length..].Should().Equal(args);
        long cluster = (long)new GrainTopology(options.Epoch, [.. options.Hosts.Select(h => new GrainHostInfo(h.Address, null))]).Genesis;
        await using (var link = new GrainsPeerLink("127.0.0.1", peers[0].Port, ClientCert, TestCertificates.TrustOnly(Ca)))
        {
            await link.GrainsPeer.InvokeAsync(cluster, Unit, call[Head..]).AsTask().WaitAsync(Timeout);
            await Unanswered(token => link.GrainsPeer.ReadAsync(cluster, Unit, read[Head..], token).AsTask(), peers[0], 2);
        }

        peers[0].Requests.ToArray()[1].Should().Equal(call, "the hand-written replicated call is the generated Invoke request");
        Reads(peers[0])[1].Should().Equal(read, "the hand-written replicated read is the generated Read request");
    }

    // Id de LSL de IGrainsPeer.Read (GrainsPeerLink.ReadOpId, interno): el fake no responde las lecturas, quedan en Others.
    const long ReadOpId = -188125015;

    static byte[][] Reads(FakePeer peer) => [.. peer.Others.Where(r => BinaryPrimitives.ReadInt32LittleEndian(r) == (int)ReadOpId)];

    // Lectura sin respuesta: se cancela en cuanto el fake la registra.
    static async Task Unanswered(Func<CancellationToken, Task> read, FakePeer peer, int reads)
    {
        using var cts = new CancellationTokenSource(Timeout);
        Task pending = read(cts.Token);
        Eventually(() => Reads(peer).Length == reads);
        cts.Cancel();
        await pending.ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    // Transporte de Raft del host 0 hacia el par falso 1 (el 0 solo da la direccion propia).
    static LslRaftTransport Transport(FakePeers peers, int window = 1, int connectTimeoutMs = GrainsOptions.DefaultConnectTimeoutMs) => new(
        new GrainTopology(1, [new GrainHostInfo($"{peers[0].Ip}:{peers[0].Port}", null), new GrainHostInfo($"{peers[1].Ip}:{peers[1].Port}", null)]),
        0, ClientCert, Ca, connectTimeoutMs, window);

    // Siempre hay algo en cola hacia el par 1, como con los latidos de Raft.
    static async Task SendFor(LslRaftTransport transport, TimeSpan duration, Func<bool>? until = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration && until?.Invoke() != true)
        {
            await transport.SendAsync(1, new byte[] { 1 }, default);
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// PG-1: con ventana N hay N Deliver en vuelo hacia un par que no los responde (el falso los registra en Others), cada uno con las tramas
    /// llegadas mientras tanto; con la ventana por defecto, uno. Nada vence antes de 2 s (SendTimeoutMs).
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task AWindowKeepsThatManyDeliversInFlight()
    {
        foreach (int window in new[] { 1, 4 })
        {
            await using var peers = new FakePeers(2, Ca);
            // Plazo de connect holgado: en la suite en paralelo un handshake TLS puede pasar de los 250 ms por defecto.
            await using LslRaftTransport transport = Transport(peers, window, connectTimeoutMs: 10_000);

            // Hasta que la ventana se llene (el connect TLS puede tardar en un runner lento) y 300 ms mas con tramas en cola: no se pasa.
            await SendFor(transport, TimeSpan.FromSeconds(10), () => peers[1].Others.Count >= window);
            await SendFor(transport, TimeSpan.FromMilliseconds(300));

            peers[1].Others.Count.Should().Be(window);
            transport.Stats(1).Failed.Should().Be(0);
        }
    }

    /// <summary>
    /// MEM-7: un par que corta cada conexion no se reintenta en caliente: tras cada fallo el siguiente intento espera 100 ms x 2^(fallos-1),
    /// hasta 1 s. En 2 s con tramas siempre en cola, como mucho 6 conexiones (0, 100, 300, 700, 1500 ms); sin la espera, cientos.
    /// </summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ADeadPeerIsRetriedWithBackoff()
    {
        await using var peers = new FakePeers(2, Ca);
        peers[1].Behavior = FakePeer.Mode.Reject;
        await using LslRaftTransport transport = Transport(peers);

        await SendFor(transport, TimeSpan.FromSeconds(2));

        peers[1].Accepted.Should().BeInRange(1, 6);
    }

    /// <summary>Tras un envio entregado la espera vuelve a 100 ms: un par que vuelve y cae otra vez se reintenta enseguida, no tras 1 s.</summary>
    [NetworkTest.LoopbackAliasFact]
    public async Task ASuccessResetsTheBackoff()
    {
        await using var peers = new FakePeers(2, Ca);
        peers[1].Behavior = FakePeer.Mode.Reject;
        await using LslRaftTransport transport = Transport(peers);
        await SendFor(transport, TimeSpan.FromSeconds(2)); // la espera ya llego a 1 s

        peers[1].Behavior = FakePeer.Mode.Ack;
        await SendFor(transport, TimeSpan.FromSeconds(10), () => transport.Stats(1).Sent > 0);
        transport.Stats(1).Sent.Should().BePositive("the peer came back and a Deliver went through");

        peers[1].Behavior = FakePeer.Mode.Reject;
        peers[1].DropAll();
        int before = peers[1].Accepted;
        await SendFor(transport, TimeSpan.FromMilliseconds(900));

        (peers[1].Accepted - before).Should().BeGreaterThanOrEqualTo(2, "after a success the first retries wait 100 and 200 ms, not 1 s");
    }
}

/// <summary>
/// N <see cref="FakePeer"/> en 127.0.0.1..N (la topologia exige una IP por host) y sus opciones de cluster (epoch 1); con
/// <paramref name="ca"/>, TLS con una hoja de esa CA por host.
/// </summary>
internal sealed class FakePeers(int count, X509Certificate2? ca = null) : IAsyncDisposable
{
    readonly FakePeer[] _peers = [.. Enumerable.Range(0, count).Select(i => new FakePeer($"127.0.0.{i + 1}",
        ca is null ? null : TestCertificates.CreateLeaf(ca, $"host-{i}", $"127.0.0.{i + 1}")))];

    public FakePeer this[int index] => _peers[index];

    // Plazo de connect holgado: un handshake TLS con la suite en paralelo puede pasar de los 250 ms por defecto (y pasar al siguiente host).
    public GrainsOptions Options() => new()
    {
        Epoch = 1,
        ConnectTimeoutMs = 10_000,
        Hosts = [.. _peers.Select(p => new GrainsHostEntry { Address = $"{p.Ip}:{p.Port}" })],
    };

    public ValueTask DisposeAsync()
    {
        foreach (FakePeer peer in _peers) _ = peer.DisposeAsync();
        return default;
    }
}

/// <summary>
/// Host falso de <see cref="IGrainsPeer"/> sobre TCP (TLS si tiene certificado; el del cliente no se valida): guarda cada peticion de
/// Invoke (<c>[opId][cuerpo de Invoke]</c>, sin la trama) y responde segun <see cref="Behavior"/> (leido al aceptar en
/// <see cref="Mode.Stuck"/>/<see cref="Mode.Reject"/>, y en cada Invoke). La sonda con que el cliente abre una conexion (Deliver sin
/// tramas) siempre se responde y solo se cuenta (<see cref="Probes"/>).
/// </summary>
internal sealed class FakePeer : IAsyncDisposable
{
    public enum Mode
    {
        /// <summary>Responde <see cref="Reply"/>.</summary>
        Answer,
        /// <summary>Lee la llamada y corta la conexion sin responder (quizas la ejecuto).</summary>
        Drop,
        /// <summary>Responde a la llamada con la trama de cierre (no procesada: el cliente la reintenta en otra conexion).</summary>
        CloseFrame,
        /// <summary>Acepta y no lee nunca.</summary>
        Stuck,
        /// <summary>Acepta y corta al momento (antes de cualquier handshake).</summary>
        Reject,
        /// <summary>Lee la llamada y no responde nunca (medio abierto: proceso colgado; la sonda si se responde).</summary>
        Silent,
        /// <summary>No responde a nada, ni a la sonda (proceso congelado; el kernel sigue aceptando y confirmando).</summary>
        Hung,
        /// <summary>Responde Success a lo que no es Invoke (los Deliver de Raft con tramas, de <see cref="LslRaftTransport"/>).</summary>
        Ack,
    }

    // Id de LSL de IGrainsPeer.Invoke (GrainsPeerLink.InvokeOpId, interno; PlacedCallsMatchTheGeneratedInvokeAndConnection lo fija): solo esas
    // peticiones se responden; las demas (Subscribe, Read) van a Others sin respuesta.
    const long InvokeOpId = -652525487;

    public const long Result = 42;

    readonly TcpListener _listener;
    readonly X509Certificate2? _certificate;
    readonly CancellationTokenSource _stop = new();
    readonly List<TcpClient> _open = [];
    int _accepted;
    int _probes;

    public FakePeer(string ip, X509Certificate2? certificate = null)
    {
        Ip = ip;
        _certificate = certificate;
        _listener = new TcpListener(IPAddress.Parse(ip), 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public string Ip { get; }

    public int Port { get; }

    public volatile Mode Behavior;

    /// <summary>Cuerpo de la respuesta de Invoke (el <c>byte[]</c> que devuelve el host) a partir de la unidad; por defecto Ok colocado con <see cref="Result"/>.</summary>
    public Func<int, byte[]> Reply { get; set; } = static _ =>
    {
        var reply = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(reply.AsSpan(1), Result);
        return reply;
    };

    public ConcurrentQueue<byte[]> Requests { get; } = new();

    /// <summary>Peticiones que no son Invoke ni la sonda (p. ej. Subscribe): se registran y no se responden.</summary>
    public ConcurrentQueue<byte[]> Others { get; } = new();

    public int Accepted => Volatile.Read(ref _accepted);

    public int Probes => Volatile.Read(ref _probes);

    /// <summary>Cierra las conexiones abiertas (como un host que cae).</summary>
    public void DropAll()
    {
        lock (_open)
        {
            foreach (TcpClient client in _open) client.Dispose();
            _open.Clear();
        }
    }

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                if (Behavior == Mode.Reject)
                {
                    client.Client.LingerState = new LingerOption(true, 0);
                    client.Dispose();
                    continue;
                }

                lock (_open) _open.Add(client);
                if (Behavior != Mode.Stuck) _ = ServeAsync(client);
            }
        }
        catch
        {
            // Parada.
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            Stream stream = client.GetStream();
            if (_certificate is not null)
            {
                var ssl = new SslStream(stream);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }, _stop.Token);
                stream = ssl;
            }

            PipeReader reader = PipeReader.Create(stream);
            while (true)
            {
                ReadResult result = await reader.ReadAsync(_stop.Token);
                ReadOnlySequence<byte> buffer = result.Buffer;
                while (Framing.TryReadFrame(ref buffer, out int id, out ReadOnlySequence<byte> content))
                {
                    byte[] request = content.ToArray();
                    if (IsProbe(request))
                    {
                        Interlocked.Increment(ref _probes);
                        if (Behavior != Mode.Hung) await stream.WriteAsync(Frame(id, [(byte)ResponseStatus.Success]));
                        continue;
                    }

                    if (BinaryPrimitives.ReadInt32LittleEndian(request) != (int)InvokeOpId)
                    {
                        if (Behavior == Mode.Ack) await stream.WriteAsync(Frame(id, [(byte)ResponseStatus.Success]));
                        else Others.Enqueue(request);
                        continue;
                    }

                    Requests.Enqueue(request);
                    switch (Behavior)
                    {
                        case Mode.Drop:
                            client.Dispose();
                            return;
                        case Mode.CloseFrame:
                            await stream.WriteAsync(Frame(0, []));
                            break;
                        case Mode.Silent:
                        case Mode.Hung:
                            break;
                        default:
                            await stream.WriteAsync(Response(id, Reply(BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(Framing.OpIdSize + sizeof(long))))));
                            break;
                    }
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
                if (result.IsCompleted) return;
            }
        }
        catch
        {
            // Conexion cerrada.
        }
    }

    // Deliver sin tramas: [opId][epoch][longitud 0 del byte[][]]; el cuerpo de Invoke mide al menos 20 B.
    static bool IsProbe(byte[] request) =>
        request.Length == Framing.OpIdSize + sizeof(long) + sizeof(int) && BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(Framing.OpIdSize + sizeof(long))) == 0;

    // Respuesta Success de LSL con el byte[] de MemoryPack: [longitud, 4 bytes LE][bytes].
    static byte[] Response(int id, byte[] reply)
    {
        var content = new byte[Framing.StatusSize + sizeof(int) + reply.Length];
        content[0] = (byte)ResponseStatus.Success;
        BinaryPrimitives.WriteInt32LittleEndian(content.AsSpan(Framing.StatusSize), reply.Length);
        reply.CopyTo(content.AsSpan(Framing.StatusSize + sizeof(int)));
        return Frame(id, content);
    }

    static byte[] Frame(int id, ReadOnlySpan<byte> content)
    {
        var frame = new byte[Framing.LengthSize(Framing.CorrelationIdSize + content.Length) + Framing.CorrelationIdSize + content.Length];
        content.CopyTo(frame.AsSpan(Framing.WriteFrameHeader(frame, id, content.Length)));
        return frame;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        DropAll();
        _stop.Dispose();
        return default;
    }
}
