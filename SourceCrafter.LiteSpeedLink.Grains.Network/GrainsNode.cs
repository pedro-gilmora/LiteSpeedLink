using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Operacion de una unidad replicada: su id (el de LSL: FNV-1a de la firma, estable y sin colisiones por SCLSL026), su handler y si es
/// <c>[Durable]</c> (fijado en compilacion, no viaja).
/// </summary>
/// <summary>
/// Operacion de una unidad replicada, por su id de LSL. <paramref name="ReadOnly"/>: lectura <c>[ReadOnly(MaxStalenessMs)]</c> (spec 6.12),
/// servida del estado comprometido sin log, seq ni dedup; su tipo y antiguedad salen de esta tabla compilada, nunca de la peticion.
/// </summary>
public readonly record struct GrainOperation<TKey, TState>(int Id, GrainHandler<TKey, TState> Handler, bool Durable, bool ReadOnly = false, int MaxStalenessMs = 0);

/// <summary>
/// Raiz de composicion de un host de grains del cluster (replicados y colocados): topologia desde <see cref="GrainsOptions"/>,
/// <see cref="FileRaftStateStore"/> en <see cref="GrainsOptions.StatePath"/> (sin el, solo unidades colocadas), <see cref="GrainsHost"/>, el
/// listener de <see cref="IGrainsPeer"/> en la direccion de <see cref="GrainsOptions.Self"/> y un <see cref="LslRaftTransport"/> hacia los
/// demas hosts.
/// <list type="bullet">
/// <item>Identidad: un par es el host cuyo nombre o IP coincide con el SAN de su certificado (validado contra <c>clusterCa</c>); las
/// tramas de un certificado que no es de ningun host (<see cref="UnidentifiedFrames"/>) o de otro epoch
/// (<see cref="EpochMismatchFrames"/>) se descartan y se cuentan. Cada host necesita su propio nombre o IP.</item>
/// <item>Llamadas: cualquier certificado del cluster; el cuerpo es <c>[prefijo][clave][id de op, 4 bytes LE][argumentos]</c> y el id
/// elige la <see cref="GrainOperation{TKey, TState}"/> de su unidad. Un id desconocido (contratos distintos) pasa por la unidad como una
/// llamada que falla: responde Failed, nunca ejecuta otra operacion. Epoch o unidad desconocidos y cuerpos mal formados lanzan
/// (<see cref="RejectedCalls"/>). Un handler que lanza responde Failed con <c>ex.Message</c> (UTF-8) al cliente del cluster: no poner
/// secretos ni datos internos en los mensajes de excepcion de los grains.</item>
/// <item>Ciclo de vida: unidades antes de <see cref="StartAsync"/>; al cerrar, primero el handoff planificado (<see cref="GrainsOptions.HandoffTimeoutMs"/>), luego deja de aceptar, luego cierra el host (lo
/// pendiente responde NotLeader(0) y el almacen se libera), espera a las conexiones y por ultimo cierra las colas de salida.</item>
/// </list>
/// </summary>
public sealed class GrainsNode : IAsyncDisposable, IPeerSink
{
    readonly GrainsHost _host;
    readonly LslRaftTransport _transport;
    readonly PeerListener _listener;
    readonly long _epoch;
    readonly bool _hasStatePath;
    readonly int _handoffTimeoutMs;
    // Solo se escribe antes de Start (lo exige GrainsHost.AddUnit; AddPlacedUnit con _started); despues solo se lee.
    readonly Dictionary<int, IUnitEndpoint> _units = new();
    int _disposed;
    bool _started;
    long _epochMismatchFrames;
    long _unidentifiedFrames;
    long _rejectedCalls;

    GrainsNode(GrainsHost host, LslRaftTransport transport, ClusterCredentials credentials, bool hasStatePath, int handoffTimeoutMs)
    {
        _handoffTimeoutMs = handoffTimeoutMs;
        _host = host;
        _transport = transport;
        _epoch = host.Topology.Epoch;
        _hasStatePath = hasStatePath;
        _listener = new PeerListener(host.Topology, host.SelfIndex, credentials, this);
    }

