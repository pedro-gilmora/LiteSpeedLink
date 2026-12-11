using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Text;

using SourceCrafter.LiteSpeedLink.Client;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Handler generado de una operacion colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>): <paramref name="args"/> es la peticion de
/// LSL (todos los parametros del cable, clave incluida), prestada hasta que la tarea devuelta completa. Entra en la <c>GrainTable</c>
/// del host y devuelve la respuesta entera de <see cref="PlacedReply"/>.
/// </summary>
public delegate ValueTask<byte[]> PlacedHandler(ReadOnlyMemory<byte> args);

/// <summary>Operacion colocada: su id de LSL (FNV-1a de la firma, el que viaja) y su handler.</summary>
public readonly record struct PlacedOperation(int Id, PlacedHandler Handler);

/// <summary>Respuesta de una llamada colocada: <c>[0][resultado]</c> u <c>[1][mensaje UTF-8]</c>, en un array de tamano exacto.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PlacedReply
{
    internal const byte Ok = 0, Failed = 1;

    // Nunca se modifica: LSL la copia a la trama de la respuesta.
    static readonly byte[] s_empty = [Ok];

    [ThreadStatic] static ArrayBufferWriter<byte>? t_reply;

    /// <summary>Ok sin resultado.</summary>
    public static byte[] Empty => s_empty;

    /// <summary>Ok con <paramref name="value"/> escrito por <paramref name="write"/> (el mismo formato que lee el cliente de LSL).</summary>
    public static byte[] Of<T>(T value, Action<IBufferWriter<byte>, T> write)
    {
        ArrayBufferWriter<byte> writer = t_reply ??= new ArrayBufferWriter<byte>(256);
        writer.ResetWrittenCount();
        writer.GetSpan(1)[0] = Ok;
        writer.Advance(1);
        write(writer, value);
        byte[] reply = writer.WrittenSpan.ToArray();
        // Un resultado grande no deja su buffer retenido en el hilo.
        if (writer.Capacity > 64 * 1024) t_reply = null;
        return reply;
    }

    internal static byte[] Fail(string message)
    {
        var reply = new byte[1 + Encoding.UTF8.GetByteCount(message)];
        reply[0] = Failed;
        Encoding.UTF8.GetBytes(message, reply.AsSpan(1));
        return reply;
    }
}

