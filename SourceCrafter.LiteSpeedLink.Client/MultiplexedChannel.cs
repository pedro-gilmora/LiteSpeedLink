using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace SourceCrafter.LiteSpeedLink.Client;

/// <summary>
/// Cliente de una conexion multiplexada: cada peticion lleva un corrId y un unico lector reparte
/// las respuestas <c>[len][corrId][estado][cuerpo]</c> a quien las espera, de modo que las
/// llamadas concurrentes nunca reciben una respuesta ajena.
/// </summary>
internal sealed class MultiplexedChannel : IThreadPoolWorkItem
{
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    // Escritura agrupada: cada llamada encola su trama bajo _send y solo una (la que encuentra _flushing a false)
    // la vuelca al PipeWriter y hace flush; las demas vuelven sin suspender y salen en ese mismo envio.
    private readonly Lock _send = new();
    private ArrayBufferWriter<byte> _queued = new(256), _spare = new(256);
    private bool _flushing;
    private Exception? _broken;
    // StreamSink para streams; UnarySink para unarias; ambos reutilizables. Slot = id & SlotMask; el ocupante
    // puede ser otra llamada con los mismos bits bajos: el sink compara su id armado antes de aceptar nada.
    // ponytail: tope de 4096 llamadas en vuelo por conexion (como MemChannel); llena -> InvalidOperationException. Subir SlotBits si hiciera falta.
    private const int SlotBits = 12, SlotMask = (1 << SlotBits) - 1;
    private readonly object?[] _pending = new object?[1 << SlotBits];
    // Llamadas registradas en _pending: con otras en vuelo el envio se difiere al pool para agrupar la rafaga (ver SendRequestAsync).
    private int _inFlight;
    private readonly ConcurrentBag<UnarySink> _sinks = [];
    private readonly ConcurrentBag<StreamSink> _streams = [];
    private readonly string _remote;
    private readonly Task _readLoop;
    private int _nextId;
    private Exception? _fault;
    // Trama de cierre del host recibida: lo pendiente no se proceso y las llamadas nuevas van a otra conexion.
    private volatile bool _retired;
    private readonly bool _coalesce;
    // Limite por operacion fijado en compilacion por el cliente generado; null = Framing.DefaultMaxMessageSize para todas.
    private readonly Func<long, int>? _maxMessageSize;
    // Conexion de reemplazo (la crea el transporte): solo para peticiones que el host no llego a procesar.
    private readonly Func<CancellationToken, ValueTask<MultiplexedChannel>>? _reconnect;
    // Donde se reanudan los llamantes unarios ([ServiceClient(Continuations)], fijado en compilacion).
    private readonly ClientContinuations _continuations;
    // PerRead: respuestas reclamadas en la lectura en curso (solo el lector) y una tanda libre para la siguiente.
    private CompletionBatch? _batch, _spareBatch;
    // Aviso de conexion perdida (StreamConnection.ConnectionLost): solo al acabar el bucle de lectura, sin coste por llamada.
    private readonly Action<Exception>? _lost;
    private readonly int _maxStreamBufferBytes;
    private volatile bool _disposing;

    // Tope de reintentos por llamada: cada uno exige una trama de cierre (130 s de ociosidad) o una conexion caida antes de enviar.
    private const int MaxRetries = 3;

    private readonly record struct Response(ResponseStatus Status, byte[] Body, int Length) : IDisposable
    {
        public ReadOnlySpan<byte> Span => Body.AsSpan(0, Length);

        public void Dispose() => ArrayPool<byte>.Shared.Return(Body);
    }

    public MultiplexedChannel(PipeReader reader, PipeWriter writer, string remote, bool coalesce = false, Func<long, int>? maxMessageSize = null,
        Func<CancellationToken, ValueTask<MultiplexedChannel>>? reconnect = null, ClientContinuations continuations = ClientContinuations.PerRead,
        Action<Exception>? lost = null, int maxStreamBufferBytes = 0)
    {
        _lost = lost;
        _maxStreamBufferBytes = maxStreamBufferBytes;
        _coalesce = coalesce;
        _reader = reader;
        _writer = writer;
        _remote = remote;
        _maxMessageSize = maxMessageSize;
        _reconnect = reconnect;
        _continuations = continuations;
        _readLoop = ReadLoopAsync();
    }

