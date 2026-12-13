using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace SourceCrafter.LiteSpeedLink;

public static partial class Server
{
    /// <summary>Espejo de <c>Client.QuicConnection.MuxMarker</c>: stream reutilizable multiplexado.</summary>
    internal const long MuxMarker = int.MinValue;

    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static ValueTask<QuicListener> StartQuicServerAsync(
        int port,
        RequestHandler handlers,
        Action onFinalize,
        X509Certificate2 cert,
        CancellationToken token = default,
        TlsMode tls = TlsMode.Default,
        CertificateCheck check = CertificateCheck.Pinned,
        int partialFrameTimeoutMs = PartialFrameTimeoutMs,
        int minDataRate = MinDataRateBytesPerSecond,
        int dataRateGraceMs = DataRateGraceMs,
        int maxConnections = MaxConnections,
        int maxConnectionsPerAddress = MaxConnectionsPerAddress)
        => StartQuicServerAsync(port, new DelegateRequestHandler(handlers), onFinalize, cert, token, tls, check, partialFrameTimeoutMs, minDataRate, dataRateGraceMs, maxConnections, maxConnectionsPerAddress);

    /// <summary>Streams bidireccionales por conexion; al llegar, QUIC hace esperar al cliente (control de flujo, sin error).</summary>
    public const int MaxQuicStreamsPerConnection = 256;

    /// <summary>
    /// Streams dedicados de una conexion QUIC que reciben su cuerpo a la vez: lo retienen entero hasta el FIN antes de reservarlo del presupuesto
    /// de la conexion, asi que acotan esa memoria (4 x limite de la operacion). Los demas esperan sin leerse: QUIC frena al cliente.
    /// </summary>
    public const int MaxReceivingDedicatedStreams = 4;

    /// <summary>
    /// Limites de una conexion QUIC compartidos por todos sus streams, multiplexados o dedicados: el presupuesto de bytes (antes uno por stream:
    /// ~1 GB por conexion) y los dedicados que reciben. Cada peticion reserva ademas <see cref="QuicRequestCost"/>, asi que el presupuesto acota
    /// tambien las peticiones en curso de la conexion (como mucho <see cref="MaxInFlightPerConnection"/>) sin un semaforo compartido entre los
    /// lectores de sus streams: medido, compartirlo costaba ~5 % por llamada. Se liberan al terminar la aceptacion y el ultimo stream.
    /// </summary>
    private sealed class QuicLimits
    {
        public readonly ByteBudget Budget = new(MaxBufferedBytesPerConnection);
        public readonly SemaphoreSlim Receiving = new(MaxReceivingDedicatedStreams);
        // La aceptacion de streams cuenta como uno.
        private int _users = 1;

        public QuicLimits Enter()
        {
            Interlocked.Increment(ref _users);
            return this;
        }

        public void Exit()
        {
            if (Interlocked.Decrement(ref _users) != 0) return;

            Receiving.Dispose();
        }
    }

    /// <summary>Bytes de presupuesto que reserva cada peticion QUIC ademas de su cuerpo: el presupuesto de la conexion entre sus huecos.</summary>
    private const int QuicRequestCost = MaxBufferedBytesPerConnection / MaxInFlightPerConnection;

    /// <summary>
    /// Plazos de lectura de un stream QUIC, los mismos que una trama a medias en TCP: sin bytes nuevos <see cref="PartialFrameTimeoutMs"/> y,
    /// en total, gracia + bytes recibidos / ritmo minimo. Un stream abierto que no envia nada ya no retiene uno de sus 256 huecos.
    /// </summary>
    private readonly record struct StreamDeadline(int TimeoutMs, int MinDataRate, int GraceMs);

    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static async ValueTask<QuicListener> StartQuicServerAsync<THandler>(
        int port,
        THandler handlers,
        Action onFinalize,
        X509Certificate2 cert,
        CancellationToken token = default,
        TlsMode tls = TlsMode.Default,
        CertificateCheck check = CertificateCheck.Pinned,
        int partialFrameTimeoutMs = PartialFrameTimeoutMs,
        int minDataRate = MinDataRateBytesPerSecond,
        int dataRateGraceMs = DataRateGraceMs,
        int maxConnections = MaxConnections,
        int maxConnectionsPerAddress = MaxConnectionsPerAddress)
        where THandler : struct, IRequestHandler
    {
        // QUIC siempre cifra: Default es TLS mutuo, como TCP con certificado.
        if (tls is TlsMode.None) throw new ArgumentException("QUIC always uses TLS.", nameof(tls));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnectionsPerAddress, 1);

        var deadline = new StreamDeadline(partialFrameTimeoutMs, minDataRate, dataRateGraceMs);