    /// <summary>
    /// <paramref name="certificate"/>: el de este host (con clave privada; su SAN es el nombre o IP de su direccion en
    /// <see cref="GrainsOptions.Hosts"/>; EKU de servidor y de cliente, porque se presenta en los dos papeles). <paramref name="clusterCa"/>:
    /// la CA que firma los certificados del cluster; es la unica raiz de confianza. Con <see cref="GrainsOptions.Plaintext"/> (solo desde
    /// <see cref="GrainsSetup.Plaintext"/>) los dos son null: red sin TLS.
    /// </summary>
    public static GrainsNode Create(GrainsOptions options, X509Certificate2? certificate, X509Certificate2? clusterCa, RaftOptions? raft = null, GrainsHostOptions? hostOptions = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ClusterCredentials credentials = ClusterCredentials.Of(options, certificate, clusterCa, host: true);

        GrainTopology topology = options.ToTopology();
        int self = options.Self ?? throw new ArgumentException("Grains.Self is required on a host.", nameof(options));
        if ((uint)self >= (uint)topology.Count) throw new ArgumentOutOfRangeException(nameof(options), $"Grains.Self {self} is not an index of Grains.Hosts.");

        var transport = new LslRaftTransport(topology, self, credentials);
        // Sin StatePath (un host solo con unidades colocadas) no hay estado de Raft que guardar; AddUnit lo exige a una replicada.
        bool hasStatePath = !string.IsNullOrWhiteSpace(options.StatePath);
        IRaftStateStore store = hasStatePath ? new FileRaftStateStore(options.StatePath!, options.LocalLogFlushMs) : new MemoryRaftStateStore();
        try
        {
            var host = new GrainsHost(topology, self, hostOptions ?? new GrainsHostOptions(), raft ?? new RaftOptions(), store, transport);
            // Conexion perdida con un par (su host murio): las replicas que lo seguian adelantan su eleccion al fin de su stickiness.
            transport.PeerLost += host.PeerUnreachable;
            return new GrainsNode(host, transport, credentials, hasStatePath, options.HandoffTimeoutMs);
        }
        catch
        {
            // Nada arranco aun: solo el archivo de estado esta abierto.
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    // Diagnosticos de solo lectura: el host y el transporte no se exponen (AddUnit, Start, Bind o SendAsync desde fuera romperian el
    // ciclo de vida del nodo).

    /// <summary>Diagnostico: la excepcion que paro el host (fail-stop del almacen), o null.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Exception? Fault => _host.Fault;

    /// <summary>Diagnostico: tramas Raft entrantes mal formadas (descartadas).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long MalformedFrames => _host.MalformedFrames;

    /// <summary>Diagnostico: mensajes Raft bien formados descartados (unidad desconocida, particion ajena, remitente o destino que no cuadra).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long DroppedMessages => _host.DroppedMessages;

    /// <summary>Diagnostico: envios a <paramref name="peer"/> (tramas entregadas, tiradas, perdidas, plazos vencidos y demasiado grandes).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public PeerSendStats PeerStats(int peer) => _transport.Stats(peer);

    public long EpochMismatchFrames => Interlocked.Read(ref _epochMismatchFrames);

    public long UnidentifiedFrames => Interlocked.Read(ref _unidentifiedFrames);

    public long RejectedCalls => Interlocked.Read(ref _rejectedCalls);

    /// <summary>Diagnostico: particiones de todas las unidades cuya replica local se cree lider ahora mismo.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int LedPartitions => _units.Values.Sum(static u => u.LedPartitions);

    /// <summary>Unidad replicada con sus operaciones, por id; antes de <see cref="StartAsync"/>.</summary>
    public GrainUnit<TKey, TCodec, TState, TStateCodec> AddUnit<TKey, TCodec, TState, TStateCodec>(
        int unitId, GrainUnitOptions options, PartitionOptions partitionOptions, GrainOperation<TKey, TState>[] operations)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        where TStateCodec : struct, IStateCodec<TState>
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (!_hasStatePath) throw new InvalidOperationException("Grains.StatePath is required on a host with replicated grain units.");
        var byId = new Dictionary<int, GrainOperation<TKey, TState>>(operations.Length);
        foreach (GrainOperation<TKey, TState> operation in operations)
        {
            if (operation.Handler is null) throw new ArgumentException("Every operation needs a handler.", nameof(operations));
            if (operation.ReadOnly && (operation.Durable || operation.MaxStalenessMs < 0))
                throw new ArgumentException($"Read-only grain operation {operation.Id} cannot be durable and needs MaxStalenessMs >= 0.", nameof(operations));
            if (!byId.TryAdd(operation.Id, operation)) throw new ArgumentException($"Grain operation id {operation.Id} appears twice.", nameof(operations));
        }

        GrainUnit<TKey, TCodec, TState, TStateCodec> unit = _host.AddUnit<TKey, TCodec, TState, TStateCodec>(unitId, options, partitionOptions);
        _units.Add(unitId, new UnitEndpoint<TKey, TCodec, TState, TStateCodec>(unit, byId));
        return unit;
    }

    /// <summary>
    /// Unidad colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>) con sus operaciones, por id; antes de <see cref="StartAsync"/>. Acepta
    /// cualquier clave (el cliente elige el host): cada handler entra en la <c>GrainTable</c> del host, y los etags del almacen protegen
    /// el estado si otra activacion de la misma clave vive en otro host.
    /// </summary>
    public void AddPlacedUnit(int unitId, PlacedOperation[] operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_started) throw new InvalidOperationException("Grain units are added before the node starts.");

        var byId = new Dictionary<int, PlacedHandler>(operations.Length);
        foreach (PlacedOperation operation in operations)
        {
            if (operation.Handler is null) throw new ArgumentException("Every operation needs a handler.", nameof(operations));
            if (!byId.TryAdd(operation.Id, operation.Handler)) throw new ArgumentException($"Grain operation id {operation.Id} appears twice.", nameof(operations));
        }

        if (!_units.TryAdd(unitId, new PlacedEndpoint(byId))) throw new ArgumentException($"Grain unit {unitId} is already registered.", nameof(unitId));
    }

