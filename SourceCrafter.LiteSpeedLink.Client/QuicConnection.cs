using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace SourceCrafter.LiteSpeedLink.Client;

/// <summary>
/// Un stream bidireccional por RPC: el stream empareja peticion y respuesta, asi que no viaja
/// corrId. Peticion <c>[opId][cuerpo]</c> delimitada por FIN; respuestas <c>[len][estado][cuerpo]</c>.
/// </summary>
[RequiresPreviewFeatures]
[SupportedOSPlatform("windows")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class QuicConnection(QuicClientConnectionOptions options, int unaryStreams = QuicConnection.DefaultUnaryStreams, Func<long, int>? maxMessageSize = null) : IAsyncConnection, IAsyncDisposable
{
    /// <summary>Streams reutilizables para unarias (0 = un stream por llamada). Medido: -35% latencia, -69% memoria.</summary>
    public const int DefaultUnaryStreams = 4;

    /// <summary>Primer opId de un stream reutilizable: el servidor lo atiende como canal multiplexado (8 bytes una vez por stream).</summary>
    internal const long MuxMarker = int.MinValue;

    internal System.Net.Quic.QuicConnection? connection;
    private readonly SemaphoreSlim _init = new(1, 1);
    private readonly QuicConnection? _parent;

    private QuicConnection(QuicConnection parent) : this(parent.Options, 0, parent._maxMessageSize) => _parent = parent;

    private readonly Func<long, int>? _maxMessageSize = maxMessageSize;

    private QuicClientConnectionOptions Options => options;

    /// <summary>
    /// Vista con un stream propio por unaria sobre la misma conexion fisica (#14): evita el bloqueo de cabeza
    /// de linea del pool para respuestas grandes (PoC: gana desde ~1 MB). La emite el generador con [DedicatedStream].
    /// </summary>
    public QuicConnection Dedicated => field ??= _mux.Length == 0 ? this : new(this);
    // Unarias sobre N streams multiplexados; los streams del usuario siguen con stream propio (aislamiento QUIC).
    private readonly Task<MultiplexedChannel>?[] _mux = new Task<MultiplexedChannel>?[unaryStreams];
    private int _next;

    public async ValueTask DisposeAsync()
    {
        foreach (var t in _mux)
            if (t is { IsCompletedSuccessfully: true }) await t.Result.DisposeAsync().ConfigureAwait(false);
        if (connection is not null)
            await connection.DisposeAsync();
    }

    private ValueTask<MultiplexedChannel> GetMuxAsync(CancellationToken token)
    {
        var t = MuxTask();
        return t.IsCompletedSuccessfully ? new(t.Result) : new(t.WaitAsync(token));
    }

    private Task<MultiplexedChannel> MuxTask()
    {
        int i = (int)((uint)Interlocked.Increment(ref _next) % (uint)_mux.Length);
        var t = Volatile.Read(ref _mux[i]);
        // Tambien si el canal ya se cerro (trama de cierre del host, conexion QUIC caida): se abre otro stream, y otra conexion si hace falta.
        if (t is null or { IsFaulted: true } or { IsCanceled: true } or { IsCompletedSuccessfully: true, Result.IsUsable: false })
        {
            var created = OpenMuxAsync();
            var seen = Interlocked.CompareExchange(ref _mux[i], created, t);

            if (seen == t)
            {
                // El canal sustituido ya no lo usa nadie mas: su stream y su lector se liberan ya, no al recolectarlo.
                if (t is { IsCompletedSuccessfully: true }) _ = DisposeQuietlyAsync(t.Result);
                return created;
            }

            // Otra llamada lo sustituyo antes: el stream que abrio esta sobra (y si fallo al abrirse, su excepcion se observa).
            _ = created.ContinueWith(static c => { if (c.IsCompletedSuccessfully) _ = DisposeQuietlyAsync(c.Result); else _ = c.Exception; },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return seen!;
        }
        return t;

        static async Task DisposeQuietlyAsync(MultiplexedChannel channel)
        {
            try { await channel.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    private async Task<MultiplexedChannel> OpenMuxAsync()
    {
        var stream = await OpenStreamAsync(default).ConfigureAwait(false);
        var writer = PipeWriter.Create(stream);
        Framing.WriteOpId(writer.GetSpan(Framing.OpIdSize), MuxMarker);
        writer.Advance(Framing.OpIdSize);
        await writer.FlushAsync().ConfigureAwait(false);
        return new(PipeReader.Create(stream), writer, options.RemoteEndPoint.ToString()!, maxMessageSize: _maxMessageSize, reconnect: _reconnect ??= GetMuxAsync);
    }

    private Func<CancellationToken, ValueTask<MultiplexedChannel>>? _reconnect;

    /// <summary>
    /// Stream nuevo; si la conexion QUIC ya murio (ociosa, servidor reiniciado) se reconecta una vez: abrir un stream no envia nada.
    /// Antes la conexion muerta se quedaba para siempre y toda llamada posterior fallaba.
    /// </summary>
    private async ValueTask<QuicStream> OpenStreamAsync(CancellationToken token)
    {
        var conn = await TryInitializeAsync(token).ConfigureAwait(false);

        try
        {
            return await conn.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token).ConfigureAwait(false);
        }
        catch (QuicException)
        {
            (_parent ?? this).Reset(conn);
            conn = await TryInitializeAsync(token).ConfigureAwait(false);
            return await conn.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token).ConfigureAwait(false);
        }
    }

    private void Reset(System.Net.Quic.QuicConnection dead)
    {
        if (Interlocked.CompareExchange(ref connection, null, dead) == dead) _ = DisposeQuietlyAsync(dead);

        static async Task DisposeQuietlyAsync(System.Net.Quic.QuicConnection dead)
        {
            try { await dead.DisposeAsync().ConfigureAwait(false); }
            catch { }
        }
    }

    internal async ValueTask<System.Net.Quic.QuicConnection> TryInitializeAsync(CancellationToken token)
    {
        if (_parent is not null) return await _parent.TryInitializeAsync(token).ConfigureAwait(false);
        if (Volatile.Read(ref connection) is { } ready) return ready;

        await _init.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return connection ??= await System.Net.Quic.QuicConnection.ConnectAsync(options, token).ConfigureAwait(false);
        }
        finally
        {
            _init.Release();
        }
    }

    public async ValueTask<TOut?> GetAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "")
    {
        if (_mux.Length > 0) return await (await GetMuxAsync(token).ConfigureAwait(false)).GetAsync<TIn, TOut>(op, payload, true, token).ConfigureAwait(false);
        await using var call = await StartAsync(op, payload, true, token).ConfigureAwait(false);
        return await call.ReadValueAsync<TOut>(token).ConfigureAwait(false);
    }

    public async ValueTask<TOut?> GetAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, CancellationToken token = default, [CallerMemberName] string name = "")
    {
        if (_mux.Length > 0) return await (await GetMuxAsync(token).ConfigureAwait(false)).GetAsync<byte, TOut>(op, default, false, token).ConfigureAwait(false);
        await using var call = await StartAsync<byte>(op, default, false, token).ConfigureAwait(false);
        return await call.ReadValueAsync<TOut>(token).ConfigureAwait(false);
    }

    public async ValueTask SendAsync<TIn>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "")
    {
        if (_mux.Length > 0) { await (await GetMuxAsync(token).ConfigureAwait(false)).SendAsync(op, payload, true, token).ConfigureAwait(false); return; }
        await using var call = await StartAsync(op, payload, true, token).ConfigureAwait(false);
        await call.ReadValueAsync<byte>(token, expectBody: false).ConfigureAwait(false);
    }

    public async ValueTask<TOut> GetRawAsync<TState, TOut>(long op, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default)
    {
        if (_mux.Length > 0) return await (await GetMuxAsync(token).ConfigureAwait(false)).GetRawAsync(op, state, write, read, token).ConfigureAwait(false);
        await using var call = await StartAsync(op, new RawBody<TState>(state, write), true, token).ConfigureAwait(false);
        return await call.ReadRawAsync(read, token).ConfigureAwait(false);
    }

    public async ValueTask SendAsync(long op, CancellationToken token = default, [CallerMemberName] string name = "")
    {
        if (_mux.Length > 0)
        {
            await (await GetMuxAsync(token).ConfigureAwait(false))
                .SendAsync<byte>(op, default, false, token).ConfigureAwait(false); 
            return;
        }
        await using var call = await StartAsync<byte>(op, default, false, token).ConfigureAwait(false);
        await call.ReadValueAsync<byte>(token, expectBody: false).ConfigureAwait(false);
    }

    // Streams por el pool como las unarias; los largos o suscripciones van por Dedicated ([DedicatedStream]) para evitar HOL.
    public IAsyncEnumerable<TOut?> EnumerateAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "")
        => EnumerateCoreAsync<TIn, TOut>(op, payload, true, token);

    public IAsyncEnumerable<TOut?> EnumerateAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, CancellationToken token = default, [CallerMemberName] string name = "")
        => EnumerateCoreAsync<byte, TOut>(op, default, false, token);

    private IAsyncEnumerable<TOut?> EnumerateCoreAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn? payload, bool hasPayload, CancellationToken token)
    {
        if (_mux.Length == 0) return EnumerateDedicatedAsync<TIn, TOut>(op, payload, hasPayload, token);
        var mux = MuxTask();
        return mux.IsCompletedSuccessfully
            ? mux.Result.EnumerateAsync<TIn, TOut>(op, payload, hasPayload, token)
            : MuxThenEnumerateAsync<TIn, TOut>(mux, op, payload, hasPayload, token);
    }

    private static async IAsyncEnumerable<TOut?> MuxThenEnumerateAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (Task<MultiplexedChannel> mux, long op, TIn? payload, bool hasPayload, [EnumeratorCancellation] CancellationToken token)
    {
        var channel = await mux.WaitAsync(token).ConfigureAwait(false);
        await foreach (var item in channel.EnumerateAsync<TIn, TOut>(op, payload, hasPayload, token).ConfigureAwait(false))
            yield return item;
    }

    private async IAsyncEnumerable<TOut?> EnumerateDedicatedAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn? payload, bool hasPayload, [EnumeratorCancellation] CancellationToken token)
    {
        await using var call = await StartAsync(op, payload, hasPayload, token).ConfigureAwait(false);

        await foreach (var item in call.ReadStreamAsync<TOut>(token).ConfigureAwait(false))
            yield return item;
    }

    private async ValueTask<Call> StartAsync<TIn>(long op, TIn? payload, bool hasPayload, CancellationToken token)
    {
        var stream = await OpenStreamAsync(token).ConfigureAwait(false);

        try
        {
            var writer = PipeWriter.Create(stream, new(leaveOpen: true));

            Framing.WriteOpId(writer.GetSpan(Framing.OpIdSize), op);
            writer.Advance(Framing.OpIdSize);

            if (hasPayload)
            {
                try
                {
                    if (payload is IRawBody) ((IRawBody)payload).WriteTo(writer);
                    else Serialize(writer, payload);
                }
                catch (Exception ex) { throw new ArgumentException("Invalid parameters", ex); }
            }

            await writer.FlushAsync(token).ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
            stream.CompleteWrites();

            return new(stream, options.RemoteEndPoint.ToString()!);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Call(QuicStream stream, string remote) : IAsyncDisposable
    {
        private readonly PipeReader _reader = PipeReader.Create(stream);

        /// <summary>
        /// Respuesta unaria de exito sin longitud (<c>[Success][cuerpo]</c> hasta el FIN; una trama nunca empieza por 0, su longitud es >= 1).
        /// <c>true</c> si ya llego entera; si no, avanza el lector para seguir leyendo.
        /// </summary>
        private bool TryUnframed(in ReadResult result, out ReadOnlySequence<byte> body)
        {
            body = default;

            if (!result.IsCompleted)
            {
                _reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
                return false;
            }

            body = result.Buffer.Slice(Framing.StatusSize);
            return true;
        }

        public async ValueTask<TOut?> ReadValueAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>(CancellationToken token, bool expectBody = true)
        {
            while (true)
            {
                var result = await _reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;

                if (!buffer.IsEmpty && Framing.ReadStatus(buffer) is ResponseStatus.Success)
                {
                    if (!TryUnframed(result, out var body)) continue;

                    try { return expectBody ? Deserialize<TOut>(body) : default; }
                    finally { _reader.AdvanceTo(buffer.End); }
                }

                if (Framing.TryReadFrame(ref buffer, out var frame))
                {
                    try
                    {
                        EnsureSuccess(frame);
                        return expectBody ? Deserialize<TOut>(frame.Slice(Framing.StatusSize)) : default;
                    }
                    finally
                    {
                        _reader.AdvanceTo(buffer.Start);
                    }
                }

                if (result.IsCompleted) throw new IOException($"Stream to {remote} closed without response.");

                _reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }

        public async ValueTask<TOut> ReadRawAsync<TOut>(RawReader<TOut> read, CancellationToken token)
        {
            while (true)
            {
                var result = await _reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;

                if (!buffer.IsEmpty && Framing.ReadStatus(buffer) is ResponseStatus.Success)
                {
                    if (!TryUnframed(result, out var unframed)) continue;

                    try { return ReadBody(unframed, read); }
                    finally { _reader.AdvanceTo(buffer.End); }
                }

                if (Framing.TryReadFrame(ref buffer, out var frame))
                {
                    try
                    {
                        EnsureSuccess(frame);
                        return ReadBody(frame.Slice(Framing.StatusSize), read);
                    }
                    finally
                    {
                        _reader.AdvanceTo(buffer.Start);
                    }
                }

                if (result.IsCompleted) throw new IOException($"Stream to {remote} closed without response.");

                _reader.AdvanceTo(buffer.Start, buffer.End);
            }

            // Contiguo: se lee sobre el buffer del pipe; partido entre segmentos: buffer del pool.
            static TOut ReadBody(in ReadOnlySequence<byte> body, RawReader<TOut> read)
            {
                if (body.IsSingleSegment) return read(body.FirstSpan);

                var rented = ArrayPool<byte>.Shared.Rent((int)body.Length);
                try
                {
                    body.CopyTo(rented);
                    return read(rented.AsSpan(0, (int)body.Length));
                }
                finally { ArrayPool<byte>.Shared.Return(rented); }
            }
        }

        public async IAsyncEnumerable<TOut?> ReadStreamAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>([EnumeratorCancellation] CancellationToken token)
        {
            while (true)
            {
                var result = await _reader.ReadAsync(token).ConfigureAwait(false);
                var buffer = result.Buffer;

                while (Framing.TryReadFrame(ref buffer, out var frame))
                {
                    if (Framing.ReadStatus(frame) is ResponseStatus.StreamEnd) yield break;

                    if (Framing.ReadStatus(frame) is ResponseStatus.Batch)
                    {
                        // Lote: copia unica (el yield no puede retener el buffer del pipe) y items en orden.
                        int size = (int)frame.Length - Framing.StatusSize;
                        byte[] batch = ArrayPool<byte>.Shared.Rent(size);
                        frame.Slice(Framing.StatusSize).CopyTo(batch);
                        _reader.AdvanceTo(buffer.Start);

                        try
                        {
                            for (int offset = 0; offset < size;)
                            {
                                TOut? batchItem = default;
                                offset += Deserialize(batch.AsSpan(offset, size - offset), ref batchItem);
                                yield return batchItem;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(batch);
                        }

                        result = default;
                        goto NEXT;
                    }

                    EnsureSuccess(frame);

                    var item = Deserialize<TOut>(frame.Slice(Framing.StatusSize));

                    _reader.AdvanceTo(buffer.Start);

                    yield return item;

                    result = default;
                    goto NEXT;
                }

                if (result.IsCompleted) throw new IOException($"Stream to {remote} closed before end of stream.");

                _reader.AdvanceTo(buffer.Start, buffer.End);
            NEXT:;
            }
        }

        private void EnsureSuccess(in ReadOnlySequence<byte> frame)
        {
            if (Framing.ReadStatus(frame) is var status and not ResponseStatus.Success)
                throw ResponseError.Create(status, remote, frame.Slice(Framing.StatusSize));
        }

        public async ValueTask DisposeAsync()
        {
            // Consumir el FIN antes de cerrar: si no, QuicStream aborta la lectura y msquic
            // construye una QuicException con stack trace en cada llamada (~20 KB).
            if (stream.ReadsClosed.IsCompleted is false)
            {
                try
                {
                    ReadResult r;
                    while (!(r = await _reader.ReadAsync().ConfigureAwait(false)).IsCompleted) _reader.AdvanceTo(r.Buffer.End);
                }
                catch (Exception ex) when (ex is IOException or QuicException or OperationCanceledException) { }
            }

            await _reader.CompleteAsync().ConfigureAwait(false);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