        QuicServerConnectionOptions connectionOptions = new()
        {
            IdleTimeout = TimeSpan.FromMinutes(5),
            MaxInboundBidirectionalStreams = MaxQuicStreamsPerConnection,
            MaxInboundUnidirectionalStreams = 10,
            DefaultStreamErrorCode = 0x0A,
            DefaultCloseErrorCode = 0x0B,
            ServerAuthenticationOptions = TlsPolicy.ForServer(cert, tls is TlsMode.Default ? TlsMode.Mutual : tls, check, SslProtocols.Tls12 | SslProtocols.Tls13)!
        };

        var listenerOptions = new QuicListenerOptions
        {
            ListenEndPoint = new System.Net.IPEndPoint(new System.Net.IPAddress(new byte[16]), port),
            ApplicationProtocols = [Constants.protocol, Constants.protocolStream],
            ConnectionOptionsCallback = (connection, sslHello, token) => new(connectionOptions)
        };

        var listener = await QuicListener
            .ListenAsync(listenerOptions, token)
            .ConfigureAwait(false);


        ListenConnections(listener, handlers, onFinalize, deadline, new SemaphoreSlim(maxConnections), new AddressLimiter(maxConnectionsPerAddress), token);

        return listener;

        // Mismos topes que TCP. Lleno: no se acepta, y MsQuic rechaza las nuevas al llenarse su cola (ListenBacklog).
        static async void ListenConnections(
            QuicListener listener,
            THandler handlers,
            Action onFinalize,
            StreamDeadline deadline,
            SemaphoreSlim connections,
            AddressLimiter addresses,
            CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await connections.WaitAsync(token).ConfigureAwait(false);

                    QuicConnection connection;
                    try { connection = await listener.AcceptConnectionAsync(token).ConfigureAwait(false); }
                    catch { connections.Release(); throw; }

                    // Direccion por encima de su limite: se cierra ya, antes de que abra streams.
                    if (!addresses.TryEnter(connection.RemoteEndPoint, out var address))
                    {
                        connections.Release();
                        _ = connection.DisposeAsync().AsTask();
                        continue;
                    }

                    HandleConnectionAsync(connection, handlers, deadline, connections, addresses, address, token);
                }
            }
            catch
            {
                return;
            }
            finally
            {
                onFinalize();
            }
        }

        static async void HandleConnectionAsync(
            QuicConnection connection,
            THandler handlers,
            StreamDeadline deadline,
            SemaphoreSlim connections,
            AddressLimiter addresses,
            System.Net.IPAddress? address,
            CancellationToken token)
        {
            var limits = new QuicLimits();

            try
            {
                await using (connection)
                {
                    try
                    {
                    DO: _ = HandleStreamAsync(await connection.AcceptInboundStreamAsync(token).ConfigureAwait(false), handlers, deadline, limits.Enter(), token); goto DO;
                    }
                    catch
                    {
                        return;
                    }
                }
            }
            catch
            {
                // DisposeAsync de una conexion ya caida: nada que hacer.
            }
            finally
            {
                limits.Exit();
                addresses.Exit(address);
                connections.Release();
            }
        }

        static async Task HandleStreamAsync(
            QuicStream stream,
            THandler handlers,
            StreamDeadline deadline,
            QuicLimits limits,
            CancellationToken token)
        {
            try
            {
                await using (stream)
                {
                    try
                    {
                        long started = Stopwatch.GetTimestamp();
                        var reader = PipeReader.Create(stream);
                        // Los 8 primeros bytes tambien tienen plazo: un stream abierto que no envia nada no retiene su hueco.
                        var head = await ReadWithinAsync(reader, Framing.OpIdSize, deadline, started, 0, token).ConfigureAwait(false);
                        if (head.Buffer.Length >= Framing.OpIdSize && Framing.ReadOpId(head.Buffer) == MuxMarker)
                        {
                            reader.AdvanceTo(head.Buffer.GetPosition(Framing.OpIdSize));
                            // Multiplexado: como una conexion TCP (ocioso sin plazo; trama a medias con plazo y ritmo minimo), con el presupuesto de la
                            // conexion y huecos propios (un semaforo por lector: el tope de la conexion lo pone QuicRequestCost en el presupuesto).
                            await ServePipeAsync(reader, PipeWriter.Create(stream), handlers, token, limits.Budget, new SemaphoreSlim(MaxInFlightPerConnection),
                                partialFrameTimeoutMs: deadline.TimeoutMs, minDataRate: deadline.MinDataRate, dataRateGraceMs: deadline.GraceMs, ownsSlots: true,
                                requestCost: QuicRequestCost).ConfigureAwait(false);
                        }
                        else
                        {
                            reader.AdvanceTo(head.Buffer.Start);
                            await ServeQuicStreamAsync(reader, PipeWriter.Create(stream), handlers, deadline, started, limits, token).ConfigureAwait(false);
                        }
                    }
                    // Al salir, await using aborta el stream: el cliente ve el corte.
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or QuicException or InvalidDataException or TimeoutException)
                    {
                    }
                }
            }
            finally
            {
                // Sus handlers ya terminaron (vaciado o DispatchAsync esperado): no vuelven a tocar los limites.
                limits.Exit();
            }
        }
    }

    /// <summary>
    /// Lectura de un stream QUIC con plazo (<see cref="StreamDeadline"/>). Con datos ya disponibles no asigna nada; solo una lectura que espera
    /// arma un temporizador que la cancela (<c>CancelPendingRead</c>).
    /// </summary>
    private static ValueTask<ReadResult> ReadWithinAsync(PipeReader reader, int minimumSize, StreamDeadline deadline, long started, long received, CancellationToken token)
    {
        var read = minimumSize > 0 ? reader.ReadAtLeastAsync(minimumSize, token) : reader.ReadAsync(token);
        if (read.IsCompleted) return read;

        long timeoutMs = deadline.TimeoutMs < 0 ? int.MaxValue : deadline.TimeoutMs;

        if (deadline.MinDataRate > 0)
            timeoutMs = Math.Min(timeoutMs, deadline.GraceMs + received * 1000 / deadline.MinDataRate - (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        return timeoutMs >= int.MaxValue ? read : WaitAsync(reader, read, (int)Math.Max(1, timeoutMs));

        // CTS reutilizados (TryReset conserva su temporizador y su nodo de registro) y caja de la maquina pooled: sin asignar en regimen.
        // ponytail: pool sin limite (= pico de lecturas QUIC esperando a la vez), mismo patron que RequestContext.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<ReadResult> WaitAsync(PipeReader reader, ValueTask<ReadResult> read, int timeoutMs)
        {
            var timeout = s_deadlines.TryTake(out var pooled) ? pooled : new CancellationTokenSource();
            ReadResult result;
            bool expired;

            try
            {
                using (timeout.Token.UnsafeRegister(static r => ((PipeReader)r!).CancelPendingRead(), reader))
                {
                    timeout.CancelAfter(timeoutMs);
                    result = await read.ConfigureAwait(false);
                }

                expired = timeout.IsCancellationRequested;
            }
            finally
            {
                if (timeout.TryReset()) s_deadlines.Add(timeout);
                else timeout.Dispose();
            }

            // Vencido: aunque la lectura trajera datos, la cancelacion ya pendiente cortaria la siguiente; el plazo se cumplio igual.
            if (expired) throw new TimeoutException("QUIC stream below the minimum data rate.");

            return result;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentBag<CancellationTokenSource> s_deadlines = [];

    /// <summary>
    /// Un stream QUIC es un RPC: la peticion <c>[opId][cuerpo]</c> la delimita el FIN y el propio
    /// stream empareja las respuestas <c>[len][estado][cuerpo]</c>, asi que no hace falta corrId.
    /// </summary>
    private static async Task ServeQuicStreamAsync<THandler>(PipeReader reader, PipeWriter writer, THandler handlers, StreamDeadline deadline, long started,
        QuicLimits limits, CancellationToken token)
        where THandler : struct, IRequestHandler
    {
        try
        {
            byte[] body;
            long op;
            int length;

            // Pocos dedicados reciben a la vez (el cuerpo se retiene hasta el FIN). Uno que espera no se lee, asi que su plazo cuenta desde que
            // se lee: no se corta por no enviar mientras no se le deja.
            if (!limits.Receiving.Wait(0))
            {
                await limits.Receiving.WaitAsync(token).ConfigureAwait(false);
                started = Stopwatch.GetTimestamp();
            }

            try
            {
                ReadResult result;
                long received = 0;

                while (!(result = await ReadWithinAsync(reader, 0, deadline, started, received, token).ConfigureAwait(false)).IsCompleted)
                {
                    received = result.Buffer.Length;

                    // Limite de la operacion en cuanto se conoce (primeros 8 bytes): no se retiene un cuerpo mayor hasta el FIN.
                    if (received >= Framing.OpIdSize)
                        CheckSize(handlers, Framing.ReadOpId(result.Buffer), (int)Math.Min(received - Framing.OpIdSize, int.MaxValue));

                    reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
                }

                var request = result.Buffer;

                if (request.Length is < Framing.OpIdSize or > Framing.MaxFrameSize) throw new InvalidDataException($"Invalid request length: {request.Length}.");

                op = Framing.ReadOpId(request);
                length = (int)request.Length - Framing.OpIdSize;
                CheckSize(handlers, op, length);

                // Presupuesto de la conexion, con el coste de una peticion (su hueco en la conexion).
                await limits.Budget.EnterAsync(length + QuicRequestCost, token).ConfigureAwait(false);

                body = ArrayPool<byte>.Shared.Rent(length);
                request.Slice(Framing.OpIdSize).CopyTo(body);
                reader.AdvanceTo(request.End);
            }
            finally
            {
                limits.Receiving.Release();
            }

            await DispatchAsync(handlers, op, RequestContext.Rent(0, body.AsMemory(0, length), new ResponseChannel(writer, correlated: false), token), body,
                null, limits.Budget, length + QuicRequestCost, token).ConfigureAwait(false);
        }
        finally
        {
            await reader.CompleteAsync().ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }
}