/// <summary>
/// Router de una unidad colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>): la clave va a su particion y la particion al host de rango
/// 0 de <see cref="Placement.Replicas"/> (el dueno); si no responde, al siguiente por rango. Sin sesion, dedup ni repeticion: a lo sumo
/// una vez, como Orleans.
/// <list type="bullet">
/// <item>Fallo al conectar (la llamada no salio; connect + handshake con plazo <see cref="GrainsOptions.ConnectTimeoutMs"/>): el host queda
/// sospechoso <see cref="GrainsClient.SuspectMs"/> y la llamada va al
/// siguiente host por rango, que activa la clave y lee su estado persistido. Cada conexion nueva se abre con una sonda sin efectos
/// (Deliver sin tramas), asi un handshake fallido que llega como <see cref="IOException"/> tampoco se confunde con una llamada en vuelo.
/// Una llamada no procesada (<c>UnprocessedRequestException</c> de LSL) tambien va al siguiente.</item>
/// <item>Conexion perdida con la llamada en vuelo: el host queda sospechoso y la llamada falla (quizas se ejecuto: no se repite); las
/// siguientes van al siguiente host.</item>
/// <item>Conexion perdida sin llamada en vuelo (<c>StreamConnection.ConnectionLost</c> de LSL): el host queda sospechoso al momento, y la
/// siguiente llamada va directa al siguiente host sin gastar el plazo de connect en el caido.</item>
/// <item>Sin respuesta en <see cref="GrainsOptions.PlacedCallTimeoutMs"/> (host medio abierto o lento): <see cref="TimeoutException"/>
/// (quizas se ejecuto: no se repite) y el host queda sospechoso; las siguientes van al siguiente por rango. Un host que tampoco responde a
/// la sonda de la vigilancia de silencio (<see cref="GrainsOptions.HostSilenceMs"/>) pierde su conexion antes: la llamada en vuelo falla
/// con <see cref="IOException"/>.</item>
/// <item>Vencida la sospecha, una sola llamada vuelve a probar el host (las demas siguen en el siguiente hasta que responda).</item>
/// </list>
/// Por llamada: el cuerpo va en un buffer del pool escrito en la trama de LSL y la respuesta se lee del buffer del transporte (sin los
/// arrays de <see cref="IGrainsPeer.Invoke"/>); los rangos de cada particion se calculan una vez.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PlacedRouter<TKey, TCodec>
    where TCodec : struct, IKeyCodec<TKey>
{
    readonly GrainsClient _client;
    readonly int _unit;
    readonly int _partitions;
    // Rango de los hosts activos por particion y la topologia con que se calculo, perezoso: dos hilos que lo calculen a la vez escriben el
    // mismo valor. P4: con otra lista (GrainsClient.ApplyTopology) se recalcula; el dueno de algunas claves cambia y su estado sigue en el
    // almacen, protegido por los etags.
    readonly Ranked?[] _ranks;

    sealed record Ranked(GrainTopology Topology, int[] Ranks);

    internal PlacedRouter(GrainsClient client, int unit, int partitions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);
        _client = client;
        _unit = unit;
        _partitions = partitions;
        _ranks = new Ranked?[partitions];
    }

    /// <summary>Diagnostico: el dueno de la clave (rango 0), sin contar sospechas.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int OwnerOf(TKey key) => Ranks(Placement.Partition<TKey, TCodec>(key, _partitions))[0];

    int[] Ranks(int partition)
    {
        GrainTopology topology = _client.Topology;
        if (Volatile.Read(ref _ranks[partition]) is { } cached && ReferenceEquals(cached.Topology, topology)) return cached.Ranks;

        var ranks = new int[topology.ActiveCount];
        Placement.Replicas(topology, _unit, partition, ranks, PlacementScope.Active);
        Volatile.Write(ref _ranks[partition], new Ranked(topology, ranks));
        return ranks;
    }

    // body: [id de op][argumentos] en un buffer del pool, que esta llamada devuelve al terminar.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<TOut> CallAsync<TOut>(TKey key, byte[] body, int length, RawReader<TOut> read, CancellationToken token)
    {
        // Plazo de toda la llamada (GrainsOptions.PlacedCallTimeoutMs); el token del llamador lo cancela tambien, sin CTS enlazado.
        int timeoutMs = _client.PlacedCallTimeoutMs;
        CancellationTokenSource? deadline = timeoutMs < 0 ? null : CallDeadline.Rent(timeoutMs);
        CancellationTokenRegistration caller = deadline is not null && token.CanBeCanceled
            ? token.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), deadline)
            : default;
        CancellationToken callToken = deadline?.Token ?? token;
        int host = -1;
        try
        {
            int[] ranks = Ranks(Placement.Partition<TKey, TCodec>(key, _partitions));
            var request = new PlacedRequest(_client.ClusterId, _unit, body, length);

            for (int attempt = 1; ; attempt++)
            {
                host = _client.Target(ranks);
                GrainsPeerLink link = _client.Link(host);
                PlacedReplyLease reply;
                bool sending = false;

                try
                {
                    // Sin conexion abierta conocida, la abre una sonda sin efectos (Deliver sin tramas): un fallo al conectar o en el
                    // handshake, que puede llegar como IOException, igual que una conexion perdida en vuelo, se ve antes de enviar la llamada.
                    if (!_client.IsOpen(host))
                    {
                        _client.Sent(host);
                        await link.GrainsPeer.DeliverAsync(request.Epoch, [], callToken).ConfigureAwait(false);
                        _client.Opened(host);
                    }

                    sending = true;
                    _client.Sent(host);
                    reply = await link.Connection
                        .GetRawAsync(GrainsPeerLink.InvokeOpId, request, PlacedRequest.Write, PlacedReplyLease.Read, callToken).ConfigureAwait(false);
                }
                catch (Exception e) when ((sending ? NotSent(e) : e is IOException or ObjectDisposedException || NotSent(e)) && !callToken.IsCancellationRequested
                    && !_client.IsClosing)
                {
                    // La llamada no salio (o no se proceso): puede ir a otro host. ObjectDisposedException antes de enviar: la vigilancia de
                    // silencio sustituyo la conexion que esta llamada ya habia tomado.
                    _client.Suspect(host);
                    if (attempt < ranks.Length && _client.AnyAvailable(ranks)) continue;
                    throw;
                }
                catch (ObjectDisposedException e) when (!_client.IsClosing)
                {
                    // Conexion sustituida por la vigilancia de silencio con la llamada quizas enviada: como una perdida en vuelo.
                    _client.Suspect(host);
                    throw new IOException($"The connection to grains host {host} was closed; the call may have run.", e);
                }
                catch (IOException)
                {
                    // Conexion perdida con la llamada quizas ya ejecutada: a lo sumo una vez, no se repite.
                    _client.Suspect(host);
                    throw;
                }

                _client.Trust(host);
                return reply.Decode(read);
            }
        }
        catch (OperationCanceledException) when (deadline is { IsCancellationRequested: true } && !token.IsCancellationRequested)
        {
            // Host medio abierto (colgado, red sin RST) o lento: quizas se ejecuto, no se repite; las siguientes van al siguiente por rango.
            if (host >= 0) _client.Suspect(host);
            throw new TimeoutException($"The placed grain call to host {host} did not answer within {timeoutMs} ms; it may have run.");
        }
        finally
        {
            caller.Dispose();
            if (deadline is not null) CallDeadline.Return(deadline);
            ArrayPool<byte>.Shared.Return(body);
        }
    }

    /// <summary>
    /// Excepciones de una llamada que no llego a ejecutarse. <see cref="SocketException"/>, <see cref="TimeoutException"/> y
    /// <see cref="AuthenticationException"/> solo salen de abrir la conexion (connect y handshake con plazo; LSL no tiene plazo por llamada,
    /// y un fallo de lectura o escritura del socket llega envuelto en <see cref="IOException"/>). <c>UnprocessedRequestException</c> de LSL
    /// (interna): la conexion se cerro antes de enviar o el host la cerro con su trama de cierre, que solo envia sin nada en curso (LSL ya la
    /// reintento en conexiones nuevas). Cualquier otra <see cref="IOException"/> durante la llamada (en vuelo, o el handshake de una
    /// reconexion interna de LSL, que no se distinguen) puede haberse ejecutado: no se repite.
    /// </summary>
    internal static bool NotSent(Exception e) =>
        e is SocketException or TimeoutException or AuthenticationException || e.GetType().FullName == UnprocessedRequestType;

    /// <summary>Nombre del tipo interno de LSL; lo fija <c>PlacedRouterTest</c>.</summary>
    internal const string UnprocessedRequestType = "SourceCrafter.LiteSpeedLink.Client.UnprocessedRequestException";
}