    /// <summary>Admite llamadas nuevas: ni cerrada ni retirada por la trama de cierre del host.</summary>
    internal bool IsUsable => !_retired && Volatile.Read(ref _fault) is null;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<TOut?> GetAsync<
        TIn,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>(long op, TIn? payload, bool hasPayload, CancellationToken token)
    {
        var channel = this;

        for (int attempt = 0; ; attempt++)
        {
            Response response;

            try { response = await channel.UnaryAsync(op, payload, hasPayload, token).ConfigureAwait(false); }
            catch (UnprocessedRequestException) when (channel._reconnect is not null && attempt < MaxRetries)
            {
                channel = await channel._reconnect(token).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                channel.EnsureSuccess(response);

                return Deserialize<TOut>(response.Span);
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<TOut> GetRawAsync<TState, TOut>(long op, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token)
    {
        var channel = this;

        for (int attempt = 0; ; attempt++)
        {
            Response response;

            try { response = await channel.UnaryAsync(op, new RawBody<TState>(state, write), true, token).ConfigureAwait(false); }
            catch (UnprocessedRequestException) when (channel._reconnect is not null && attempt < MaxRetries)
            {
                channel = await channel._reconnect(token).ConfigureAwait(false);
                continue;
            }

            using (response)
            {
                channel.EnsureSuccess(response);

                // Se decodifica sobre el buffer del pool antes de devolverlo: sin copia.
                return read(response.Span);
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public async ValueTask SendAsync<TIn>(long op, TIn? payload, bool hasPayload, CancellationToken token)
    {
        var channel = this;

        for (int attempt = 0; ; attempt++)
        {
            Response response;

            try { response = await channel.UnaryAsync(op, payload, hasPayload, token).ConfigureAwait(false); }
            catch (UnprocessedRequestException) when (channel._reconnect is not null && attempt < MaxRetries)
            {
                channel = await channel._reconnect(token).ConfigureAwait(false);
                continue;
            }

            using (response) channel.EnsureSuccess(response);
            return;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<Response> UnaryAsync<TIn>(long op, TIn? payload, bool hasPayload, CancellationToken token)
    {
        var sink = _sinks.TryTake(out var pooled) ? pooled : new();

        int id = await SendRequestAsync(op, payload, hasPayload, sink, token).ConfigureAwait(false);

        try
        {
            // Dispose espera al callback: tras el using ningun cancelado tardio toca el sink.
            using (token.UnsafeRegister(static (s, t) => ((UnarySink)s!).TryFail(new OperationCanceledException(t)), sink))
                return await sink.Task.ConfigureAwait(false);
        }
        finally
        {
            Unregister(id, sink);
            // Consumido (resultado, fallo o cancelacion): el id del armado impide que una entrega tardia lo toque. Sin su resultado ni la
            // continuacion de quien esperaba: el pool no retiene nada de la llamada.
            sink.Release();
            _sinks.Add(sink);
        }
    }

    /// <summary>Respuesta unaria sin canal: un unico SetResult por armado; el estado guarda el id armado.</summary>
    private sealed class UnarySink : System.Threading.Tasks.Sources.IValueTaskSource<Response>
    {
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<Response> _core = new() { RunContinuationsAsynchronously = true };
        private int _armed;

        public ValueTask<Response> Task => new(this, _core.Version);

        public void Arm(int id)
        {
            _core.Reset();
            Volatile.Write(ref _armed, id);
        }

        /// <summary>De vuelta al pool, ya consumida: suelta su resultado y la continuacion de quien la espero.</summary>
        public void Release() => _core.Reset();

        public bool TrySet(int id, Response response, bool runAsync = true)
        {
            if (!TryClaim(id)) return false;
            Signal(response, runAsync);
            return true;
        }

        /// <summary>Reclama el armado sin senalar (PerRead): desde aqui ni cancelacion, ni cierre, ni caida pueden fallar esta llamada.</summary>
        public bool TryClaim(int id) => Interlocked.CompareExchange(ref _armed, 0, id) == id;

        /// <summary>Solo tras <see cref="TryClaim"/>. <paramref name="runAsync"/> = false: el llamante continua en este hilo.</summary>
        public void Signal(Response response, bool runAsync)
        {
            _core.RunContinuationsAsynchronously = runAsync;
            _core.SetResult(response);
        }

        public void TryFail(Exception ex)
        {
            int id = Volatile.Read(ref _armed);
            if (id != 0 && Interlocked.CompareExchange(ref _armed, 0, id) == id)
            {
                _core.RunContinuationsAsynchronously = true;
                _core.SetException(ex);
            }
        }

        public Response GetResult(short token) => _core.GetResult(token);
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>
    /// Cola de un stream reutilizable entre streams (antes: un Channel por stream). La cola conserva su capacidad;
    /// el id armado descarta entregas tardias de un stream anterior.
    /// </summary>
    private sealed class StreamSink : System.Threading.Tasks.Sources.IValueTaskSource<bool>
    {
        // ponytail: el consumidor corre inline en el lector (como AllowSynchronousContinuations del Channel previo).
        // Techo: una llamada sincrona dentro del await foreach bloquea al lector -> interbloqueo; usar await.
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = false };
        private readonly Queue<Response> _items = new();
        private int _armed;
        private bool _waiting;
        private Exception? _error;
        private long _bufferedBytes;

        public void Arm(int id)
        {
            lock (_items) _armed = id;
        }

        public bool TryWrite(int id, Response response, int maxBytes, out bool overflow)
        {
            bool delivered, wake;
            lock (_items)
            {
                overflow = false;
                if (_armed != id || _error is not null) return false;
                long cost = response.Body.Length + 32L;
                delivered = maxBytes == 0 || _bufferedBytes + cost <= maxBytes;
                if (delivered)
                {
                    _items.Enqueue(response);
                    _bufferedBytes += cost;
                }
                else
                {
                    _error = new StreamBufferOverflowException();
                    overflow = true;
                }
                wake = _waiting;
                _waiting = false;
            }

            if (wake) _core.SetResult(delivered);
            return delivered;
        }

        public void TryFail(int id, Exception ex)
        {
            lock (_items)
            {
                if (id == 0 || _armed != id || _error is not null) return;
                _error = ex;
                if (!_waiting) return;
                _waiting = false;
            }

            _core.SetResult(false);
        }

        public void Cancel(CancellationToken token) => TryFail(new OperationCanceledException(token));

        public void TryFail(Exception ex) => TryFail(Volatile.Read(ref _armed), ex);

        /// <summary>Lo pendiente sale antes que el error, como al completar un Channel con excepcion.</summary>
        public bool TryRead(out Response response)
        {
            lock (_items)
            {
                if (_items.TryDequeue(out response))
                {
                    _bufferedBytes -= response.Body.Length + 32L;
                    return true;
                }
                if (_error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                _core.Reset();
                _waiting = true;
                return false;
            }
        }

        public ValueTask<bool> WaitAsync() => new(this, _core.Version);

        public void Disarm(bool trim)
        {
            lock (_items)
            {
                _armed = 0;
                _waiting = false;
                _error = null;
                while (_items.TryDequeue(out var left)) left.Dispose();
                _bufferedBytes = 0;
                if (trim) _items.TrimExcess();
                // Sin esperas pendientes (el enumerador ya termino): suelta la continuacion del ultimo MoveNext.
                _core.Reset();
            }
        }

        public bool GetResult(short token) => _core.GetResult(token);
        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    public IAsyncEnumerable<TOut?> EnumerateAsync<
        TIn,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>(long op, TIn? payload, bool hasPayload, CancellationToken token)
        => new StreamEnumerable<TIn, TOut>(this, op, payload, hasPayload, token);

    /// <summary>
    /// Enumerable ligero sin pool (el consumidor puede guardarlo y reenumerarlo): cada <c>GetAsyncEnumerator</c> alquila un
    /// <see cref="StreamEnumerator{TIn, TOut}"/> del pool. Perezoso como el iterador: la peticion sale en el primer <c>MoveNextAsync</c>.
    /// </summary>
    private sealed class StreamEnumerable<
        TIn,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>(
        MultiplexedChannel channel, long op, TIn? payload, bool hasPayload, CancellationToken token)
        : IAsyncEnumerable<TOut?>
    {
        public IAsyncEnumerator<TOut?> GetAsyncEnumerator(CancellationToken enumeratorToken = default)
            => StreamEnumerator<TIn, TOut>.Rent(channel, op, payload, hasPayload, token, enumeratorToken);
    }

    /// <summary>
    /// Estado de una enumeracion; vuelve al pool (por tipo) en <c>DisposeAsync</c>. Los items de un lote se decodifican sin
    /// esperar; solo se entra en un metodo async (caja pooled) para enviar o cuando el sink esta vacio.
    /// </summary>
    // ponytail: usar el enumerador tras DisposeAsync toca la enumeracion que lo reutilice; await foreach nunca lo hace.
    private sealed class StreamEnumerator<
        TIn,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut> : IAsyncEnumerator<TOut?>
    {
        private static readonly ConcurrentBag<StreamEnumerator<TIn, TOut>> s_pool = [];

        private MultiplexedChannel channel = null!;
        private long op;
        private TIn? payload;
        private bool hasPayload, _rented, _done, _held, _ended, _received;
        private CancellationToken _token;
        private CancellationTokenSource? _linked;
        private StreamSink? _sink;
        private int _id;
        private CancellationTokenRegistration _cancel;
        private Response _batch;
        private int _offset;
        private TOut? _current;

        public static StreamEnumerator<TIn, TOut> Rent(MultiplexedChannel channel, long op, TIn? payload, bool hasPayload, CancellationToken token, CancellationToken enumeratorToken)
        {
            var e = s_pool.TryTake(out var pooled) ? pooled : new();
            (e.channel, e.op, e.payload, e.hasPayload, e._token) = (channel, op, payload, hasPayload, token);
            e._rented = true;
            e._done = false;
            e._ended = false;
            e._received = false;

            // Mismo criterio que [EnumeratorCancellation]: se enlazan solo si ambos pueden cancelar.
            if (enumeratorToken.CanBeCanceled)
            {
                if (!token.CanBeCanceled) e._token = enumeratorToken;
                else if (token != enumeratorToken) e._token = (e._linked = CancellationTokenSource.CreateLinkedTokenSource(token, enumeratorToken)).Token;
            }

            return e;
        }

        public TOut? Current => _current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_done) return new(false);
            if (_sink is null) return MoveNextSlowAsync(armed: false);

            try
            {
                // false = sink armado: esperar antes de volver a leer (un TryRead extra reiniciaria el core con un SetResult en vuelo).
                return TryNext(_sink, out bool more) ? new(more) : MoveNextSlowAsync(armed: true);
            }
            catch (Exception ex)
            {
                _done = true;
                return ValueTask.FromException<bool>(ex);
            }
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> MoveNextSlowAsync(bool armed)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (_sink is null)
                    {
                        var sink = channel._streams.TryTake(out var pooled) ? pooled : new();
                        _id = await channel.SendRequestAsync(op, payload, hasPayload, sink, _token).ConfigureAwait(false);
                        _sink = sink;
                        // Se libera en DisposeAsync antes de devolver el sink al pool.
                        _cancel = _token.UnsafeRegister(static (s, t) => ((StreamSink)s!).Cancel(t), sink);
                    }

                    if (armed) await _sink.WaitAsync().ConfigureAwait(false);

                    while (!TryNext(_sink, out _)) await _sink.WaitAsync().ConfigureAwait(false);

                    return !_done;
                }
                // Sin ningun item aun, el host no empezo el stream (cierra solo sin nada en curso): se repite en una conexion nueva.
                catch (UnprocessedRequestException) when (!_received && channel._reconnect is not null && attempt < MaxRetries)
                {
                    DropSink();
                    armed = false;
                    channel = await channel._reconnect(_token).ConfigureAwait(false);
                }
                catch
                {
                    _done = true;
                    throw;
                }
            }
        }

        /// <summary>Suelta el sink de un stream que el host no llego a empezar (sin trama de cancelacion: no hay productor).</summary>
        private void DropSink()
        {
            if (_sink is not { } sink) return;

            _sink = null;
            _cancel.Dispose();
            channel.Unregister(_id, sink);
            sink.Disarm(channel._maxStreamBufferBytes != 0);
            channel._streams.Add(sink);
        }

        /// <summary>true si el resultado ya se conoce (item o fin); false si el sink quedo armado para esperar.</summary>
        private bool TryNext(StreamSink sink, out bool more)
        {
            while (true)
            {
                if (_held)
                {
                    if (_offset < _batch.Length)
                    {
                        // default antes: con ref, MemoryPack rellenaria la instancia ya entregada.
                        _current = default;
                        _offset += Deserialize(_batch.Body.AsSpan(_offset, _batch.Length - _offset), ref _current);
                        return more = true;
                    }

                    _held = false;
                    _batch.Dispose();
                }

                if (!sink.TryRead(out var response)) return more = false;

                _received = true;

                if (response.Status is ResponseStatus.Batch)
                {
                    (_batch, _offset, _held) = (response, 0, true);
                    continue;
                }

                using (response)
                {
                    if (response.Status is ResponseStatus.StreamEnd)
                    {
                        _done = _ended = true;
                        more = false;
                        return true;
                    }

                    // Failed/NotFound tambien cierran el stream en el host: no hace falta avisarle.
                    _ended = response.Status is not ResponseStatus.Success;
                    channel.EnsureSuccess(response);
                    _current = Deserialize<TOut>(response.Span);
                }

                return more = true;
            }
        }

        public ValueTask DisposeAsync()
        {
            // Idempotente: un segundo Dispose no devuelve dos veces la instancia al pool.
            if (!_rented) return default;
            _rented = false;
            _done = true;

            if (_held)
            {
                _held = false;
                _batch.Dispose();
            }

            if (_sink is { } sink)
            {
                _sink = null;
                _cancel.Dispose();
                // Abandonado antes del final (break, cancelacion, fallo local): el productor del host para.
                if (!_ended) channel.CancelStream(_id);
                channel.Unregister(_id, sink);
                sink.Disarm(channel._maxStreamBufferBytes != 0);
                channel._streams.Add(sink);
            }

            _linked?.Dispose();
            _linked = null;
            // Pool estatico: ni el registro (retendria el CTS de quien llamo) ni el lote ya devuelto se quedan en el enumerador reciclado.
            (channel, payload, _current, _token, _cancel, _batch) = (null!, default, default, default, default, default);
            s_pool.Add(this);
            return default;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> SendRequestAsync<TIn>(
        long op, TIn? payload, bool hasPayload, object sink, CancellationToken token)
    {
        // Nada enviado todavia: con la conexion cerrada o retirada se reintenta en otra (UnprocessedRequestException).
        if (!IsUsable) throw Unprocessed();
        token.ThrowIfCancellationRequested();

        int id = Register(sink);

        // Publicado antes de mirar: si la trama de cierre (o el corte) llega a la vez, o la barrida de Retire/Fail ve este sink o aqui se ve
        // la marca. Aun no se escribio nada en la cola.
        if (!IsUsable)
        {
            Unregister(id, sink);
            throw Unprocessed();
        }

        Exception? invalid = null;
        int oversize = 0;
        bool flush;

        lock (_send)
        {
            var queued = _queued;
            int start = queued.WrittenCount;
            const int header = Framing.FrameHeaderSize + Framing.OpIdSize;
            Framing.WriteOpId(queued.GetSpan(header)[Framing.FrameHeaderSize..header], op);
            queued.Advance(header);

            if (hasPayload)
            {
                try
                {
                    if (payload is IRawBody) ((IRawBody)payload).WriteTo(queued);
                    else Serialize(queued, payload);
                }
                catch (Exception ex)
                {
                    // La trama queda a medias en la cola: la conexion queda inservible (el flusher la cierra).
                    _broken ??= ex;
                    invalid = ex;
                }
            }

            // Mayor que el limite de la operacion: el host cortaria la conexion (y con ella las demas llamadas). Se retira de la cola
            // y falla solo esta llamada; la copia solo ocurre en este caso de error.
            if (invalid is null && queued.WrittenCount - start - header > (_maxMessageSize?.Invoke(op) ?? Framing.DefaultMaxMessageSize))
            {
                oversize = queued.WrittenCount - start - header;
                var kept = new ArrayBufferWriter<byte>(Math.Max(256, start));
                kept.Write(queued.WrittenSpan[..start]);
                _queued = queued = kept;
            }
            // Por posicion: el buffer pudo realojarse al serializar. La longitud se acorta y el contenido se desplaza hacia ella.
            else if (invalid is null)
            {
                var frame = MemoryMarshal.AsMemory(queued.WrittenMemory).Span[start..];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frame[Framing.LengthPrefixSize..], id);

                if (Framing.CompleteFrame(frame) is > 0 and var trimmed)
                {
                    int total = queued.WrittenCount - trimmed;
                    queued.ResetWrittenCount();
                    queued.Advance(total);
                }
            }

            flush = oversize == 0 && !_flushing;
            if (flush) _flushing = true;
        }

        if (oversize > 0)
        {
            Unregister(id, sink);
            throw new ArgumentException($"Request of {oversize} bytes exceeds the limit of operation {op} ([MaxMessageSize]).");
        }

        try
        {
            if (flush)
            {
                // Un send de socket suele terminar en linea y soltaria _flushing antes de la siguiente llamada de este hilo: cada una
                // pagaria su envio. Con otras en vuelo (rafaga probable) el envio va al pool y las siguientes se suman a la cola.
                // Sola, en linea: sin salto al pool. ponytail: un stream abierto cuenta como en vuelo; las unarias a su lado pagan el salto.
                if (invalid is null && Volatile.Read(ref _inFlight) > 1) ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
                else await FlushQueuedAsync().ConfigureAwait(false);
            }
        }
        catch when (invalid is null)
        {
            Unregister(id, sink);
            throw;
        }
        catch
        {
            // Se informa la causa (parametros invalidos), abajo.
        }

        if (invalid is not null)
        {
            Unregister(id, sink);
            throw new ArgumentException("Invalid parameters", invalid);
        }

        return id;
    }

    /// <summary>Vacia la cola hasta dejarla vacia; un fallo de envio cae a todas las llamadas en curso.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask FlushQueuedAsync()
    {
        try
        {
            while (true)
            {
                ArrayBufferWriter<byte> batch;
                Exception? broken;

                lock (_send)
                {
                    if (_broken is null && _queued.WrittenCount == 0)
                    {
                        _flushing = false;
                        return;
                    }

                    batch = _queued;
                    (_queued, _spare) = (_spare, _queued);
                    broken = _broken;
                }

                if (broken is not null)
                {
                    await _writer.CompleteAsync(broken).ConfigureAwait(false);
                    throw new IOException($"Connection to {_remote} is closed.", broken);
                }

                _writer.Write(batch.WrittenSpan);
                batch.ResetWrittenCount();

                // Sin token: cancelar un flush a medias partiria la trama.
                await _writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            lock (_send)
            {
                _queued.ResetWrittenCount();
                _flushing = false;
            }

            Fail(ex);
            throw;
        }
    }

    private int Register(object sink)
    {
        for (int tries = 0; tries <= SlotMask + 1; tries++)
        {
            // 0 queda reservado como "desarmado" en los sinks.
            int id = Interlocked.Increment(ref _nextId);
            if (id == 0) continue;

            // Armado antes de publicarlo: quien lo vea en el slot ya puede comparar el id. Slot ocupado (p. ej. stream largo) -> id siguiente.
            if (sink is UnarySink unary) unary.Arm(id);
            else ((StreamSink)sink).Arm(id);

            if (Interlocked.CompareExchange(ref _pending[id & SlotMask], sink, null) is null)
            {
                Interlocked.Increment(ref _inFlight);
                return id;
            }
        }

        throw new InvalidOperationException($"Too many calls in flight on {_remote} (max {SlotMask + 1}).");
    }

    private void Unregister(int id, object sink)
    {
        if (Interlocked.CompareExchange(ref _pending[id & SlotMask], null, sink) == sink) Interlocked.Decrement(ref _inFlight);
    }

    /// <summary>
    /// Trama <c>[len=4][corrId]</c> sin opId (toda peticion lleva uno): el host cancela el productor de ese stream.
    /// Va por la cola de envio, detras de la peticion si aun no salio. Best-effort: sin conexion no hay productor que parar.
    /// </summary>
    private void CancelStream(int id)
    {
        if (_fault is not null) return;
        bool flush;

        lock (_send)
        {
            if (_broken is not null) return;
            _queued.Advance(Framing.WriteFrameHeader(_queued.GetSpan(Framing.FrameHeaderSize), id, 0));
            flush = !_flushing;
            _flushing = true;
        }

        if (flush) _ = FlushDetachedAsync();
    }

    /// <summary>Envio diferido de una rafaga (SendRequestAsync): el propio canal es el work item, encolarlo no asigna.</summary>
    void IThreadPoolWorkItem.Execute() => _ = FlushDetachedAsync();

    private async Task FlushDetachedAsync()
    {
        // Un fallo de envio ya cae a las llamadas en curso dentro de FlushQueuedAsync.
        try { await FlushQueuedAsync().ConfigureAwait(false); }
        catch { }
    }

    private async Task ReadLoopAsync()
    {
        await Task.Yield();

        Exception lost;
        try
        {
            while (true)
            {
                var result = await _reader.ReadAsync().ConfigureAwait(false);
                var buffer = result.Buffer;
                Group group = default;

                while (Framing.TryReadFrame(ref buffer, out var id, out var content))
                {
                    // corrId 0 nunca lo usa el cliente: [len=4][0] es la trama de cierre del host (conexion ociosa).
                    if (id == 0)
                    {
                        Publish(ref group);
                        if (content.IsEmpty) Retire();
                        continue;
                    }

                    var status = Framing.ReadStatus(content);
                    int length = (int)content.Length - Framing.StatusSize;

                    if (_coalesce && status is ResponseStatus.Success)
                    {
                        if (group.Body is not null && group.Id != id) Publish(ref group);

                        // Cota: cada trama restante trae >= 9 B de cabecera y aqui no se anade nada por item.
                        group.Body ??= ArrayPool<byte>.Shared.Rent(length + (int)buffer.Length);
                        group.Id = id;
                        content.Slice(Framing.StatusSize).CopyTo(group.Body.AsSpan(group.Length));
                        group.Length += length;
                        group.Count++;
                        continue;
                    }

                    Publish(ref group);

                    var body = ArrayPool<byte>.Shared.Rent(length);

                    content.Slice(Framing.StatusSize).CopyTo(body);

                    Deliver(id, new(status, body, length));
                }

                Publish(ref group);
                CompleteBatch();

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted || result.IsCanceled) break;
            }

            Fail(lost = new IOException($"Connection to {_remote} was closed by the server."));
        }
        catch (Exception ex)
        {
            // Lo ya reclamado llego entero: se entrega antes del fallo (Fail ya no puede tocarlo).
            CompleteBatch();
            Fail(lost = ex);
        }

        // Una vez por canal, ya fallado lo pendiente. Ni la trama de cierre (ociosidad: la siguiente llamada reconecta) ni la propia
        // liberacion son una perdida.
        if (_lost is not null && !_retired && !_disposing) _lost(lost);
    }

    private struct Group
    {
        public int Id, Length, Count;
        public byte[]? Body;
    }

    /// <summary>Un solo item sale como Success (unarias intactas); varios, como un Batch de items MemoryPack concatenados.</summary>
    private void Publish(ref Group group)
    {
        if (group.Body is not { } body) return;

        Deliver(group.Id, new(group.Count == 1 ? ResponseStatus.Success : ResponseStatus.Batch, body, group.Length));

        group = default;
    }

    private void Deliver(int id, Response response)
    {
        // Una respuesta sin destinatario pertenece a una llamada ya cancelada.
        bool overflow = false;
        bool delivered = Volatile.Read(ref _pending[id & SlotMask]) switch
        {
            StreamSink stream => stream.TryWrite(id, response, _maxStreamBufferBytes, out overflow),
            UnarySink sink => _continuations switch
            {
                ClientContinuations.PerRead => sink.TryClaim(id) && AddToBatch(sink, response),
                ClientContinuations.Inline => sink.TrySet(id, response, runAsync: false),
                _ => sink.TrySet(id, response),
            },
            _ => false,
        };

        if (!delivered) response.Dispose();
        if (overflow) CancelStream(id);
    }

    private bool AddToBatch(UnarySink sink, Response response)
    {
        (_batch ??= Interlocked.Exchange(ref _spareBatch, null) ?? new(this)).Add(sink, response);
        return true;
    }

    /// <summary>Fin de una lectura (PerRead): una respuesta sale como en Async; varias, en un unico work item que reanuda a cada llamante en linea.</summary>
    private void CompleteBatch()
    {
        if (_batch is not { Count: > 0 } batch) return;

        if (batch.Count == 1)
        {
            batch.SignalSingle();
            return;
        }

        _batch = null;
        batch.Dispatch();
    }

    /// <summary>
    /// Respuestas ya reclamadas de una lectura: sus llamantes continuan en linea, por turno. Progreso garantizado sin coste en el caso normal:
    /// un vigilante (un <see cref="Timer"/> por tanda, armado mientras se ejecuta) encola un ayudante si pasa <see cref="StallMs"/> sin que se
    /// empiece otro elemento, asi que un llamante que bloquea (incluso esperando otra llamada de esta misma tanda) solo retrasa al resto.
    /// </summary>
    private sealed class CompletionBatch : IThreadPoolWorkItem
    {
        // ponytail: resolucion del reloj del sistema (~15 ms); el retraso solo lo paga quien bloquea en su continuacion.
        private const int StallMs = 20;

        private readonly MultiplexedChannel _owner;
        private readonly Timer _watchdog;
        private (UnarySink Sink, Response Response)[] _items = new (UnarySink, Response)[16];
        public int Count;
        // Siguiente elemento a tomar; invocaciones encoladas o en curso (la ultima en salir recicla la tanda); ayudante encolado sin empezar;
        // inicio (TickCount64) del ultimo elemento empezado.
        private int _next, _running, _helperQueued;
        private long _progress;

        public CompletionBatch(MultiplexedChannel owner)
        {
            _owner = owner;
            _watchdog = new(static s => ((CompletionBatch)s!).Watch(), this, Timeout.Infinite, Timeout.Infinite);
        }

        public void Add(UnarySink sink, Response response)
        {
            if (Count == _items.Length) Array.Resize(ref _items, Count * 2);
            _items[Count++] = (sink, response);
        }

        public void SignalSingle()
        {
            var (sink, response) = _items[0];
            _items[0] = default;
            Count = 0;
            sink.Signal(response, runAsync: true);
        }

        /// <summary>Solo el lector, con la tanda completa: desde aqui la tanda es de los work items.</summary>
        public void Dispatch()
        {
            _progress = Environment.TickCount64;
            _running = 1;
            // Antes de encolar: el desarme de la ultima invocacion siempre llega despues (si no, quedaria un timer periodico huerfano).
            _watchdog.Change(StallMs, StallMs);
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        public void Execute()
        {
            Volatile.Write(ref _helperQueued, 0);

            int i;
            while ((i = Interlocked.Increment(ref _next) - 1) < Count)
            {
                Volatile.Write(ref _progress, Environment.TickCount64);
                var (sink, response) = _items[i];
                _items[i] = default;
                sink.Signal(response, runAsync: false);
            }

            if (Interlocked.Decrement(ref _running) != 0) return;

            _watchdog.Change(Timeout.Infinite, Timeout.Infinite);
            (Count, _next, _helperQueued) = (0, 0, 0);
            Volatile.Write(ref _owner._spareBatch, this);
        }

        /// <summary>
        /// Tanda atascada (quedan elementos y ninguno empezo en <see cref="StallMs"/>): un ayudante sigue con el resto. Solo se une mientras la
        /// tanda esta activa (<c>_running</c> &gt; 0); un tic tardio tras reciclarla no hace nada, y uno sobre la siguiente tanda solo ayuda.
        /// </summary>
        private void Watch()
        {
            if (Volatile.Read(ref _next) >= Count || Environment.TickCount64 - Volatile.Read(ref _progress) < StallMs) return;
            if (Interlocked.CompareExchange(ref _helperQueued, 1, 0) != 0) return;

            int running;
            do
            {
                running = Volatile.Read(ref _running);
                if (running == 0)
                {
                    Volatile.Write(ref _helperQueued, 0);
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _running, running + 1, running) != running);

            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    private void Fail(Exception ex)
    {
        Volatile.Write(ref _fault, ex);

        for (int i = 0; i < _pending.Length; i++)
        {
            var pending = Volatile.Read(ref _pending[i]);
            if (pending is StreamSink stream) stream.TryFail(ex);
            else (pending as UnarySink)?.TryFail(ex);
        }
    }

    /// <summary>
    /// Trama de cierre: el host cierra solo sin nada en curso, asi que lo pendiente aqui no se proceso. Se marca antes de barrer (ver
    /// SendRequestAsync) y cada llamada pendiente se reintenta en una conexion nueva.
    /// </summary>
    private void Retire()
    {
        _retired = true;

        var ex = Unprocessed();

        for (int i = 0; i < _pending.Length; i++)
        {
            var pending = Volatile.Read(ref _pending[i]);
            if (pending is StreamSink stream) stream.TryFail(ex);
            else (pending as UnarySink)?.TryFail(ex);
        }
    }

    private UnprocessedRequestException Unprocessed() => new($"Connection to {_remote} was closed before the request was processed.");

    private void EnsureSuccess(in Response response)
    {
        if (response.Status is not ResponseStatus.Success) throw ResponseError.Create(response.Status, _remote, response.Span);
    }

    public async ValueTask DisposeAsync()
    {
        _disposing = true;

        // El transporte puede estar ya cerrado (el remoto corto a mitad de un envio, o el TLS de QUIC fallo con escrituras pendientes): completar
        // intentaria volcar lo pendiente. Con un volcado aun en curso (p. ej. el de una llamada ya cancelada, con el par sin leer), SslStream
        // rechaza la escritura del cierre (NotSupportedException); el writer libera el flujo igualmente. Liberar no debe lanzar; lo pendiente
        // ya fallo a sus llamadas.
        try { await _writer.CompleteAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException or NotSupportedException or System.Security.Authentication.AuthenticationException) { }

        // Desbloquea el ReadAsync pendiente aunque el socket siga abierto; el lector se completa cuando el bucle ha salido.
        _reader.CancelPendingRead();
        try { await _readLoop.ConfigureAwait(false); } catch { }

        try { await _reader.CompleteAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException or System.Security.Authentication.AuthenticationException) { }
    }
}