    /// <summary>Arranca el host (encarnacion, enlace del transporte, timer) y despues el listener.</summary>
    public Task StartAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _started = true;
        _host.Start();
        _listener.Start();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // Handoff con el listener y el transporte aun arriba: los clientes reciben Electing(destino) y los pares el TimeoutNow.
        if (_started && _handoffTimeoutMs > 0 && _host.Fault is null)
        {
            await _host.HandOffAsync(TimeSpan.FromMilliseconds(_handoffTimeoutMs)).ConfigureAwait(false);
        }

        _listener.Stop();
        await _host.DisposeAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    void IPeerSink.OnDeliver(int peer, long epoch, byte[][] frames)
    {
        frames ??= [];
        if (epoch != _epoch)
        {
            Interlocked.Add(ref _epochMismatchFrames, frames.Length);
            return;
        }

        // Un par con el certificado de este mismo host no es un par: se cuenta como sin identidad.
        if (peer < 0 || peer == _host.SelfIndex)
        {
            Interlocked.Add(ref _unidentifiedFrames, frames.Length);
            return;
        }

        foreach (byte[] frame in frames)
        {
            if (frame is not null) _transport.Receive(peer, frame);
        }
    }

    ValueTask<byte[]> IPeerSink.OnInvokeAsync(long epoch, int unit, byte[] body) => Dispatch(epoch, unit, body, read: false);

    ValueTask<byte[]> IPeerSink.OnReadAsync(long epoch, int unit, byte[] body) => Dispatch(epoch, unit, body, read: true);

    ValueTask<byte[]> Dispatch(long epoch, int unit, byte[] body, bool read)
    {
        if (epoch != _epoch || body is null || !_units.TryGetValue(unit, out IUnitEndpoint? endpoint))
        {
            Interlocked.Increment(ref _rejectedCalls);
            throw new InvalidOperationException(epoch != _epoch ? $"Grains epoch {epoch} does not match this host's {_epoch}." : $"Unknown grain unit {unit}.");
        }

        try
        {
            // Sin token: cerrar el host completa cada llamada pendiente (NotLeader(0)), y uno cancelable costaria una espera por llamada.
            return read ? endpoint.ReadAsync(body) : endpoint.InvokeAsync(body);
        }
        catch (Exception)
        {
            // Cuerpo mal formado (contratos distintos o un cliente roto): el router lo trata como perdida de la conexion.
            Interlocked.Increment(ref _rejectedCalls);
            throw;
        }
    }

    interface IUnitEndpoint
    {
        int LedPartitions { get; }

        // Lanza sincronamente si el cuerpo esta mal formado; una op desconocida responde Failed.
        ValueTask<byte[]> InvokeAsync(byte[] body);

        // Lectura [ReadOnly]; lanza si el cuerpo esta mal formado o la unidad no tiene lecturas.
        ValueTask<byte[]> ReadAsync(byte[] body);
    }

    sealed class PlacedEndpoint(Dictionary<int, PlacedHandler> operations) : IUnitEndpoint
    {
        public int LedPartitions => 0;

        public ValueTask<byte[]> ReadAsync(byte[] body) => throw new InvalidDataException("A placed grain unit has no read-only operations.");