/// <summary>
/// La "conexion" de una operacion colocada en el cliente generado: misma forma que <c>GetRaw(Async)</c> de LSL, asi que el cliente usa
/// sus propios escritor y lector de la operacion. La llamada va al dueno de la clave (ver <see cref="PlacedRouter{TKey, TCodec}"/>).
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct PlacedCallSite<TKey, TCodec>
    where TCodec : struct, IKeyCodec<TKey>
{
    readonly PlacedRouter<TKey, TCodec> _router;
    readonly TKey _key;

    public PlacedCallSite(PlacedRouter<TKey, TCodec> router, TKey key)
    {
        _router = router;
        _key = key;
    }

    [ThreadStatic] static ArrayBufferWriter<byte>? t_args;

    /// <summary><paramref name="id"/>: el id de operacion de LSL; viaja y el host despacha por el.</summary>
    public ValueTask<TOut> GetRawAsync<TState, TOut>(long id, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default)
    {
        // Escritor reutilizado por hilo; el cuerpo pasa a un buffer del pool, que vive hasta que termina la llamada (el transporte puede
        // escribirlo tras conectar, en otro hilo).
        ArrayBufferWriter<byte> args = t_args ??= new ArrayBufferWriter<byte>(256);
        args.ResetWrittenCount();
        BinaryPrimitives.WriteInt32LittleEndian(args.GetSpan(sizeof(int)), checked((int)id));
        args.Advance(sizeof(int));
        write(args, state);
        int length = args.WrittenCount;
        byte[] body = ArrayPool<byte>.Shared.Rent(length);
        args.WrittenSpan.CopyTo(body);
        // Un argumento grande no deja su buffer retenido en el hilo.
        if (args.Capacity > 64 * 1024) t_args = null;
        return _router.CallAsync(_key, body, length, read, token);
    }

    /// <summary>Variante sincrona de los contratos sincronos: bloquea, como <c>GetRaw</c> de LSL sobre una conexion async.</summary>
    public TOut GetRaw<TState, TOut>(long id, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default)
    {
        ValueTask<TOut> pending = GetRawAsync(id, state, write, read, token);
        return pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public static class PlacedCallSite
{
    /// <summary><paramref name="connection"/>: la conexion LSL de la unidad, sin usar (como en <see cref="GrainCallSite.Of"/>).</summary>
    public static PlacedCallSite<TKey, TCodec> Of<TKey, TCodec, TConnection>(PlacedRouter<TKey, TCodec> router, TKey key, TConnection connection)
        where TCodec : struct, IKeyCodec<TKey>
        => new(router, key);
}

// Plazo de una llamada colocada: un CTS con CancelAfter por llamada costaria el CTS y su timer; uno que no llego a cancelarse se
// reinicia (TryReset, que conserva el timer) y vuelve a la cola. ponytail: tope aproximado de 1024 en la cola; techo: rafagas mayores
// asignan los que falten; mejora: tope por nucleo.
static class CallDeadline
{
    const int Max = 1024;
    static readonly System.Collections.Concurrent.ConcurrentQueue<CancellationTokenSource> s_pool = new();
    static int s_pooled;

    public static CancellationTokenSource Rent(int timeoutMs)
    {
        if (s_pool.TryDequeue(out CancellationTokenSource? deadline)) Interlocked.Decrement(ref s_pooled);
        else deadline = new CancellationTokenSource();
        deadline.CancelAfter(timeoutMs);
        return deadline;
    }

    public static void Return(CancellationTokenSource deadline)
    {
        if (deadline.TryReset())
        {
            if (Interlocked.Increment(ref s_pooled) <= Max)
            {
                s_pool.Enqueue(deadline);
                return;
            }

            Interlocked.Decrement(ref s_pooled);
        }

        deadline.Dispose();
    }
}

// Peticion de IGrainsPeer.Invoke escrita en la trama con el formato de MemoryPack de (long, int, byte[]): sin el array del cuerpo.
internal readonly record struct PlacedRequest(long Epoch, int Unit, byte[] Body, int Length)
{
    public static readonly Action<IBufferWriter<byte>, PlacedRequest> Write = static (writer, request) =>
        WriteBody(writer, request.Epoch, request.Unit, default, request.Body.AsSpan(0, request.Length));

    /// <summary>
    /// Argumentos <c>(long epoch, int unit, byte[] body)</c> de <see cref="IGrainsPeer"/> (Invoke y Read) en el formato de MemoryPack, con el
    /// cuerpo <c>[head][rest]</c> escrito directamente en la trama.
    /// </summary>
    public static void WriteBody(IBufferWriter<byte> writer, long epoch, int unit, ReadOnlySpan<byte> head, ReadOnlySpan<byte> rest)
    {
        const int Head = sizeof(long) + sizeof(int) + sizeof(int);
        Span<byte> span = writer.GetSpan(Head);
        BinaryPrimitives.WriteInt64LittleEndian(span, epoch);
        BinaryPrimitives.WriteInt32LittleEndian(span[sizeof(long)..], unit);
        // Cabecera de coleccion de MemoryPack: la longitud del byte[].
        BinaryPrimitives.WriteInt32LittleEndian(span[(sizeof(long) + sizeof(int))..], head.Length + rest.Length);
        writer.Advance(Head);
        if (!head.IsEmpty) writer.Write(head);
        writer.Write(rest);
    }
}

// Respuesta copiada del buffer del transporte a uno del pool (el lector de LSL no lleva estado para decodificar alli el resultado).
internal readonly struct PlacedReplyLease(byte status, byte[]? buffer, int length)
{
    // byte[] de MemoryPack: [longitud, 4 bytes LE][bytes]; dentro, [estado][resultado o mensaje].
    public static readonly RawReader<PlacedReplyLease> Read = static body =>
    {
        int length = body.Length >= sizeof(int) ? BinaryPrimitives.ReadInt32LittleEndian(body) : -1;
        if (length < 1 || length > body.Length - sizeof(int)) throw new InvalidDataException("Malformed placed grain reply.");

        ReadOnlySpan<byte> payload = body.Slice(sizeof(int) + 1, length - 1);
        if (payload.IsEmpty) return new(body[sizeof(int)], null, 0);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(buffer);
        return new(body[sizeof(int)], buffer, payload.Length);
    };

    public TOut Decode<TOut>(RawReader<TOut> read)
    {
        try
        {
            ReadOnlySpan<byte> payload = buffer is null ? default : buffer.AsSpan(0, length);
            if (status == PlacedReply.Ok) return read(payload);
            throw new GrainCallException(status == PlacedReply.Failed ? Encoding.UTF8.GetString(payload) : $"Unknown placed grain reply status {status}.");
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
