using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SourceCrafter.LiteSpeedLink;

public delegate ValueTask<ResponseStatus> RequestHandler(long id, RequestContext ctx, CancellationToken token);

/// <summary>Dispatch sin indireccion: el host generado lo implementa en un struct y el JIT especializa el servidor para el.</summary>
public interface IRequestHandler
{
    ValueTask<ResponseStatus> HandleAsync(long id, RequestContext ctx, CancellationToken token);

    /// <summary>Cuerpo maximo de una peticion de <paramref name="id"/>: el host generado emite un switch con los <c>[MaxMessageSize]</c> del contrato.</summary>
    int MaxMessageSize(long id);
}

/// <summary>Adaptador para handlers escritos a mano (lambdas); los hosts generados no pasan por aqui.</summary>
public readonly struct DelegateRequestHandler(RequestHandler handler, int maxMessageSize = Framing.DefaultMaxMessageSize) : IRequestHandler
{
    public ValueTask<ResponseStatus> HandleAsync(long id, RequestContext ctx, CancellationToken token) => handler(id, ctx, token);

    public int MaxMessageSize(long id) => maxMessageSize;
}

/// <summary>Host TCP generado alojado en otro servidor (p.ej. Kestrel): atiende sus conexiones y toma sus servicios.</summary>
public interface IHostedLiteSpeedLink
{
    /// <summary>TLS fijado en compilacion por <c>[ServiceHost(Tls = ...)]</c>.</summary>
    static abstract TlsMode Tls { get; }

    /// <summary>Validacion fijada en compilacion por <c>[ServiceHost(Check = ...)]</c>.</summary>
    static abstract CertificateCheck Check { get; }

    /// <summary>Version minima de TLS fijada en compilacion por <c>[ServiceHost(MinTls = ...)]</c>; el host solo la emite con <see cref="TlsVersion.Tls13"/>.</summary>
    static virtual TlsVersion MinTls => TlsVersion.Tls12;

    /// <summary>Servicios del host que acepta las conexiones; <c>null</c> si se arranco con <c>Start</c>.</summary>
    IServiceProvider? HostServices { get; init; }

    /// <summary>
    /// Plazos y limites de una conexion: el servidor que aloja el host los toma de su configuracion
    /// (Kestrel: <c>RequestHeadersTimeout</c>, <c>MinRequestBodyDataRate</c>, <c>MaxRequestBodySize</c>, <c>KeepAliveTimeout</c>).
    /// </summary>
    Task ServeAsync(PipeReader reader, PipeWriter writer, CancellationToken token = default, int partialFrameTimeoutMs = Server.PartialFrameTimeoutMs,
        int minDataRate = Server.MinDataRateBytesPerSecond, int dataRateGraceMs = Server.DataRateGraceMs, int maxMessageSize = Framing.MaxMessageSize,
        int idleTimeoutMs = Server.IdleTimeoutMs);
}

public static partial class Server
{
    /// <summary>
    /// Atiende una conexion multiplexada: cada peticion <c>[len][corrId][opId][cuerpo]</c> se despacha
    /// en paralelo y su respuesta <c>[len][corrId][estado][cuerpo]</c> sale con el mismo corrId, de
    /// modo que el cliente la empareja aunque las respuestas lleguen desordenadas.
    /// </summary>
    /// <summary>Limite por defecto de peticiones concurrentes por conexion; al llegar se deja de leer el socket (back-pressure TCP).</summary>
    public const int MaxInFlightPerConnection = 256;

    /// <summary>Plazo sin bytes nuevos mientras hay una trama a medias; una conexion ociosa (sin trama empezada) no lo tiene.</summary>
    public const int PartialFrameTimeoutMs = 30_000;

    /// <summary>
    /// Ritmo minimo de una trama a medias, como <c>MinRequestBodyDataRate</c> de Kestrel (240 B/s, 5 s de gracia): cada trama tiene un plazo
    /// total gracia + bytes recibidos / ritmo, asi que goteando bytes por debajo de <see cref="PartialFrameTimeoutMs"/> no se retiene para siempre. 0 = sin ritmo.
    /// </summary>
    public const int MinDataRateBytesPerSecond = 240;

    /// <inheritdoc cref="MinDataRateBytesPerSecond"/>
    public const int DataRateGraceMs = 5_000;

    /// <summary>
    /// Bytes de cuerpos en curso por conexion (4 MB: un mensaje del maximo por defecto o muchos pequenos), como la ventana de conexion de
    /// HTTP/2: al pasarlo se deja de leer hasta que terminen peticiones. Con la conexion vacia se admite siempre la siguiente.
    /// </summary>
    public const int MaxBufferedBytesPerConnection = 4 * 1024 * 1024;

    /// <summary>
    /// Conexion ociosa (sin peticiones en curso, stream abierto ni trama a medias) que se cierra, con la trama de cierre <c>[len=4][corrId=0]</c>
    /// antes (el cliente reintenta en una conexion nueva lo que ya enviara: el host no lo proceso). 130 s, como <c>KeepAliveTimeout</c> de
    /// Kestrel: por debajo de los cortes silenciosos de balanceadores y NAT (4-6 min), para que cierre el host y no un intermediario mudo.
    /// <see cref="Timeout.Infinite"/> = nunca.
    /// </summary>
    public const int IdleTimeoutMs = 130_000;

    public static Task ServePipeAsync<THandler>(PipeReader reader, PipeWriter writer, THandler handlers, CancellationToken token, int maxInFlight = MaxInFlightPerConnection,
        int partialFrameTimeoutMs = PartialFrameTimeoutMs, int minDataRate = MinDataRateBytesPerSecond, int dataRateGraceMs = DataRateGraceMs,
        int maxBufferedBytes = MaxBufferedBytesPerConnection, int maxMessageSize = Framing.MaxMessageSize, int idleTimeoutMs = IdleTimeoutMs)
        where THandler : struct, IRequestHandler
        // Sin otra maquina de estados por conexion: el bucle libera los huecos que le pertenecen.
        => ServePipeAsync(reader, writer, handlers, token, new ByteBudget(maxBufferedBytes), new SemaphoreSlim(maxInFlight), partialFrameTimeoutMs, minDataRate,
            dataRateGraceMs, maxMessageSize, idleTimeoutMs, ownsSlots: true);