        public ValueTask<byte[]> InvokeAsync(byte[] body)
        {
            if (body.Length < sizeof(int)) throw new InvalidDataException("Grain call without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(body);
            // Id desconocido (cliente de otra version del contrato): falla, nunca ejecuta otra operacion.
            if (!operations.TryGetValue(id, out PlacedHandler? handler)) return new(PlacedReply.Fail($"Unknown grain operation {id}."));

            ValueTask<byte[]> pending;
            try
            {
                // Los args son el resto del cuerpo, propio de esta llamada (el host generado lo deserializo en un array nuevo).
                pending = handler(body.AsMemory(sizeof(int)));
            }
            catch (Exception e)
            {
                return new(PlacedReply.Fail(e.Message));
            }

            return pending.IsCompletedSuccessfully ? pending : SettleAsync(pending);
        }

        // Un handler que lanza (el grain, el turno o un conflicto de etag) responde Failed con ex.Message, como una unidad replicada.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<byte[]> SettleAsync(ValueTask<byte[]> pending)
        {
            try
            {
                return await pending.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                return PlacedReply.Fail(e.Message);
            }
        }
    }

    sealed class UnitEndpoint<TKey, TCodec, TState, TStateCodec>(GrainUnit<TKey, TCodec, TState, TStateCodec> unit, Dictionary<int, GrainOperation<TKey, TState>> operations)
        : IUnitEndpoint
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        where TStateCodec : struct, IStateCodec<TState>
    {
        public int LedPartitions => unit.LedPartitions;

        public ValueTask<byte[]> InvokeAsync(byte[] body)
        {
            ReadOnlySpan<byte> source = body;
            GrainWire.ReadRequestPrefix(ref source, out ulong clientId, out long seq, out long clientAck);
            TKey key = TCodec.Read(ref source);
            if (source.Length < sizeof(int)) throw new InvalidDataException("Grain call without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(source);
            source = source[sizeof(int)..];
            // Id desconocido (cliente de otra version del contrato), o una lectura [ReadOnly] llamada como escritura: una llamada que falla
            // dentro de la unidad, asi que responde Failed (y su repeticion, el mismo Failed; el seq del cliente queda cubierto) y nunca
            // ejecuta otra operacion. Durable: sin resultado guardado responde Expired, nunca Ok.
            GrainOperation<TKey, TState> operation = operations.TryGetValue(id, out GrainOperation<TKey, TState> known) && !known.ReadOnly
                ? known
                : new(id, known.ReadOnly
                    ? static (_, _, _) => throw new InvalidOperationException("A read-only grain operation is not called as a write.")
                    : (_, _, _) => throw new InvalidOperationException($"Unknown grain operation {id}."), true);
            // Los args son el resto del cuerpo, propio de esta llamada (el host generado lo deserializo en un array nuevo).
            ReadOnlyMemory<byte> args = body.AsMemory(body.Length - source.Length);
            ValueTask<GrainReply> pending = unit.InvokeAsync(new CallRequest<TKey>(clientId, key, seq, clientAck, operation.Durable), operation.Handler, args, default);
            return PooledMap<GrainReply, byte[]>.Run(pending, static (reply, _) => Encode(reply));
        }

        // [clave][id de op][argumentos]. Solo ops [ReadOnly]: una de escritura (o desconocida) responde Failed sin ejecutarse; una lectura
        // no tiene seq, asi que no hay nada que cubrir.
        public ValueTask<byte[]> ReadAsync(byte[] body)
        {
            ReadOnlySpan<byte> source = body;
            TKey key = TCodec.Read(ref source);
            if (source.Length < sizeof(int)) throw new InvalidDataException("Grain read without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(source);
            source = source[sizeof(int)..];
            if (!operations.TryGetValue(id, out GrainOperation<TKey, TState> operation) || !operation.ReadOnly)
                return new(Encode(new GrainReply(CallStatus.Failed, 0, 0, 0, Encoding.UTF8.GetBytes($"Grain operation {id} is not a read-only operation of this unit."))));

            ValueTask<GrainReply> pending = unit.ReadAsync(key, operation.MaxStalenessMs, operation.Handler, body.AsMemory(body.Length - source.Length), default);
            return PooledMap<GrainReply, byte[]>.Run(pending, static (reply, _) => Encode(reply));
        }

        [ThreadStatic] static ArrayBufferWriter<byte>? t_reply;

        // Un solo array de tamano exacto por respuesta (MemoryPack lo copia a la trama); el escritor se reutiliza por hilo.
        static byte[] Encode(in GrainReply reply)
        {
            ArrayBufferWriter<byte> writer = t_reply ??= new ArrayBufferWriter<byte>(256);
            writer.ResetWrittenCount();
            GrainWire.WriteResponse(writer, reply);
            byte[] encoded = writer.WrittenSpan.ToArray();
            // Un resultado grande no deja su buffer retenido en el hilo.
            if (writer.Capacity > 64 * 1024) t_reply = null;
            return encoded;
        }
    }
}
