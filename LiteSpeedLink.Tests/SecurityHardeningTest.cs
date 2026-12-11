using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;
using Xunit;

namespace LiteSpeedLink.Tests;

/// <summary>Revision de seguridad (rama security/hardening): un test por hallazgo corregido.</summary>
public class SecurityHardeningTest
{
    const string Cert = "global::System.Security.Cryptography.X509Certificates.X509Certificate2";

    static X509Certificate2 OtherCert()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Recargado desde PFX: SChannel no usa claves efimeras como certificado de cliente.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx, ""), "", X509KeyStorageFlags.Exportable);
    }

    static CancellationToken Within(int ms = 5000) => new CancellationTokenSource(ms).Token;

    /// <summary>Pinning por SHA-256 y modos de validacion fijados en compilacion.</summary>
    [Fact]
    public void ValidatorHonorsTheConfiguredCheck()
    {
        using var pinned = Constants.GetDevCert();
        using var other = OtherCert();

        var pinnedOnly = TlsPolicy.Validator(pinned, CertificateCheck.Pinned);
        pinnedOnly(this, pinned, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
        pinnedOnly(this, other, null, SslPolicyErrors.None).Should().BeFalse();

        var chainOrPinned = TlsPolicy.Validator(pinned, CertificateCheck.ChainOrPinned);
        chainOrPinned(this, other, null, SslPolicyErrors.None).Should().BeTrue();
        chainOrPinned(this, other, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse();

        TlsPolicy.Validator(null, CertificateCheck.Chain)(this, pinned, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse();
    }

    /// <summary>Por defecto solo autentica el certificado configurado: una cadena valida de cualquier CA de la maquina (p. ej. publica) no basta.</summary>
    [Fact]
    public void TheDefaultCheckIsPinned()
    {
        using var cert = Constants.GetDevCert();
        using var other = OtherCert();

        default(CertificateCheck).Should().Be(CertificateCheck.Pinned);
        TlsPolicy.ForServer(cert, TlsMode.Mutual, default, System.Security.Authentication.SslProtocols.None)!
            .RemoteCertificateValidationCallback!(this, other, null, SslPolicyErrors.None).Should().BeFalse();
        HostOf(Generate("Tcp", ", Tls = TlsMode.Mutual")).Should().Contain("check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.Pinned");
    }

    /// <summary>
    /// PL-4: las opciones del servidor (que el listener arma una vez y reutiliza en cada conexion) llevan el contexto del certificado ya armado,
    /// con su cadena; con solo ServerCertificate, SslStream lo armaba en cada handshake. Con pin, la cadena del cliente se calcula sin red.
    /// </summary>
    [Fact]
    public void ServerOptionsCarryAPrebuiltCertificateContext()
    {
        using var cert = Constants.GetDevCert();
        var pinned = TlsPolicy.ForServer(cert, TlsMode.Mutual, CertificateCheck.Pinned, TlsPolicy.DefaultProtocols)!;
        var chain = TlsPolicy.ForServer(cert, TlsMode.Mutual, CertificateCheck.Chain, TlsPolicy.DefaultProtocols)!;

        pinned.ServerCertificateContext.Should().NotBeNull("one context per listener, reused by every handshake");
        pinned.ServerCertificateContext!.TargetCertificate.Thumbprint.Should().Be(cert.Thumbprint);
        pinned.CertificateChainPolicy!.DisableCertificateDownloads.Should().BeTrue();
        pinned.CertificateChainPolicy.RevocationMode.Should().Be(X509RevocationMode.NoCheck);
        chain.CertificateChainPolicy.Should().BeNull("chain validation keeps the machine's policy");
    }

    /// <summary>
    /// Check = Chain con una politica de cadena propia: el cliente TCP acepta un host firmado por la CA indicada (con el nombre del SAN), y
    /// sin la politica (almacen de la maquina) o con otra CA lo rechaza. El generador solo ofrece el parametro con validacion por cadena.
    /// </summary>
    [Fact]
    public async Task TcpChainPolicyTrustsOnlyTheGivenAuthority()
    {
        using var authority = TestCertificates.CreateAuthority();
        using var stranger = TestCertificates.CreateAuthority("CN=Other CA");
        using var hostCert = TestCertificates.CreateLeaf(authority, "host", "127.0.0.1");
        using var tcp = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, hostCert, tls: TlsMode.Server);
        var endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)tcp.LocalEndpoint).Port);

        await using (var trusted = endpoint.AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain, chainPolicy: TestCertificates.TrustOnly(authority)))
            (await trusted.GetAsync<int, int>(0, 41, Within())).Should().Be(42);

        foreach (X509ChainPolicy? policy in new[] { null, TestCertificates.TrustOnly(stranger) })
        {
            await using var rejected = endpoint.AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain, chainPolicy: policy);
            var call = async () => await rejected.GetAsync<int, int>(0, 1, Within());
            await call.Should().ThrowAsync<Exception>();
        }

        // Otro nombre que el del SAN: la cadena es buena pero el host no es el esperado.
        await using (var misnamed = new DnsEndPoint("localhost", endpoint.Port).AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain, chainPolicy: TestCertificates.TrustOnly(authority)))
        {
            var call = async () => await misnamed.GetAsync<int, int>(0, 1, Within());
            await call.Should().ThrowAsync<Exception>();
        }

        ClientOf(Generate("Tcp", ", Tls = TlsMode.Mutual, Check = CertificateCheck.Chain"))
            .Should().Contain(Cert + " certificate, global::System.Security.Cryptography.X509Certificates.X509ChainPolicy? chainPolicy = null)")
            .And.Contain("chainPolicy: chainPolicy");
        ClientOf(Generate("Tcp", ", Tls = TlsMode.Mutual")).Should().NotContain("chainPolicy");
    }

    /// <summary>
    /// Tcp negocia TLS 1.3 cuando los dos extremos lo tienen y sigue aceptando un par con solo 1.2 (Windows 10, Server 2019);
    /// <c>minTls: TlsVersion.Tls13</c> (fijado en compilacion por <c>MinTls</c>) deja solo 1.3, en el host y en el cliente.
    /// </summary>
    [Fact]
    public async Task TcpNegotiatesTls13AndPinsItOnRequest()
    {
        using var cert = Constants.GetDevCert();
        using var host = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, cert, tls: TlsMode.Server);
        using var pinnedHost = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, cert, tls: TlsMode.Server, minTls: TlsVersion.Tls13);

        (await HostNegotiates(host, SslProtocols.Tls12 | SslProtocols.Tls13)).Should().Be(SslProtocols.Tls13);
        (await HostNegotiates(host, SslProtocols.Tls12)).Should().Be(SslProtocols.Tls12);
        (await HostNegotiates(pinnedHost, SslProtocols.Tls13)).Should().Be(SslProtocols.Tls13);
        await ((Func<Task>)(() => HostNegotiates(pinnedHost, SslProtocols.Tls12))).Should().ThrowAsync<Exception>();

        (await ClientNegotiates(cert, TlsVersion.Tls12, SslProtocols.Tls12 | SslProtocols.Tls13)).Should().Be(SslProtocols.Tls13);
        (await ClientNegotiates(cert, TlsVersion.Tls12, SslProtocols.Tls12)).Should().Be(SslProtocols.Tls12);
        await ((Func<Task>)(() => ClientNegotiates(cert, TlsVersion.Tls13, SslProtocols.Tls12))).Should().ThrowAsync<Exception>();

        static async Task<SslProtocols> HostNegotiates(TcpListener host, SslProtocols offered)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)host.LocalEndpoint).Port, Within());
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = offered,
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }, Within());
            return ssl.SslProtocol;
        }

        // Host de prueba que solo ofrece offered: devuelve la version que vio; el cliente LSL llama una vez para conectar.
        static async Task<SslProtocols> ClientNegotiates(X509Certificate2 cert, TlsVersion minTls, SslProtocols offered)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var accepted = Task.Run(async () =>
                {
                    using var socket = await listener.AcceptTcpClientAsync(Within());
                    await using var ssl = new SslStream(socket.GetStream());
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, EnabledSslProtocols = offered }, Within());
                    return ssl.SslProtocol;
                });
                await using var client = ((IPEndPoint)listener.LocalEndpoint).AsTcpConnection(cert, TlsMode.Server, minTls: minTls);
                var call = client.GetAsync<int, int>(0, 1, Within(1000)).AsTask();
                var negotiated = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
                await call.ContinueWith(static _ => { }, TaskScheduler.Default);
                return negotiated;
            }
            finally { listener.Stop(); }
        }
    }

    /// <summary><c>MinTls = TlsVersion.Tls13</c> se fija en compilacion (host, cliente y Kestrel); Tls12 (por defecto, tambien explicito) no cambia la salida.</summary>
    [Fact]
    public void MinTls13IsFixedAtCompileTime()
    {
        var pinned = Generate("Tcp", ", Tls = TlsMode.Mutual, MinTls = TlsVersion.Tls13");

        pinned.Errors.Should().BeEmpty();
        HostOf(pinned).Should().Contain("check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.Pinned, minTls: global::SourceCrafter.LiteSpeedLink.TlsVersion.Tls13")
            .And.Contain("IHostedLiteSpeedLink.MinTls => global::SourceCrafter.LiteSpeedLink.TlsVersion.Tls13;");
        ClientOf(pinned).Should().Contain("check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.Pinned, minTls: global::SourceCrafter.LiteSpeedLink.TlsVersion.Tls13");

        foreach (var unpinned in new[] { Generate("Tcp", ", Tls = TlsMode.Mutual"), Generate("Tcp", ", Tls = TlsMode.Mutual, MinTls = TlsVersion.Tls12") })
        {
            unpinned.Errors.Should().BeEmpty();
            HostOf(unpinned).Should().NotContain("TlsVersion");
            ClientOf(unpinned).Should().NotContain("TlsVersion");
        }
    }

    // Lee del socket del host hasta fin de flujo (o reset): true si el cliente cerro su lado antes del plazo.
    static async Task<bool> ClosedByClient(Socket server)
    {
        var buffer = new byte[4096];
        using var deadline = new CancellationTokenSource(5000);
        try
        {
            while (await server.ReceiveAsync(buffer, SocketFlags.None, deadline.Token) > 0) { }
            return true;
        }
        catch (SocketException) { return true; }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// Liberar la conexion a mitad del handshake (host que acepta y nunca responde) cierra el socket que se abria y la llamada falla; las
    /// llamadas posteriores no reconectan.
    /// </summary>
    [Fact]
    public async Task DisposeWhileConnectingClosesTheSocket()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var connection = endpoint.AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain);
            var call = connection.GetAsync<int, int>(0, 1).AsTask();
            using Socket server = await listener.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(5));
            // Llega el ClientHello: el cliente esta dentro del handshake.
            (await server.ReceiveAsync(new byte[4096], SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(5))).Should().BeGreaterThan(0);

            await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            (await ClosedByClient(server)).Should().BeTrue();
            await call.Invoking(c => c).Should().ThrowAsync<Exception>();
            var after = async () => await connection.GetAsync<int, int>(0, 1);
            await after.Should().ThrowAsync<ObjectDisposedException>();
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Connect + handshake con plazo: contra un host que acepta y calla, la llamada lanza TimeoutException y el socket se cierra.</summary>
    [Fact]
    public async Task ConnectToASilentHostTimesOut()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            await using var connection = ((IPEndPoint)listener.LocalEndpoint).AsTcpConnection(tls: TlsMode.Server, check: CertificateCheck.Chain, connectTimeoutMs: 300);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var call = connection.GetAsync<int, int>(0, 1).AsTask();
            using Socket server = await listener.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(5));

            await call.Invoking(c => c).Should().ThrowAsync<TimeoutException>();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
            (await ClosedByClient(server)).Should().BeTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// TCP keepalive (desactivado por defecto) para detectar un par medio abierto (sin RST): el cliente lo pone en el socket de cada
    /// (re)conexion y el servidor en cada conexion aceptada (la llamada pasa con el). Un par medio abierto no se puede simular en loopback
    /// (el SO responde las sondas mientras el socket del par exista): se comprueban las opciones del socket.
    /// </summary>
    [Fact]
    public async Task TcpKeepAliveIsAppliedOnlyWhenSet()
    {
        var keepAlive = new TcpKeepAlive(7, 2, 4);
        using var tcp = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() + 1), () => { }, tls: TlsMode.None, keepAlive: keepAlive);
        var endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)tcp.LocalEndpoint).Port);
        await using var on = new TcpConnection(endpoint, tls: TlsMode.None) { KeepAlive = keepAlive };
        await using var off = new TcpConnection(endpoint, tls: TlsMode.None);

        (await on.GetAsync<int, int>(0, 41, Within())).Should().Be(42);
        (await off.GetAsync<int, int>(0, 41, Within())).Should().Be(42);

        static Socket SocketOf(TcpConnection connection) =>
            ((TcpClient)typeof(TcpConnection).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(connection)!).Client;

        Socket socket = SocketOf(on);
        ((int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!).Should().NotBe(0);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime).Should().Be(7);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval).Should().Be(2);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount).Should().Be(4);
        ((int)SocketOf(off).GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!).Should().Be(0);

        FluentActions.Invoking(() => new TcpKeepAlive(0, 1, 1)).Should().Throw<ArgumentOutOfRangeException>();
    }

    /// <summary>Hallazgo 1: el cliente QUIC aceptaba cualquier certificado; ahora valida el host y el host exige el del cliente.</summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task QuicRejectsAnUnpinnedHostAndAClientWithoutCertificate()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnAsync(1), () => { }, cert);
        var endpoint = new DnsEndPoint("localhost", server.LocalEndPoint.Port);

        using var other = OtherCert();
        await using (var wrongPin = endpoint.AsQuicConnection(other))
        {
            var call = async () => await wrongPin.GetAsync<int>(0, Within());
            await call.Should().ThrowAsync<Exception>();
        }

        await using var withoutClientCert = endpoint.AsQuicConnection(cert, tls: TlsMode.Server);
        var anonymous = async () => await withoutClientCert.GetAsync<int>(0, Within());
        await anonymous.Should().ThrowAsync<Exception>();
    }

    /// <summary>TLS solo del host (fijado en compilacion): el cliente no presenta certificado y valida el pin.</summary>
    [Fact]
    public async Task TcpServerModeAuthenticatesOnlyTheHost()
    {
        var cert = Constants.GetDevCert();
        using var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>() * 2), () => { }, cert, tls: TlsMode.Server, check: CertificateCheck.Pinned);
        var endpoint = new DnsEndPoint("localhost", ((IPEndPoint)server.LocalEndpoint).Port);

        await using (var pinned = endpoint.AsTcpConnection(cert, TlsMode.Server, CertificateCheck.Pinned))
            (await pinned.GetAsync<int, int>(0, 21, Within())).Should().Be(42);

        using var other = OtherCert();
        await using var wrongPin = endpoint.AsTcpConnection(other, TlsMode.Server, CertificateCheck.Pinned);
        var call = async () => await wrongPin.GetAsync<int, int>(0, 1, Within());
        await call.Should().ThrowAsync<Exception>();
    }

    /// <summary>Hallazgo 3: una trama a medias sin bytes nuevos cierra la conexion; una conexion ociosa no.</summary>
    [Fact]
    public async Task APartialFrameTimesOutButAnIdleConnectionDoesNot()
    {
        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(0)), default, partialFrameTimeoutMs: 200);

        await Task.Delay(600);
        serving.IsCompleted.Should().BeFalse();

        var header = new byte[6];
        Framing.WriteLength(header, 100, Framing.LengthSize(100));
        await input.Writer.WriteAsync(header);

        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Plazo de lectura de un stream QUIC: un stream que se queda sin los 4 bytes del opId, o con ellos y parte del cuerpo pero sin FIN, se corta
    /// (antes retenia uno de los 256 huecos de la conexion hasta que el IdleTimeout de 5 min cerraba la conexion).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task AStalledQuicStreamIsCutByTheReadDeadline(int bytes)
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnAsync(1), () => { }, cert, partialFrameTimeoutMs: 300, dataRateGraceMs: 300);
        var endpoint = new DnsEndPoint("localhost", server.LocalEndPoint.Port);

        await using var connection = await System.Net.Quic.QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            RemoteEndPoint = endpoint,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            ClientAuthenticationOptions = TlsPolicy.ForClient(endpoint, cert, TlsMode.Mutual, CertificateCheck.ChainOrPinned,
                System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13, [Constants.protocol])!
        });

        await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        // opId 0 (no es el marcador del canal multiplexado) y sin FIN.
        await stream.WriteAsync(new byte[bytes]);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { await stream.ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (QuicException) { }

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }

    /// <summary>Hallazgo 3: con el limite de conexiones lleno, la siguiente espera en el backlog hasta que se libera una.</summary>
    [Fact]
    public async Task TheConnectionCapQueuesExtraConnections()
    {
        using var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>()), () => { }, maxConnections: 1);
        var endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port);

        var first = new TcpConnection(endpoint);
        (await first.GetAsync<int, int>(0, 1, Within())).Should().Be(1);

        await using var second = new TcpConnection(endpoint);
        var pending = second.GetAsync<int, int>(0, 2, Within(10_000)).AsTask();

        await Task.Delay(500);
        pending.IsCompleted.Should().BeFalse();

        await first.DisposeAsync();
        (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);
    }

    /// <summary>Hallazgo 6: un corrId repetido con su stream vivo se rechaza sin pisar ni filtrar el CTS del primero, que sigue cancelable.</summary>
    [Fact]
    public async Task ADuplicateStreamIdIsRejected()
    {
        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.EnumerateAsync(Forever())), default);

        await input.Writer.WriteAsync(TestFrames.Request(7, 1, []));
        await input.Writer.WriteAsync(TestFrames.Request(7, 1, []));

        var statuses = new List<ResponseStatus>();
        while (!statuses.Contains(ResponseStatus.Failed))
        {
            var result = await output.Reader.ReadAsync(Within());
            var buffer = result.Buffer;

            while (Framing.TryReadFrame(ref buffer, out int corrId, out var content))
            {
                corrId.Should().Be(7);
                statuses.Add(Framing.ReadStatus(content));
            }

            output.Reader.AdvanceTo(buffer.Start, buffer.End);
        }

        // Cancelacion del cliente: si el CTS del primero se hubiera pisado, su productor no pararia y el drenaje colgaria.
        await input.Writer.WriteAsync(TestFrames.Frame(7, []));
        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));

        static async IAsyncEnumerable<int> Forever([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 1;
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    /// <summary>Hallazgo 5: fuera de Windows el socket de Local vive en un directorio 0700; uno existente que no lo sea se rechaza.</summary>
    [Fact]
    public void LocalSocketDirectoryMustBePrivate()
    {
        if (OperatingSystem.IsWindows())
        {
            LocalSocket.GetPath("probe").Should().Be(Path.Combine(Path.GetTempPath(), "probe.lsl"));
            return;
        }

        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var ensure = typeof(LocalSocket).GetMethod("EnsurePrivate", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dir = Path.Combine(Path.GetTempPath(), "lsl-test-" + Guid.NewGuid().ToString("N"));

        try
        {
            ensure.Invoke(null, [dir]);
            File.GetUnixFileMode(dir).Should().Be(Private);

            // Propio con permisos abiertos: el chmod (que solo puede hacer el dueno) lo cierra a 0700.
            File.SetUnixFileMode(dir, Private | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            ensure.Invoke(null, [dir]);
            File.GetUnixFileMode(dir).Should().Be(Private);

            // Un enlace se rechaza antes del chmod (chmod lo seguiria).
            var link = dir + "-link";
            Directory.CreateSymbolicLink(link, dir);
            try
            {
                var viaLink = () => ensure.Invoke(null, [link]);
                viaLink.Should().Throw<TargetInvocationException>().WithInnerException<UnauthorizedAccessException>();
            }
            finally { File.Delete(link); }

            // Sin XDG_RUNTIME_DIR, nunca en el /tmp compartido (alli otro usuario podria crear o cambiar la ruta): el home del usuario.
            if (!Environment.IsPrivilegedProcess && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is not { Length: > 0 })
                LocalSocket.GetPath("probe").Should().Be(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lsl", "probe.lsl"));
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    /// <summary>Revision del diff: una direccion por encima de su limite se corta al aceptar; las demas y la misma al liberar, entran.</summary>
    [Fact]
    public async Task ThePerAddressLimitClosesExtraConnectionsFromTheSameAddress()
    {
        using var server = Server.StartTcpServer(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>()), () => { }, maxConnectionsPerAddress: 1);
        var endpoint = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port);

        var first = new TcpConnection(endpoint);
        (await first.GetAsync<int, int>(0, 1, Within())).Should().Be(1);

        await using (var second = new TcpConnection(endpoint))
        {
            var call = async () => await second.GetAsync<int, int>(0, 2, Within());
            await call.Should().ThrowAsync<Exception>();
        }

        await first.DisposeAsync();
        await Task.Delay(200);

        await using var third = new TcpConnection(endpoint);
        (await third.GetAsync<int, int>(0, 3, Within())).Should().Be(3);
    }

    /// <summary>QUIC con los mismos topes que TCP: con Tls = Server los clientes no se autentican y sin tope podian abrir conexiones sin limite.</summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task QuicHasThePerAddressLimitToo()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnAsync(ctx.Get<int>()), () => { }, cert, maxConnectionsPerAddress: 1);
        var endpoint = new DnsEndPoint("localhost", server.LocalEndPoint.Port);

        var first = endpoint.AsQuicConnection(cert);
        (await first.GetAsync<int, int>(0, 1, Within())).Should().Be(1);

        await using (var second = endpoint.AsQuicConnection(cert))
        {
            var call = async () => await second.GetAsync<int, int>(0, 2, Within());
            await call.Should().ThrowAsync<Exception>();
        }

        await first.DisposeAsync();
        await Task.Delay(300);

        await using var third = endpoint.AsQuicConnection(cert);
        (await third.GetAsync<int, int>(0, 3, Within())).Should().Be(3);
    }

    /// <summary>
    /// S2: presupuesto de bytes y huecos por conexion QUIC, no por stream (antes ~1 GB por conexion: 256 streams x 4 MB, y los dedicados sin
    /// limite). Dos cuerpos de 3 MB por dos streams multiplexados de la misma conexion: el segundo no llega a su handler mientras el primero
    /// ocupa el presupuesto de 4 MB.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public Task QuicMuxStreamsShareOneConnectionBudget() => TwoUploadsShareTheConnectionBudget(SourceCrafter.LiteSpeedLink.Client.QuicConnection.DefaultUnaryStreams);

    /// <summary>S2: un stream dedicado (<c>[DedicatedStream]</c>, un stream por llamada) reserva del mismo presupuesto al recibir su FIN.</summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public Task ADedicatedStreamWaitsForTheConnectionBudget() => TwoUploadsShareTheConnectionBudget(unaryStreams: 0);

    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static async Task TwoUploadsShareTheConnectionBudget(int unaryStreams)
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        await using var server = await Server.StartQuicServerAsync(0, async (op, ctx, _) =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return await ctx.ReturnRawAsync(BitConverter.GetBytes(ctx.Body.Length));
        }, () => { }, cert);
        await using var client = new DnsEndPoint("localhost", server.LocalEndPoint.Port).AsQuicConnection(cert, unaryStreams: unaryStreams);

        var upload = new byte[3 * 1024 * 1024];
        // El pool reparte por turno: dos llamadas seguidas van por dos streams multiplexados distintos (con 0, cada una por su stream).
        var first = Upload();
        var second = Upload();

        for (var waited = System.Diagnostics.Stopwatch.StartNew(); Volatile.Read(ref started) == 0 && waited.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(10);

        await Task.Delay(500);
        Volatile.Read(ref started).Should().Be(1, "the second 3 MB body does not fit in what the first leaves of the 4 MB connection budget");

        gate.SetResult();
        (await first).Should().Be(upload.Length);
        (await second).Should().Be(upload.Length);
        Volatile.Read(ref started).Should().Be(2);

        Task<int> Upload() => client.GetRawAsync(0, upload, static (writer, body) => writer.Write(body),
            static (ReadOnlySpan<byte> raw) => BinaryPrimitives.ReadInt32LittleEndian(raw), Within(20_000)).AsTask();
    }

    /// <summary>
    /// S2: con un presupuesto compartido muchos lectores reservan a la vez. 4 streams multiplexados x 64 ecos de 256 KB, 10 rondas: ninguna
    /// espera se pierde ni un stream se corta por plazo mientras espera su turno.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ManyMuxStreamsShareTheBudgetWithoutStalling()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnRawAsync(ctx.Body), () => { }, cert);
        await using var client = new DnsEndPoint("localhost", server.LocalEndPoint.Port).AsQuicConnection(cert, unaryStreams: 4);

        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        var deadline = Within(30_000);

        for (int round = 0; round < 10; round++)
        {
            var echoes = Enumerable.Range(0, 4 * 64)
                .Select(_ => client.GetRawAsync(0, payload, static (writer, body) => writer.Write(body), (ReadOnlySpan<byte> raw) => raw.SequenceEqual(payload), deadline).AsTask())
                .ToArray();

            (await Task.WhenAll(echoes)).Should().OnlyContain(echoed => echoed);
        }
    }

    /// <summary>
    /// S2 (revision): las peticiones en curso de una conexion QUIC estan acotadas entre todos sus streams multiplexados, cada uno con huecos
    /// propios (compartir un semaforo costaba ~5 % por llamada): cada peticion reserva su parte del presupuesto de la conexion (16 KB mas su
    /// cuerpo). 600 llamadas de un int por 4 streams que esperan: empiezan entre 4 MB / (16 KB + 64) = 255 y 256; al abrir, todas terminan.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.RequiresPreviewFeatures]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task QuicInFlightRequestsAreCappedPerConnectionAcrossMuxStreams()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        await using var server = await Server.StartQuicServerAsync(0, async (op, ctx, _) =>
        {
            Interlocked.Increment(ref started);
            await gate.Task;
            return await ctx.ReturnAsync(ctx.Get<int>());
        }, () => { }, cert);
        await using var client = new DnsEndPoint("localhost", server.LocalEndPoint.Port).AsQuicConnection(cert, unaryStreams: 4);

        var deadline = Within(30_000);
        var calls = Enumerable.Range(0, 600).Select(i => client.GetAsync<int, int>(0, i, deadline).AsTask()).ToArray();

        const int floor = Server.MaxBufferedBytesPerConnection / (Server.MaxBufferedBytesPerConnection / Server.MaxInFlightPerConnection + 64);
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); Volatile.Read(ref started) < floor && waited.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(20);

        await Task.Delay(500);
        Volatile.Read(ref started).Should().BeInRange(floor, Server.MaxInFlightPerConnection, "the connection's in-flight cap holds across its mux streams");

        gate.SetResult();
        (await Task.WhenAll(calls)).Should().Equal(Enumerable.Range(0, 600));
    }

    /// <summary>Revision del diff: goteando bytes por debajo del plazo sin bytes, la trama a medias se corta por ritmo minimo (plazo total).</summary>
    [Fact]
    public async Task ATrickledFrameIsClosedByTheMinimumDataRate()
    {
        var trickled = await TrickleAsync(minDataRate: 1000);
        trickled.Should().BeLessThan(TimeSpan.FromSeconds(1.5));

        // Sin ritmo minimo, el mismo goteo (por debajo del plazo sin bytes) sigue abierto: el plazo total es lo que lo corta.
        var unlimited = await TrickleAsync(minDataRate: 0);
        unlimited.Should().BeGreaterThan(TimeSpan.FromSeconds(1.5));

        // Trama de 300 B: plazo total = 100 ms de gracia + 300 B / 1000 B/s = 400 ms; un byte cada 100 ms (< 1 s sin bytes).
        static async Task<TimeSpan> TrickleAsync(int minDataRate)
        {
            var input = new Pipe();
            var output = new Pipe();
            var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(0)), default,
                partialFrameTimeoutMs: 1000, minDataRate: minDataRate, dataRateGraceMs: 100);

            var header = new byte[Framing.LengthSize(300)];
            Framing.WriteLength(header, 300, header.Length);
            await input.Writer.WriteAsync(header);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!serving.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(100);
                await input.Writer.WriteAsync(new byte[1]);
            }

            var elapsed = sw.Elapsed;
            await input.Writer.CompleteAsync();
            await serving.WaitAsync(TimeSpan.FromSeconds(5));
            return elapsed;
        }
    }

    /// <summary>Un cuerpo anunciado de 4 MB que solo recibe 1 byte por segundo se corta por el ritmo de lo recibido, no por lo anunciado (~4,8 h).</summary>
    [Fact]
    public async Task AnAnnouncedLargeFrameIsCutByTheRateOfWhatArrived()
    {
        const int Body = 4 * 1024 * 1024;
        var frame = TestFrames.Request(7, 1, new byte[Body]);
        // Cabecera completa con la longitud anunciada (corrId y opId incluidos); el cuerpo despues llega de a un byte.
        int head = TestFrames.HeaderSize(Framing.OpIdSize + Body) + Framing.OpIdSize;

        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(0)), default,
            partialFrameTimeoutMs: -1, minDataRate: 240, dataRateGraceMs: 500);

        await input.Writer.WriteAsync(frame.AsMemory(0, head));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!serving.IsCompleted && sw.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(1000);
            await input.Writer.WriteAsync(new byte[1]);
        }

        serving.IsCompleted.Should().BeTrue("el plazo corta la trama con lo recibido, no con 4 MB / 240 B/s");
        await input.Writer.CompleteAsync();
    }

    /// <summary>Una trama que llega a 400 B/s, por encima del ritmo minimo (240 B/s), completa aunque tarde ~10 s.</summary>
    [Fact]
    public async Task AFrameSentJustAboveTheMinimumRateCompletes()
    {
        var body = new byte[4096];
        BinaryPrimitives.WriteInt32LittleEndian(body, 1234);
        var frame = TestFrames.Request(7, 1, body);

        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler((op, ctx, _) => ctx.ReturnAsync(BinaryPrimitives.ReadInt32LittleEndian(ctx.Body.Span))), default,
            minDataRate: 240, dataRateGraceMs: 500);

        // 400 B cada segundo: el plazo total (500 ms + recibidos / 240 B/s) nunca vence mientras el ritmo supere el minimo.
        for (int sent = 0; sent < frame.Length; sent += 400)
        {
            await input.Writer.WriteAsync(frame.AsMemory(sent, Math.Min(400, frame.Length - sent)));
            await Task.Delay(1000);
        }

        byte[]? response = null;
        while (response is null)
        {
            var read = await output.Reader.ReadAsync(Within(10_000));
            var buffer = read.Buffer;
            if (Framing.TryReadFrame(ref buffer, out int corrId, out var content))
            {
                corrId.Should().Be(7);
                response = new byte[content.Length];
                content.CopyTo(response.AsSpan());
            }
            output.Reader.AdvanceTo(buffer.Start, buffer.End);
        }

        response[0].Should().Be((byte)ResponseStatus.Success);
        BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(Framing.StatusSize)).Should().Be(1234);

        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Revision S2: la espera de presupuesto de una trama cuya cabecera llego partida no cuenta contra su ritmo minimo: su plazo cuenta desde
    /// que se admite, como un stream dedicado tras esperar su turno. Antes contaba desde el primer trozo y se cortaba el lector mientras esperaba
    /// a handlers (en QUIC, de otros streams de la conexion). Es el mismo bucle de un stream multiplexado; aqui ocupa el presupuesto otra peticion.
    /// </summary>
    [Fact]
    public async Task ABudgetWaitAfterASplitHeaderDoesNotCountAgainstTheDataRate()
    {
        const int Body = 1024;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new Pipe();
        var output = new Pipe();
        // Presupuesto de un cuerpo: la segunda trama espera a que termine el handler de la primera.
        var serving = Server.ServePipeAsync(input.Reader, output.Writer, new DelegateRequestHandler(async (op, ctx, _) =>
        {
            if (op == 1) await gate.Task;
            return await ctx.ReturnAsync(ctx.Body.Length);
        }), default, minDataRate: 240, dataRateGraceMs: 300, maxBufferedBytes: Body);

        await input.Writer.WriteAsync(TestFrames.Request(1, 1, new byte[Body]));

        // Cabecera de la segunda en dos lecturas: el primer trozo fija el inicio de la trama y el resto la deja esperando presupuesto.
        var second = TestFrames.Request(2, 2, new byte[Body]);
        int head = TestFrames.HeaderSize(Framing.OpIdSize + Body) + Framing.OpIdSize;
        await input.Writer.WriteAsync(second.AsMemory(0, 2));
        await Task.Delay(100);
        await input.Writer.WriteAsync(second.AsMemory(2, head - 2));

        // Espera mucho mayor que gracia + recibidos / ritmo (~300 ms) desde el primer trozo.
        await Task.Delay(1000);
        gate.SetResult();
        await input.Writer.WriteAsync(second.AsMemory(head));

        var answered = new List<int>();
        using var within = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (answered.Count < 2)
        {
            var read = await output.Reader.ReadAsync(within.Token);
            var buffer = read.Buffer;
            while (Framing.TryReadFrame(ref buffer, out int corrId, out _)) answered.Add(corrId);
            output.Reader.AdvanceTo(buffer.Start, buffer.End);
            if (read.IsCompleted) break;
        }

        answered.Should().BeEquivalentTo([1, 2], "the frame was admitted after waiting and then arrived at once");

        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
    }

    const string Source = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public interface IContract : IServiceUnit
        {
            int Echo(int value);
        }

        public sealed class Contract : IContract
        {
            public int Echo(int value) => value;
        }

        [ServiceHost(ServiceConnectionType.TRANSPORT TLS HOST)]
        [ServiceProvider]
        [Singleton<IContract, Contract>]
        public sealed partial class Host;

        [ServiceClient(ServiceConnectionType.TRANSPORT TLS)]
        [ServiceUnit<IContract>]
        [ServiceProvider]
        public sealed partial class Client;
        """;

    static GeneratorHarness.Result Generate(string transport, string tls = "", string? target = "net10.0-windows", string host = "") => GeneratorHarness.Run(
        Source.Replace("TRANSPORT", transport).Replace("TLS", tls).Replace("HOST", host),
        target is null ? null : new Dictionary<string, string> { ["build_property.TargetFramework"] = target });

    static string HostOf(GeneratorHarness.Result r) => r.Sources.Single(s => s.Key.Contains("Host.host")).Value;

    static string ClientOf(GeneratorHarness.Result r) => r.Sources.Single(s => s.Key.Contains("Client.client")).Value;

    /// <summary>TLS fijado en compilacion: firma exacta (certificado obligatorio) y constantes para Kestrel.</summary>
    [Fact]
    public void MutualPinnedTcpIsFixedAtCompileTime()
    {
        var r = Generate("Tcp", ", Tls = TlsMode.Mutual, Check = CertificateCheck.Pinned");

        r.Errors.Should().BeEmpty();
        HostOf(r).Should().Contain(Cert + " certificate,").And.NotContain(Cert + "? certificate")
            .And.Contain("IHostedLiteSpeedLink.Tls => global::SourceCrafter.LiteSpeedLink.TlsMode.Mutual")
            .And.Contain("tls: global::SourceCrafter.LiteSpeedLink.TlsMode.Mutual, check: global::SourceCrafter.LiteSpeedLink.CertificateCheck.Pinned");
        ClientOf(r).Should().Contain("(string hostname, int port, " + Cert + " certificate)");
    }

    /// <summary>Solo el host con validacion por cadena: el cliente no recibe certificado.</summary>
    [Fact]
    public void ServerChainClientTakesNoCertificate()
    {
        var r = Generate("Tcp", ", Tls = TlsMode.Server, Check = CertificateCheck.Chain", host: ", AllowUntrustedPeers = true");

        r.Errors.Should().BeEmpty();
        ClientOf(r).Should().Contain("(string hostname, int port, global::System.Security.Cryptography.X509Certificates.X509ChainPolicy? chainPolicy = null)")
            .And.Contain(".AsTcpConnection(tls: global::SourceCrafter.LiteSpeedLink.TlsMode.Server");
    }

    /// <summary>Hallazgo 1: el cliente QUIC generado recibe el certificado (pin y certificado de cliente).</summary>
    [Fact]
    public void QuicClientTakesTheCertificate()
    {
        var r = Generate("Quic");

        r.Errors.Should().BeEmpty();
        ClientOf(r).Should().Contain("(string hostname, int port, " + Cert + " certificate)")
            .And.Contain(".AsQuicConnection(certificate, tls: global::SourceCrafter.LiteSpeedLink.TlsMode.Default");
    }

    [Fact]
    public void QuicWithoutTlsIsRejected()
        => Generate("Quic", ", Tls = TlsMode.None").HasDiagnostic("SCLSL022").Should().BeTrue();

    /// <summary>
    /// MemoryPack solo es seguro con datos de confianza: un host de red debe autenticar a sus pares con TLS mutuo antes de deserializar,
    /// o declarar que todos son de confianza (<c>AllowUntrustedPeers</c>). Tcp por defecto sin certificado es texto plano: no lo garantiza.
    /// </summary>
    [Theory]
    [InlineData("Tcp", "", true)]
    [InlineData("Tcp", ", Tls = TlsMode.None", true)]
    [InlineData("Tcp", ", Tls = TlsMode.Server", true)]
    [InlineData("Quic", ", Tls = TlsMode.Server", true)]
    [InlineData("Udp", "", true)]
    [InlineData("Tcp", ", Tls = TlsMode.Mutual", false)]
    [InlineData("Quic", "", false)]
    [InlineData("Quic", ", Tls = TlsMode.Mutual, Check = CertificateCheck.Chain", false)]
    [InlineData("Local", "", false)]
    [InlineData("Memory", "", false)]
    public void NetworkHostsMustAuthenticateTheirPeers(string transport, string tls, bool rejected)
    {
        Generate(transport, tls).HasDiagnostic("SCLSL027").Should().Be(rejected);

        if (rejected) Generate(transport, tls, host: ", AllowUntrustedPeers = true").Errors.Should().BeEmpty();
    }

    /// <summary>Hallazgo 4: limite de amplificacion UDP fijado en compilacion; 3 por defecto (RFC 9000 8.1), 0 explicito = sin limite.</summary>
    [Theory]
    [InlineData("", "maxAmplification: 3", null)]
    [InlineData(", MaxAmplification = 0", "maxAmplification: 0", null)]
    [InlineData(", MaxAmplification = 10", "maxAmplification: 10", null)]
    [InlineData(", MaxAmplification = -1", null, "SCLSL025")]
    public void UdpMaxAmplificationIsFixedAtCompileTime(string amplification, string? emitted, string? error)
    {
        var r = GeneratorHarness.Run(Source.Replace("[ServiceHost(ServiceConnectionType.TRANSPORT TLS HOST)]", "[ServiceHost(ServiceConnectionType.Udp, AllowUntrustedPeers = true" + amplification + ")]")
            .Replace("TRANSPORT", "Udp").Replace("TLS", ""), new Dictionary<string, string> { ["build_property.TargetFramework"] = "net10.0-windows" });

        if (error is not null)
        {
            r.HasDiagnostic(error).Should().BeTrue();
            return;
        }

        r.Errors.Should().BeEmpty();
        HostOf(r).Should().Contain(emitted).And.NotContain("int maxAmplification");
    }

    /// <summary>
    /// Por defecto (3x en el cable) una respuesta grande a una peticion pequena no sale: el cliente recibe un fallo corto al momento
    /// (no espera a su timeout) y la conexion sigue sirviendo respuestas que caben.
    /// </summary>
    [Fact]
    public async Task UdpReplyOverTheAmplificationLimitFailsFast()
    {
        using var udp = Server.StartUdpServer(0, (id, ctx, token) => id == 1
            ? ctx.EnumerateAsync(() => Enumerable.Repeat(new byte[9], 100))
            : ctx.ReturnAsync(new string('x', ctx.Get<int>())), () => { });
        using var connection = new DnsEndPoint("localhost", ((IPEndPoint)udp.Client.LocalEndPoint!).Port).AsUdpConnection();

        var tooLarge = async () => await connection.GetAsync<int, string>(0, 1000, Within(2000));
        (await tooLarge.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*MaxAmplification*");
        (await connection.GetAsync<int, string>(0, 10, Within(2000))).Should().HaveLength(10);

        // Un stream que se pasa a mitad termina con el error claro (el aviso), no por el timeout del cliente.
        var stream = async () => { await foreach (var _ in connection.EnumerateAsync<byte[]>(1, Within(2000))) { } };
        (await stream.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*MaxAmplification*");
    }

    /// <summary>Hallazgo 5: Local fuera de Windows deriva la ruta del directorio privado.</summary>
    [Fact]
    public void LocalOnLinuxUsesThePrivateSocketPath()
    {
        var r = Generate("Local", target: "net10.0-linux");

        r.Errors.Should().BeEmpty();
        HostOf(r).Should().Contain("global::SourceCrafter.LiteSpeedLink.LocalSocket.GetPath(name)");
        ClientOf(r).Should().Contain("global::SourceCrafter.LiteSpeedLink.LocalSocket.GetPath(name)");
    }
}