    /// <summary>
    /// Con el presupuesto y los huecos de quien llama (los streams de una conexion QUIC comparten su presupuesto); los huecos solo los libera
    /// con <paramref name="ownsSlots"/>. <paramref name="requestCost"/>: bytes que cada peticion reserva ademas de su cuerpo; con un presupuesto
    /// compartido acota tambien las peticiones en curso de la conexion (QUIC), sin compartir un semaforo entre lectores.
    /// </summary>
    internal static async Task ServePipeAsync<THandler>(PipeReader reader, PipeWriter writer, THandler handlers, CancellationToken token, ByteBudget budget, SemaphoreSlim slots,
        int partialFrameTimeoutMs = PartialFrameTimeoutMs, int minDataRate = MinDataRateBytesPerSecond, int dataRateGraceMs = DataRateGraceMs,
        int maxMessageSize = Framing.MaxMessageSize, int idleTimeoutMs = IdleTimeoutMs, bool ownsSlots = false, int requestCost = 0)
        where THandler : struct, IRequestHandler
    {
        var inflight = new Inflight();
        var responses = new ResponseChannel(writer, inflight: inflight);
        using var idle = idleTimeoutMs > 0 ? new IdleWatch(reader, inflight, idleTimeoutMs) : null;
        // Uno por conexion y solo si llega una trama a medias: rearmar el temporizador no asigna.
        CancellationTokenSource? partial = null;
        bool pending = false;
        // Primer byte (Stopwatch) de la trama a medias en curso; 0 = ninguna empezada.
        long frameStart = 0;
        // Cuerpo de una trama a medias que se copia a su buffer segun llega: el transporte no retiene el mensaje (sin doble buffer ni dependencia
        // de su umbral de pausa: un pipe que deja de escribir con N bytes sin consumir no bloquea mensajes mayores que N). Solo si llega una.
        // Struct en un local de la maquina de estados (sin objeto por conexion): sus metodos la modifican en sitio.
        BodyFill fill = default;
        bool filling = false;
        int fillCorrelation = 0;
        long fillOp = 0;

        try
        {
            while (true)
            {
                var result = await reader.ReadAsync(pending ? partial!.Token : token).ConfigureAwait(false);
                var buffer = result.Buffer;

                // Llego algo: el plazo solo cubre la espera de bytes, no la de un hueco libre (slots).
                if (pending)
                {
                    // Vencio a la vez que llegaban datos: un CTS cancelado no se puede rearmar, se descarta.
                    if (partial!.IsCancellationRequested)
                    {
                        partial.Dispose();
                        partial = null;
                    }
                    else partial.CancelAfter(Timeout.Infinite);

                    pending = false;
                }

                // Vencio el plazo de ociosidad: se confirma aqui (pudo llegar una peticion a la vez; solo el lector despacha, asi que nada
                // nuevo entra en curso) y se cierra con la trama de cierre. Lo que el cliente enviase despues no se lee: lo reintenta.
                bool idleChecked = false;
                if (result.IsCanceled && idle is { Expired: true })
                {
                    if (buffer.IsEmpty && !filling && inflight.IsIdle && !result.IsCompleted)
                    {
                        reader.AdvanceTo(buffer.Start, buffer.End);
                        await responses.CloseAsync().ConfigureAwait(false);
                        break;
                    }

                    idle.Resume();
                    idleChecked = true;
                }

                bool consumed = false;

                // Las respuestas de las tramas de esta lectura (handlers sincronos, en linea) salen con un unico flush al final.
                responses.Hold();

                if (filling)
                {
                    if (fill.Append(ref buffer))
                    {
                        // Desde aqui el buffer lo posee Dispatch: filling se baja antes para que el finally no lo devuelva otra vez.
                        filling = false;
                        Dispatch(handlers, fillOp, fillCorrelation, fill.Buffer, fill.Length, fill.Length + requestCost, responses, slots, budget, inflight, token);
                        consumed = true;
                    }
                }

                while (!filling && Framing.TryReadFrame(ref buffer, out var correlationId, out var content))
                {
                    consumed = true;

                    // [len][corrId] sin opId: el cliente abandono ese stream.
                    if (content.IsEmpty)
                    {
                        responses.CancelStream(correlationId);
                        continue;
                    }

                    if (content.Length < Framing.OpIdSize) throw new InvalidDataException($"Request too short: {content.Length}.");

                    var op = Framing.ReadOpId(content);
                    int length = (int)content.Length - Framing.OpIdSize;
                    CheckSize(handlers, op, length, maxMessageSize);

                    // Hueco y presupuesto antes de alquilar: con el limite lleno no se retiene un cuerpo mas (la trama sigue en el pipe).
                    await AdmitAsync(slots, budget, length + requestCost, responses, token).ConfigureAwait(false);

                    // El lector avanza antes de que el handler termine: el cuerpo se copia a un
                    // buffer alquilado que vive lo que dura la peticion.
                    var body = ArrayPool<byte>.Shared.Rent(length);
                    content.Slice(Framing.OpIdSize).CopyTo(body);

                    Dispatch(handlers, op, correlationId, body, length, length + requestCost, responses, slots, budget, inflight, token);
                }

                // Trama a medias con cabecera y opId: se valida su tamano antes de retener nada y su cuerpo pasa a llenarse segun llega.
                if (!filling && Framing.TryReadLength(buffer, out int announced, out int prefix)
                    && buffer.Length >= prefix + Framing.CorrelationIdSize + Framing.OpIdSize)
                {
                    // TryReadFrame ya valido la longitud; a medias con corrId y opId implica longitud > corrId + opId.
                    int fillLength = announced - Framing.CorrelationIdSize - Framing.OpIdSize;
                    (fillCorrelation, fillOp) = ReadIds(buffer, prefix);
                    CheckSize(handlers, fillOp, fillLength, maxMessageSize);

                    // Si tuvo que esperar hueco o presupuesto (handlers de esta conexion o, en QUIC, de otros streams), su plazo cuenta desde ahora.
                    if (await AdmitAsync(slots, budget, fillLength + requestCost, responses, token).ConfigureAwait(false)) frameStart = 0;

                    fill.Start(fillLength, buffer.Slice(prefix + Framing.CorrelationIdSize + Framing.OpIdSize));
                    filling = true;
                    buffer = buffer.Slice(buffer.End);
                }

                // Sin esperar el candado: con otro envio en curso el flush queda programado y la siguiente lectura no espera (PL-5).
                await responses.FlushHeldAsync(handOff: true).ConfigureAwait(false);

                long partialFrame = filling ? fill.Length - fill.Filled : buffer.Length;
                // El ritmo minimo se mide sobre lo recibido de la trama, no sobre su longitud anunciada.
                long received = filling ? fill.Filled : buffer.Length;

                reader.AdvanceTo(buffer.Start, buffer.End);
                idle?.Touch(partialFrame != 0);

                if (result.IsCompleted || (result.IsCanceled && !idleChecked)) break;

                if (partialFrame == 0)
                {
                    frameStart = 0;
                    continue;
                }

                // Trama nueva (no habia o se acaba de consumir la anterior): su plazo total cuenta desde ahora.
                long now = Stopwatch.GetTimestamp();
                if (frameStart == 0 || consumed) frameStart = now;

                int timeoutMs = partialFrameTimeoutMs;

                if (minDataRate > 0)
                {
                    // Plazo total de la trama: gracia + bytes recibidos / ritmo, contado desde su primer byte.
                    long remainingMs = dataRateGraceMs + received * 1000L / minDataRate - (now - frameStart) * 1000 / Stopwatch.Frequency;
                    if (remainingMs <= 0) throw new TimeoutException("Partial frame below the minimum data rate.");
                    timeoutMs = timeoutMs < 0 ? (int)Math.Min(remainingMs, int.MaxValue) : (int)Math.Min(timeoutMs, remainingMs);
                }

                (partial ??= CancellationTokenSource.CreateLinkedTokenSource(token)).CancelAfter(timeoutMs);
                pending = true;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or TimeoutException)
        {
        }
        finally
        {
            partial?.Dispose();

            // Salida a mitad de una lectura (trama invalida, plazo): lo retenido sale y los handlers que terminen despues envian lo suyo.
            await responses.FlushHeldAsync().ConfigureAwait(false);

            // Trama a medias al cerrar: su cuerpo, hueco y presupuesto nunca llegaron a un handler.
            if (filling)
            {
                fill.Return();
                budget.Release(fill.Length + requestCost);
                slots.Release();
            }

            // El cliente ya no puede cancelar sus streams: se cancelan antes de esperar a sus handlers (MEM-1).
            responses.CancelStreams();
            await inflight.DrainAsync().ConfigureAwait(false);
            // Respuestas en cola o con el flush diferido aun pendiente: salen antes de completar el writer.
            await responses.FlushHeldAsync().ConfigureAwait(false);
            responses.DisposeStreams();
            // Tras vaciar los handlers (liberan su hueco al terminar): nadie mas los usa.
            if (ownsSlots) slots.Dispose();

            await reader.CompleteAsync().ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Limite por operacion fijado en compilacion (<c>[MaxMessageSize]</c>), acotado por el del servidor que aloja el host (<paramref name="cap"/>;
    /// Kestrel: <c>MaxRequestBodySize</c>): por encima se corta la conexion antes de retener el cuerpo.
    /// </summary>
    private static void CheckSize<THandler>(THandler handlers, long op, int length, int cap = Framing.MaxMessageSize) where THandler : struct, IRequestHandler
    {
        if (length > Math.Min(handlers.MaxMessageSize(op), cap)) throw new InvalidDataException($"Request of {length} bytes exceeds the limit of operation {op}.");
    }

    /// <summary>
    /// Hueco y presupuesto de una peticion. Si hay que esperar (limite lleno), lo retenido de esta lectura sale antes (o, con otro envio en curso,
    /// queda programado para cuando lo suelte): sus respuestas no esperan a que termine otra peticion. Devuelve si espero.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<bool> AdmitAsync(SemaphoreSlim slots, ByteBudget budget, int length, ResponseChannel responses, CancellationToken token)
    {
        bool waited = false;

        if (!slots.Wait(0))
        {
            await responses.FlushHeldAsync(handOff: true).ConfigureAwait(false);
            await slots.WaitAsync(token).ConfigureAwait(false);
            responses.Hold();
            waited = true;
        }

        var enter = budget.EnterAsync(length, token);

        if (!enter.IsCompleted)
        {
            await responses.FlushHeldAsync(handOff: true).ConfigureAwait(false);
            await enter.ConfigureAwait(false);
            responses.Hold();
            return true;
        }

        enter.GetAwaiter().GetResult();
        return waited;
    }

    /// <summary>corrId y opId de una trama a medias (al menos longitud + corrId + opId en <paramref name="buffer"/>).</summary>
    private static (int CorrelationId, long Op) ReadIds(in ReadOnlySequence<byte> buffer, int prefix)
    {
        Span<byte> ids = stackalloc byte[Framing.CorrelationIdSize + Framing.OpIdSize];
        buffer.Slice(prefix, ids.Length).CopyTo(ids);

        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(ids), Framing.ReadOpId(ids[Framing.CorrelationIdSize..]));
    }

    private static void Dispatch<THandler>(THandler handlers, long op, int correlationId, byte[] body, int length, int budgeted, ResponseChannel responses,
        SemaphoreSlim slots, ByteBudget budget, Inflight inflight, CancellationToken token)
        where THandler : struct, IRequestHandler
    {
        var ctx = RequestContext.Rent(correlationId, body.AsMemory(0, length), responses, token);
        ctx.Track(body, slots, inflight, budget, budgeted);
        ValueTask<ResponseStatus> request;
        try { request = handlers.HandleAsync(op, ctx, token); }
        catch (Exception ex) { request = ValueTask.FromException<ResponseStatus>(ex); }
        ctx.Observe(request);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask DispatchAsync<THandler>(THandler handlers, long op, RequestContext ctx, byte[] body, SemaphoreSlim? slots, ByteBudget budget, int budgeted,
        CancellationToken token)
        where THandler : struct, IRequestHandler
    {
        try
        {
            await handlers.HandleAsync(op, ctx, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!ctx.IsCompleted)
        {
            try { await ctx.FailAsync(ex).ConfigureAwait(false); } catch { }
        }
        catch
        {
        }
        finally
        {
            ctx.Return();
            ArrayPool<byte>.Shared.Return(body);
            // Presupuesto antes que el hueco, como RequestContext.Release.
            budget.Release(budgeted);
            slots?.Release();
        }
    }
}

/// <summary>
/// Unico punto de escritura de una conexion: serializa el acceso al <see cref="PipeWriter"/> para
/// que las tramas de respuestas concurrentes nunca se intercalen.
/// </summary>
/// <summary>Estudio #1: politica de lote como tipo; el host generado emite un struct por operacion y el JIT pliega los valores.</summary>
public interface IStreamPolicy
{
    /// <summary>0 = sin lotes (item a item).</summary>
    static abstract int Items { get; }
    /// <summary><see cref="long.MaxValue"/> = sin plazo.</summary>
    static abstract long MaxDelayTicks { get; }
}

/// <summary>Stream item a item, sin lotes.</summary>
public readonly struct Unbatched : IStreamPolicy
{
    public static int Items => 0;
    public static long MaxDelayTicks => long.MaxValue;
}

/// <summary>Defecto de TCP/UDS/QUIC, como Memory: lote hasta 32 KB o hasta que el productor asincrono va a esperar.</summary>
internal readonly struct DefaultBatched : IStreamPolicy
{
    public static int Items => int.MaxValue;
    public static long MaxDelayTicks => long.MaxValue;
}

internal sealed class ResponseChannel(PipeWriter writer, bool correlated = true, Inflight? inflight = null) : IThreadPoolWorkItem
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FrameWriter _frames = new(writer, correlated);
    private int _flushScheduled;
    private int _flushWanted;
    // El lector despacha las tramas de una lectura: las respuestas finales se quedan en el writer y FlushHeldAsync las envia juntas.
    // Se mira con el candado tomado: quien la ve a false tras escribir hace su propio flush.
    private volatile bool _held;
    // Cola de salida de las respuestas finales que encuentran el candado ocupado (otro flush en curso): no esperan el candado, salen
    // todas en el siguiente flush. Solo se vacia con el candado tomado (DrainQueued), que es quien intercambia _queued y _spare.
    private readonly Lock _send = new();
    private ArrayBufferWriter<byte>? _queued, _spare;
    private readonly BoundedFrame _bounded = new();

    /// <summary>Solo el lector: retiene las respuestas finales hasta <see cref="FlushHeldAsync"/>.</summary>
    internal void Hold() => _held = true;

    /// <summary>
    /// Solo el lector (y el cierre, tras vaciar los handlers): fin del lote, un unico flush para lo retenido y lo encolado. Un fallo ya lo
    /// ve el bucle de lectura (conexion caida). <paramref name="handOff"/> (el lector, al acabar cada lectura; PL-5): con el candado ocupado
    /// (otro envio en curso, p. ej. con el socket lleno) no lo espera: deja programado el flush diferido, que corre cuando quien lo tiene lo
    /// suelta (<see cref="Release"/>), y el lector sigue leyendo. La contrapresion queda en la cola (32 KB), los huecos y el presupuesto.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask FlushHeldAsync(bool handOff = false)
    {
        // Antes del candado: quien escriba despues ya no retiene; lo escrito antes lo envia este flush.
        _held = false;
        if (!_gate.Wait(0))
        {
            // Solo si el writer dice lo pendiente: el flush diferido decide por UnflushedBytes y, sin el, no veria lo retenido (KeepHeld lo
            // deja todo en el writer) y lo dejaria sin enviar hasta otra escritura.
            if (handOff && writer.CanGetUnflushedBytes)
            {
                ScheduleFlush();
                return;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            DrainQueued();
            if (!writer.CanGetUnflushedBytes || writer.UnflushedBytes > 0) await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Respuesta final retenida por el lector (con el candado tomado y ya escrita); grande, sale ya.</summary>
    private bool KeepHeld() => _held && (!writer.CanGetUnflushedBytes || writer.UnflushedBytes < EagerFlushBytes);

    // Streams en curso por corrId, para la trama de cancelacion del cliente; sin correlacion (QUIC dedicado) no hay trama.
    // Dictionary + lock: sin nodo por stream. Los CTS enlazados al token del servidor se reutilizan por conexion.
    private readonly Dictionary<int, CancellationTokenSource>? _streams = correlated ? [] : null;
    private Stack<CancellationTokenSource>? _spareStreams;
    // Bajo el candado de _streams: tras CancelStreams, un stream nuevo nace cancelado.
    private bool _closed;

    /// <summary>Token del stream <paramref name="correlationId"/>: cancelable por el cliente y por el servidor.</summary>
    internal CancellationToken BeginStream(int correlationId, CancellationToken token, out CancellationTokenSource? cts)
    {
        if (_streams is not { } streams)
        {
            cts = null;
            return token;
        }

        lock (streams)
        {
            // Conexion ya cerrada (CancelStreams): el handler llego a su stream despues (esperaba antes de EnumerateAsync). Nace cancelado y
            // termina sin escribir (Abandon); sin enlazar ni temporizador, no hace falta liberarlo y EndStream no lo encuentra.
            if (_closed)
            {
                cts = new CancellationTokenSource();
                cts.Cancel();
            }
            else
            {
                cts = _spareStreams is { Count: > 0 } spare ? spare.Pop() : CancellationTokenSource.CreateLinkedTokenSource(token);

                // Id repetido mientras el primero sigue vivo: pisarlo filtraria este CTS y dejaria que uno cancele al otro.
                if (!streams.TryAdd(correlationId, cts))
                {
                    (_spareStreams ??= new()).Push(cts);
                    cts = null;
                    throw new InvalidDataException($"Stream {correlationId} is already running on this connection.");
                }
            }
        }

        inflight?.EnterStream();
        return cts.Token;
    }

    internal void EndStream(int correlationId, CancellationTokenSource cts)
    {
        // Una vez por BeginStream con exito (el handler la llama en su finally con el CTS no nulo).
        inflight?.ExitStream();
        var streams = _streams!;

        lock (streams)
        {
            // Ausente u otro: la trama de cancelacion se lo llevo (su work item lo cancela y lo libera) y el id ya es de otro stream.
            if (!streams.TryGetValue(correlationId, out var current) || current != cts) return;

            streams.Remove(correlationId);

            // Los CTS sobrantes siguen enlazados al token del servidor: DisposeStreams los suelta al cerrar la conexion.
            if (cts.TryReset())
            {
                (_spareStreams ??= new()).Push(cts);
                return;
            }
        }

        cts.Dispose();
    }

    /// <summary>Tras vaciar los handlers de la conexion: ya no queda ningun stream en curso.</summary>
    internal void DisposeStreams()
    {
        if (_spareStreams is not { } spare) return;
        while (spare.TryPop(out var cts)) cts.Dispose();
    }

    /// <summary>
    /// Conexion cerrada: el cliente ya no puede cancelar sus streams, asi que se cancelan todos antes de esperar a sus handlers. En linea:
    /// el lector ya salio, nada que liberar a tiempo.
    /// </summary>
    internal void CancelStreams()
    {
        if (_streams is not { } streams) return;

        CancellationTokenSource[] open;
        lock (streams)
        {
            _closed = true;
            if (streams.Count == 0) return;
            open = [.. streams.Values];
            streams.Clear();
        }

        // Fuera del diccionario: EndStream no los encuentra y quien los cancela los libera, como CancelStream.
        foreach (var cts in open)
        {
            try { cts.Cancel(); }
            catch { }
            finally { cts.Dispose(); }
        }
    }

    internal void CancelStream(int correlationId)
    {
        // Tardia (el stream ya acabo) o de un id desconocido: no hay nada que parar.
        // ponytail: si llega antes de que el handler alcance EnumerateAsync (await previo al stream), se ignora y el
        // productor corre hasta el final como antes. Cerrarlo pediria registrar toda peticion en el lector.
        if (_streams is not { } streams) return;

        CancellationTokenSource? cts;
        lock (streams) if (!streams.Remove(correlationId, out cts)) return;

        // Fuera del lector: Cancel ejecuta en linea las continuaciones del productor.
        ThreadPool.UnsafeQueueUserWorkItem(static c =>
        {
            try { c.Cancel(); }
            catch { }
            finally { c.Dispose(); }
        }, cts, preferLocal: false);
    }

    // ponytail: umbral fijo; los items de stream se agrupan hasta 32 KB o hasta que corre el flush diferido.
    private const int EagerFlushBytes = 32 * 1024;

    public ValueTask<ResponseStatus> WriteAsync<T>(
        int correlationId, ResponseStatus status, T? body, CancellationToken token, bool deferFlush = false)
    {
        // Respuesta final de un handler asincrono (fuera del lote del lector) con otras peticiones en curso: su flush se difiere y un unico
        // envio lleva todas las que terminen hasta entonces. Sola, flush en linea como siempre (sin salto al pool).
        bool batch = !deferFlush && !_held && inflight is { IsBusy: true };

        // Camino sincrono: candado libre y flush diferible (o retenido por el lector) -> sin maquina de estados ni TaskNode por item.
        if ((deferFlush || batch || _held) && _gate.Wait(0))
        {
            bool release = true;
            try
            {
                WriteFrame(correlationId, status, body, Unframed(status, deferFlush));

                if (!deferFlush && KeepHeld()) return new(status);

                if ((deferFlush || batch) && writer.CanGetUnflushedBytes && writer.UnflushedBytes < EagerFlushBytes)
                {
                    ScheduleFlush();
                    return new(status);
                }

                release = false;
                return FlushAndReleaseAsync(status);
            }
            finally
            {
                if (release) Release();
            }
        }

        // Candado ocupado (otro flush en curso): la respuesta final no lo espera, va a la cola y sale en el siguiente flush. Los items de stream
        // (deferFlush) nunca: van en orden detras de los anteriores del mismo stream.
        bool batched = batch || (_held && !deferFlush);
        if (batched && TryEnqueue(correlationId, status, body)) return new(status);

        // Cola llena (o fallo al serializar): espera el candado, pero sin flush propio mientras el writer no pase de EagerFlushBytes; con el
        // pipe lleno el flush de quien pase el umbral espera y con el, los demas (contrapresion).
        return WriteSlowAsync(correlationId, status, body, token, deferFlush, batched);
    }

    /// <summary>
    /// Trama completa en la cola de salida (solo conexiones con correlacion: <c>batch</c> y <c>_held</c> lo implican) y un flush diferido.
    /// <c>false</c> si la cola ya pasa de <see cref="EagerFlushBytes"/> (la respuesta espera el candado, y este al pipe, como antes: la cola
    /// no crece sin limite con el pipe lleno) o si la trama sola pasa de ese tamano (ver <see cref="BoundedFrame"/>).
    /// </summary>
    private bool TryEnqueue<T>(int correlationId, ResponseStatus status, T? body)
    {
        Debug.Assert(correlated, "Unframed responses (dedicated QUIC) never batch.");

        lock (_send)
        {
            var queued = _queued ??= new(256);
            if (queued.WrittenCount >= EagerFlushBytes) return false;

            int start = queued.WrittenCount;
            const int header = Framing.FrameHeaderSize + Framing.StatusSize;
            var span = queued.GetSpan(header);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span[Framing.LengthPrefixSize..], correlationId);
            span[Framing.FrameHeaderSize] = (byte)status;
            queued.Advance(header);

            try
            {
                Serialize(_bounded.Begin(queued, start + EagerFlushBytes), body);

                // Cuerpo grande: se retira y va directo al pipe (WriteSlowAsync lo serializa otra vez; solo pasa con tramas > 32 KB).
                if (_bounded.Overflowed || queued.WrittenCount - start > EagerFlushBytes)
                {
                    Truncate(queued, start);
                    return false;
                }
            }
            catch
            {
                // Se retira la trama a medias; WriteSlowAsync repite la serializacion con el candado y, si vuelve a fallar, cierra la
                // conexion como siempre (el cliente no queda esperando una respuesta que no llegara).
                Truncate(queued, start);
                return false;
            }
            finally
            {
                _bounded.End();
            }

            // Por posicion: el buffer pudo realojarse al serializar. La longitud se acorta y el contenido se desplaza hacia ella.
            int trimmed = Framing.CompleteFrame(System.Runtime.InteropServices.MemoryMarshal.AsMemory(queued.WrittenMemory).Span[start..]);
            if (trimmed > 0) Truncate(queued, queued.WrittenCount - trimmed);
        }

        ScheduleFlush();
        return true;

        static void Truncate(ArrayBufferWriter<byte> w, int count)
        {
            w.ResetWrittenCount();
            w.Advance(count);
        }
    }

    /// <summary>Con el candado tomado: pasa la cola de salida al writer (una copia por lote), sin flush. <c>true</c> si habia algo.</summary>
    private bool DrainQueued()
    {
        // Lectura sin candado: una respuesta encolada despues de mirar ya programo su propio flush (Execute pone _flushScheduled a 0 con
        // barrera completa antes de esta lectura; ver Execute).
        if (_queued is not { WrittenCount: > 0 }) return false;

        ArrayBufferWriter<byte> batch;
        lock (_send)
        {
            batch = _queued;
            _queued = _spare ?? new(256);
            _spare = batch;
        }

        try
        {
            writer.Write(batch.WrittenSpan);
        }
        finally
        {
            batch.ResetWrittenCount();
            // Un lote excepcional (respuesta grande) no se retiene toda la vida de la conexion.
            if (batch.Capacity > 4 * EagerFlushBytes) _spare = null;
        }

        return true;
    }

    /// <summary>
    /// Destino de <see cref="TryEnqueue"/> acotado a una trama de <see cref="EagerFlushBytes"/>: lo que pase del limite se serializa sobre un
    /// buffer alquilado de descarte, asi que la cola no crece con cuerpos grandes (ni LOH ni doble copia) y la trama se retira. Coste: esa
    /// respuesta se serializa dos veces (la segunda, directa al pipe en WriteSlowAsync). Solo bajo <c>_send</c>.
    /// </summary>
    private sealed class BoundedFrame : IBufferWriter<byte>
    {
        private ArrayBufferWriter<byte> _inner = null!;
        private int _limit;
        private byte[]? _discard;

        public bool Overflowed => _discard is not null;

        public BoundedFrame Begin(ArrayBufferWriter<byte> inner, int limit)
        {
            _inner = inner;
            _limit = limit;
            return this;
        }

        public void End()
        {
            if (_discard is { } discard) ArrayPool<byte>.Shared.Return(discard);
            _discard = null;
            _inner = null!;
        }

        public void Advance(int count)
        {
            if (_discard is null) _inner.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Fits(sizeHint) ? _inner.GetMemory(sizeHint) : Discard(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => Fits(sizeHint) ? _inner.GetSpan(sizeHint) : Discard(sizeHint).Span;

        private bool Fits(int sizeHint) => _discard is null && _inner.WrittenCount + Math.Max(sizeHint, 1) <= _limit;

        private Memory<byte> Discard(int sizeHint)
        {
            sizeHint = Math.Max(sizeHint, 4096);
            if (_discard is { } discard && discard.Length >= sizeHint) return discard;

            if (_discard is not null) ArrayPool<byte>.Shared.Return(_discard);
            return _discard = ArrayPool<byte>.Shared.Rent(sizeHint);
        }
    }

    /// <summary>Flush con el candado tomado: si completa en linea no hay maquina de estados.</summary>
    private ValueTask<ResponseStatus> FlushAndReleaseAsync(ResponseStatus status)
    {
        ValueTask<FlushResult> flush;
        try
        {
            // Lo encolado sale en este mismo envio: sin esto el flush diferido haria otro.
            DrainQueued();
            flush = writer.FlushAsync(CancellationToken.None);
        }
        catch
        {
            Release();
            throw;
        }

        if (!flush.IsCompleted) return AwaitFlushAndReleaseAsync(flush, status);

        try { flush.GetAwaiter().GetResult(); }
        finally { Release(); }

        return new(status);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ResponseStatus> AwaitFlushAndReleaseAsync(ValueTask<FlushResult> flush, ResponseStatus status)
    {
        try { await flush.ConfigureAwait(false); }
        finally { Release(); }

        return status;
    }

    /// <summary>
    /// QUIC dedicado (sin correlacion): la respuesta unaria de exito (<c>ReturnAsync</c>/<c>ReturnRawAsync</c>, las unicas que escriben
    /// Success sin diferir el flush; los items de stream siempre lo difieren) va sin longitud, <c>[Success][cuerpo]</c>, y la delimita el FIN
    /// del stream. Una trama nunca empieza por 0 (su longitud es >= 1), asi que el cliente distingue ambas por el primer byte.
    /// </summary>
    private bool Unframed(ResponseStatus status, bool deferFlush) => !correlated && status is ResponseStatus.Success && !deferFlush;

    private void WriteFrame<T>(int correlationId, ResponseStatus status, T? body, bool unframed)
    {
        IBufferWriter<byte> target = writer;

        if (unframed)
        {
            writer.GetSpan(Framing.StatusSize)[0] = (byte)status;
            writer.Advance(Framing.StatusSize);
        }
        else
        {
            _frames.BeginFrame(correlationId, Framing.StatusSize)[0] = (byte)status;
            target = _frames;
        }

        try
        {
            Serialize(target, body);
        }
        catch (Exception ex)
        {
            // La trama ya esta a medias en el writer y no se puede retirar: la conexion
            // queda inservible y se cierra para que el cliente no lea basura.
            writer.Complete(ex);
            throw;
        }

        if (!unframed) _frames.EndFrame();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ResponseStatus> WriteSlowAsync<T>(
        int correlationId, ResponseStatus status, T? body, CancellationToken token, bool deferFlush, bool batched = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            WriteFrame(correlationId, status, body, Unframed(status, deferFlush));

            if ((deferFlush || batched) && writer.CanGetUnflushedBytes && writer.UnflushedBytes < EagerFlushBytes)
            {
                // Items seguidos del mismo productor se acumulan; un unico flush en el pool los envia juntos.
                ScheduleFlush();
                return status;
            }

            // Sin token: cancelar un flush a medias partiria la trama.
            DrainQueued();
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }

        return status;
    }

    /// <summary>El propio canal es el work item del flush diferido: encolarlo no asigna (antes: caja async + TaskNode por flush).</summary>
    private void ScheduleFlush()
    {
        if (Interlocked.Exchange(ref _flushScheduled, 1) == 0) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    void IThreadPoolWorkItem.Execute()
    {
        if (!_gate.Wait(0))
        {
            // Candado ocupado: quien lo suelte reencola el flush (ver Release). Se reintenta tras marcar para no perder
            // una liberacion ocurrida entre el primer intento y la marca.
            Interlocked.Exchange(ref _flushWanted, 1);
            if (!_gate.Wait(0)) return;
            Volatile.Write(ref _flushWanted, 0);
        }

        bool release = true;
        try
        {
            // Barrera completa (no Volatile.Write): la lectura de la cola en DrainQueued no puede adelantarse a esta escritura. Con una
            // escritura simple el par escritura/lectura puede reordenarse: quien encola ve aun 1, no programa nada, y este flush ya leyo la
            // cola vacia; la respuesta esperaria al cierre por ociosidad. Mas barato que mirar la cola con _send tomado en cada flush.
            Interlocked.Exchange(ref _flushScheduled, 0);
            // Un writer sin UnflushedBytes solo programa este flush desde la cola (el lector no le cede su lote: ver FlushHeldAsync).
            if (DrainQueued() || (writer.CanGetUnflushedBytes && writer.UnflushedBytes > 0))
            {
                var flush = writer.FlushAsync(CancellationToken.None);
                if (flush.IsCompleted) flush.GetAwaiter().GetResult();
                else { release = false; _ = ReleaseAfterAsync(flush); }
            }
        }
        catch
        {
            // Conexion caida: el bucle de lectura la cierra.
        }
        finally
        {
            if (release) Release();
        }
    }

    private void Release()
    {
        _gate.Release();
        if (Volatile.Read(ref _flushWanted) != 0 && Interlocked.Exchange(ref _flushWanted, 0) != 0)
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>
    /// Trama de cierre <c>[len=4][corrId=0]</c> (el cliente nunca usa el id 0): la conexion se cierra por ociosidad, sin nada en curso, asi que
    /// lo que el cliente tenga pendiente no se proceso y puede reintentarlo en otra conexion. Va detras de las respuestas ya escritas.
    /// </summary>
    internal async ValueTask CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Lo encolado ya se proceso: sale antes de la trama de cierre, o el cliente lo reintentaria.
            DrainQueued();
            writer.Advance(Framing.WriteFrameHeader(writer.GetSpan(Framing.FrameHeaderSize), 0, 0));
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Conexion ya caida: el cliente lo vera como cierre sin trama.
        }
        finally
        {
            Release();
        }
    }

    private async Task ReleaseAfterAsync(ValueTask<FlushResult> flush)
    {
        try { await flush.ConfigureAwait(false); }
        catch { }
        finally { Release(); }
    }

    /// <summary>Trama con cuerpo ya codificado (lotes); flush diferido como los items sueltos.</summary>
    public ValueTask<ResponseStatus> WriteRawAsync(int correlationId, ResponseStatus status, ReadOnlyMemory<byte> body, CancellationToken token, bool deferFlush = true)
    {
        // Falla solo esta llamada, con motivo: el cliente decodifica como texto el cuerpo de todo Failed (uno vacio no se decodifica).
        // Enviarlo tal cual dejaria una longitud invalida y cortaria la conexion. Sin longitud (QUIC dedicado, Unframed) no hay limite.
        if (body.Length > Framing.MaxResponseBody && !Unframed(status, deferFlush))
            return WriteAsync(correlationId, ResponseStatus.Failed, $"The response exceeds the frame limit of {Framing.MaxResponseBody} bytes.", token, deferFlush);

        // Camino sincrono: candado libre -> sin maquina de estados por lote.
        if (!_gate.Wait(0)) return WriteRawSlowAsync(correlationId, status, body, token, deferFlush);

        bool release = true;
        try
        {
            WriteRawFrame(correlationId, status, body.Span, Unframed(status, deferFlush));

            if (!deferFlush && KeepHeld()) return new(status);

            if (deferFlush && writer.CanGetUnflushedBytes && writer.UnflushedBytes < EagerFlushBytes)
            {
                ScheduleFlush();
                return new(status);
            }

            release = false;
            return FlushAndReleaseAsync(status);
        }
        finally
        {
            if (release) Release();
        }
    }

    private void WriteRawFrame(int correlationId, ResponseStatus status, ReadOnlySpan<byte> body, bool unframed)
    {
        if (unframed)
        {
            var span = writer.GetSpan(Framing.StatusSize + body.Length);
            span[0] = (byte)status;
            body.CopyTo(span[Framing.StatusSize..]);
            writer.Advance(Framing.StatusSize + body.Length);
            return;
        }

        _frames.BeginFrame(correlationId, Framing.StatusSize)[0] = (byte)status;
        body.CopyTo(_frames.GetSpan(body.Length));
        _frames.Advance(body.Length);
        _frames.EndFrame();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ResponseStatus> WriteRawSlowAsync(int correlationId, ResponseStatus status, ReadOnlyMemory<byte> body, CancellationToken token, bool deferFlush)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            WriteRawFrame(correlationId, status, body.Span, Unframed(status, deferFlush));

            if (deferFlush && writer.CanGetUnflushedBytes && writer.UnflushedBytes < EagerFlushBytes)
            {
                ScheduleFlush();
                return status;
            }

            DrainQueued();
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }

        return status;
    }

    public ValueTask<ResponseStatus> WriteStatusAsync(int correlationId, ResponseStatus status, CancellationToken token)
    {
        if (!_gate.Wait(0)) return WriteStatusSlowAsync(correlationId, status, token);

        _frames.BeginFrame(correlationId, Framing.StatusSize)[0] = (byte)status;
        _frames.EndFrame();
        return FlushAndReleaseAsync(status);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ResponseStatus> WriteStatusSlowAsync(int correlationId, ResponseStatus status, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _frames.BeginFrame(correlationId, Framing.StatusSize)[0] = (byte)status;
            _frames.EndFrame();

            DrainQueued();
            await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }

        return status;
    }
}

/// <summary>Peticiones en curso de una conexion: contador (la lectura cuenta como una) y una unica senal de vaciado por conexion.</summary>
internal sealed class Inflight
{
    private int _count = 1, _streams;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Sin handlers en curso (solo cuenta la lectura); un stream abierto cuenta mientras su handler corre.</summary>
    public bool IsIdle => Volatile.Read(ref _count) == 1;

    /// <summary>
    /// Otra peticion en curso ademas de la que pregunta (la lectura cuenta como una): rafaga probable, el flush se agrupa. Los streams
    /// abiertos no cuentan: una suscripcion larga no es rafaga, y con ella cada respuesta unaria pagaria el salto al pool del flush diferido.
    /// Siguen contando para <see cref="IsIdle"/> y el vaciado (ociosidad y cierre los esperan). Dos lecturas sin atomicidad: es una heuristica.
    /// </summary>
    public bool IsBusy => Volatile.Read(ref _count) - Volatile.Read(ref _streams) > 2;

    public void Enter() => Interlocked.Increment(ref _count);

    /// <summary>Stream abierto (entre BeginStream y EndStream de su handler, que ya cuenta en <see cref="Enter"/>).</summary>
    public void EnterStream() => Interlocked.Increment(ref _streams);

    public void ExitStream() => Interlocked.Decrement(ref _streams);

    public void Exit()
    {
        if (Interlocked.Decrement(ref _count) == 0) _drained.TrySetResult();
    }

    /// <summary>Suelta la referencia de la lectura y espera a que terminen los handlers pendientes.</summary>
    public Task DrainAsync()
    {
        Exit();
        return _drained.Task;
    }
}

/// <summary>
/// Peticion en curso sobre una conexion multiplexada.
/// la peticion y usan el token de cancelacion del servidor.
/// </summary>
public sealed class RequestContext
{
    // ponytail: pool sin limite (= pico de peticiones concurrentes), mismo patron que _batches. El contexto solo es valido
    // mientras el handler no ha terminado; retenerlo despues (fire-and-forget) es un uso indebido.
    private static readonly System.Collections.Concurrent.ConcurrentBag<RequestContext> _pool = [];
    private int _correlationId;
    private ReadOnlyMemory<byte> _body;
    private ResponseChannel _responses = null!;
    private CancellationToken _token;
    private int _completed;
    private byte[]? _rented;
    private SemaphoreSlim? _slots;
    private Inflight? _inflight;
    private ByteBudget? _budget;
    private int _budgeted;
    private ValueTask<ResponseStatus> _pending;
    private Action? _onCompleted;

    private RequestContext() { }

    /// <summary>Recursos de la conexion que se liberan al terminar el handler (cuerpo alquilado, hueco, presupuesto y contador).</summary>
    internal void Track(byte[] body, SemaphoreSlim slots, Inflight inflight, ByteBudget budget, int budgeted)
    {
        _rented = body;
        _slots = slots;
        _inflight = inflight;
        _budget = budget;
        _budgeted = budgeted;
        inflight.Enter();
    }

    /// <summary>
    /// Espera al handler sin caja ni Task propios: el contexto (ya pooled) es la continuacion, con delegado cacheado.
    /// Sustituye a DispatchAsync (caja por peticion) y al registro inflight con ContinueWith.
    /// </summary>
    internal void Observe(ValueTask<ResponseStatus> request)
    {
        if (request.IsCompleted)
        {
            Finish(request);
            return;
        }

        _pending = request;
        request.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_onCompleted ??= OnCompleted);
    }

    private void OnCompleted()
    {
        var request = _pending;
        _pending = default;
        Finish(request);
    }

    private void Finish(ValueTask<ResponseStatus> request)
    {
        try
        {
            request.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!IsCompleted)
        {
            _ = FailAndReleaseAsync(ex);
            return;
        }
        catch
        {
        }

        Release();
    }

    private async Task FailAndReleaseAsync(Exception ex)
    {
        try { await FailAsync(ex).ConfigureAwait(false); }
        catch { }
        finally { Release(); }
    }

    private void Release()
    {
        var (body, slots, inflight, budget, budgeted) = (_rented!, _slots, _inflight, _budget, _budgeted);
        _rented = null;
        _slots = null;
        _inflight = null;
        _budget = null;
        Return();
        ArrayPool<byte>.Shared.Return(body);
        // Presupuesto antes que el hueco: el lector puede estar esperando cualquiera de los dos.
        budget?.Release(budgeted);
        slots?.Release();
        inflight?.Exit();
    }

    internal static RequestContext Rent(int correlationId, ReadOnlyMemory<byte> body, ResponseChannel responses, CancellationToken token)
    {
        var ctx = _pool.TryTake(out var pooled) ? pooled : new();
        ctx._correlationId = correlationId;
        ctx._body = body;
        ctx._responses = responses;
        ctx._token = token;
        ctx._completed = 0;
        return ctx;
    }

    /// <summary>Fin de la peticion: libera el lote y vuelve al pool.</summary>
    internal void Return()
    {
        Complete();
        _batched = 0;
        _body = default;
        _responses = null!;
        _token = default;
        _pool.Add(this);
    }

    /// <summary>Ya se envio la respuesta final (valor, fin de stream o error).</summary>
    internal bool IsCompleted => Volatile.Read(ref _completed) == 1;

    /// <summary>Bytes de la peticion (sin cabecera): el host generado los lee con lectores tipados.</summary>
    public ReadOnlyMemory<byte> Body => _body;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TOut? Get<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>() => Deserialize<TOut>(_body.Span);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> ReturnAsync<TOut>(TOut? payload)
    {
        Complete();
        return _responses.WriteAsync(_correlationId, ResponseStatus.Success, payload, _token);
    }

    /// <summary>Responde <see cref="ResponseStatus.Success"/> con un cuerpo ya serializado ([ServerCache]).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> ReturnRawAsync(ReadOnlyMemory<byte> body)
    {
        Complete();
        // Respuesta final: flush en linea como ReturnAsync; diferirlo anade un salto al pool por acierto de cache.
        return _responses.WriteRawAsync(_correlationId, ResponseStatus.Success, body, _token, deferFlush: false);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> YieldAsync<TData>(TData item) =>
        _responses.WriteAsync(_correlationId, ResponseStatus.Success, item, _token, deferFlush: true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> EndStreamingAsync()
    {
        Complete();
        return _responses.WriteStatusAsync(_correlationId, ResponseStatus.StreamEnd, _token);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> NotFoundAsync()
    {
        Complete();
        return _responses.WriteStatusAsync(_correlationId, ResponseStatus.NotFound, _token);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> FailAsync(Exception exception) => FailAsync(exception.Message);

    /// <summary>Rechazo sin excepcion (pipelines): mismo Failed en la red.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<ResponseStatus> FailAsync(string reason)
    {
        Complete();
        return _responses.WriteAsync(_correlationId, ResponseStatus.Failed, reason, _token);
    }

    public ValueTask<ResponseStatus> EnumerateAsync<TData>(Func<IAsyncEnumerable<TData>> value) => EnumerateAsync(value());

    public ValueTask<ResponseStatus> EnumerateAsync<TData>(Func<IEnumerable<TData>> value) => EnumerateAsync(value());

    /// <summary>Estudio #1: lo que emite el host generado; la secuencia llega directa, sin clausura. Lote por defecto.</summary>
    public ValueTask<ResponseStatus> EnumerateAsync<TData>(IAsyncEnumerable<TData> value)
        => EnumerateAsync<TData, DefaultBatched>(value);

    public ValueTask<ResponseStatus> EnumerateAsync<TData>(IEnumerable<TData> value)
        => EnumerateAsync<TData, DefaultBatched>(value);

    /// <summary>Politica fijada en el contrato (<c>[Stream(Batch, MaxDelayMs)]</c>): el host generado emite <typeparamref name="TPolicy"/> y el JIT la pliega.</summary>
    public async ValueTask<ResponseStatus> EnumerateAsync<TData, TPolicy>(IAsyncEnumerable<TData> value)
        where TPolicy : struct, IStreamPolicy
    {
        var token = _responses.BeginStream(_correlationId, _token, out var stream);

        try
        {
            if (TPolicy.Items == 0)
            {
                await foreach (var item in value.WithCancellation(token).ConfigureAwait(false))
                    await YieldAsync(item).ConfigureAwait(false);

                return await EndStreamingAsync().ConfigureAwait(false);
            }

            await using var e = value.GetAsyncEnumerator(token);

            while (true)
            {
                var next = e.MoveNextAsync();

                // El productor va a esperar: lo acumulado sale ya, no espera a llenar el lote. Un lote a medias queda bajo BatchFlushBytes
                // (lo que lo llena sale en AddToBatchAsync), asi que este flush no falla.
                if (!next.IsCompleted) await FlushBatchAsync().ConfigureAwait(false);

                if (!await next.ConfigureAwait(false)) break;

                if (await AddToBatchAsync<TData, TPolicy>(e.Current).ConfigureAwait(false) is ResponseStatus.Failed) return BatchFailed();
            }

            if (await FlushBatchAsync().ConfigureAwait(false) is ResponseStatus.Failed) return BatchFailed();

            return await EndStreamingAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Abandoned(stream))
        {
            return Abandon();
        }
        finally
        {
            if (stream is not null) _responses.EndStream(_correlationId, stream);
        }
    }

    public async ValueTask<ResponseStatus> EnumerateAsync<TData, TPolicy>(IEnumerable<TData> value)
        where TPolicy : struct, IStreamPolicy
    {
        var token = _responses.BeginStream(_correlationId, _token, out var stream);

        try
        {
            if (TPolicy.Items == 0)
            {
                foreach (var item in value)
                {
                    token.ThrowIfCancellationRequested();
                    await YieldAsync(item).ConfigureAwait(false);
                }
            }
            else
            {
                foreach (var item in value)
                {
                    token.ThrowIfCancellationRequested();
                    if (await AddToBatchAsync<TData, TPolicy>(item).ConfigureAwait(false) is ResponseStatus.Failed) return BatchFailed();
                }

                if (await FlushBatchAsync().ConfigureAwait(false) is ResponseStatus.Failed) return BatchFailed();
            }

            return await EndStreamingAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Abandoned(stream))
        {
            return Abandon();
        }
        finally
        {
            if (stream is not null) _responses.EndStream(_correlationId, stream);
        }
    }

    /// <summary>Lo cancelo el cliente (trama de cancelacion), no el servidor.</summary>
    private bool Abandoned(CancellationTokenSource? stream) => stream is { IsCancellationRequested: true } && !_token.IsCancellationRequested;

    /// <summary>El cliente ya no escucha: sin respuesta final (la descartaria), solo se libera el lote.</summary>
    private ResponseStatus Abandon()
    {
        Complete();
        return ResponseStatus.Failed;
    }

    /// <summary>Un lote rechazado: su Failed ya salio y termina el stream; sin mas items ni StreamEnd para este id.</summary>
    private ResponseStatus BatchFailed()
    {
        Complete();
        return ResponseStatus.Failed;
    }

    // ponytail: buffer reutilizado entre streams (mismo patron que Server.Memory); pool sin limite = streams concurrentes.
    private static readonly System.Collections.Concurrent.ConcurrentBag<ArrayBufferWriter<byte>> _batches = [];
    private ArrayBufferWriter<byte>? _batch;
    private int _batched;
    private long _batchStarted;

    private const int BatchFlushBytes = 32 * 1024;

    private ValueTask<ResponseStatus> AddToBatchAsync<TData, TPolicy>(TData item)
        where TPolicy : struct, IStreamPolicy
    {
        var w = _batch ??= _batches.TryTake(out var pooled) ? pooled : new(BatchFlushBytes);

        // Sin plazo (MaxDelayTicks == MaxValue) el JIT elimina la lectura del reloj.
        if (TPolicy.MaxDelayTicks != long.MaxValue && _batched == 0) _batchStarted = System.Diagnostics.Stopwatch.GetTimestamp();

        // MemoryPack delimita cada valor: el lote es la concatenacion, sin prefijo de longitud por item.
        Serialize(w, item);

        // ponytail: el plazo se comprueba al llegar cada item; un productor que bloquea sin await no se corta (sin timer).
        return ++_batched >= TPolicy.Items || w.WrittenCount >= BatchFlushBytes
            || (TPolicy.MaxDelayTicks != long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() - _batchStarted >= TPolicy.MaxDelayTicks)
            ? FlushBatchAsync()
            : new(ResponseStatus.Success);
    }

    private ValueTask<ResponseStatus> FlushBatchAsync()
    {
        if (_batched == 0) return new(ResponseStatus.Success);

        var write = _responses.WriteRawAsync(_correlationId, ResponseStatus.Batch, _batch!.WrittenMemory, _token);

        if (!write.IsCompletedSuccessfully) return AwaitBatchAsync(write);

        var status = write.Result;
        ResetBatch();
        return new(status is ResponseStatus.Failed ? status : ResponseStatus.Success);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ResponseStatus> AwaitBatchAsync(ValueTask<ResponseStatus> write)
    {
        var status = await write.ConfigureAwait(false);
        ResetBatch();
        return status is ResponseStatus.Failed ? status : ResponseStatus.Success;
    }

    private void ResetBatch()
    {
        _batch!.ResetWrittenCount();
        _batched = 0;
    }

    // ponytail: el pool estatico no tiene limite; solo vuelve un lote de tamano normal (sin achicar dentro del stream: un stream que alterna
    // items grandes y pequenos no reasigna). Un stream de items grandes retiene su pico mientras dura y asigna su lote al empezar.
    private const int MaxPooledBatchBytes = 2 * BatchFlushBytes;

    private void Complete()
    {
        Volatile.Write(ref _completed, 1);

        if (_batch is { } b)
        {
            _batch = null;
            if (b.Capacity > MaxPooledBatchBytes) return;

            b.ResetWrittenCount();
            _batches.Add(b);
        }
    }
}
