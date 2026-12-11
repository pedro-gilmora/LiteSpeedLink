using System.Buffers;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;

namespace SourceCrafter.LiteSpeedLink.Client;

/// <summary>
/// Base comun de los transportes de flujo (TCP, UDS) sobre <see cref="MultiplexedChannel"/>: conexion diferida unica y
/// reenvio de llamadas. No extensible fuera del ensamblado (constructor <c>private protected</c>).
/// </summary>
public abstract class StreamConnection : IAsyncConnection, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private Task<MultiplexedChannel>? _connecting;
    private MultiplexedChannel? _channel;
    private Stream? _stream;
    // Cancela la conexion en curso (connect y handshake) al liberar; con _disposed bajo _gate, ninguna conexion se engancha despues.
    private readonly CancellationTokenSource _disposing = new();
    private bool _disposed;

    private readonly bool _coalesce;
    private readonly Func<long, int>? _maxMessageSize;
    private readonly ClientContinuations _continuations;
    private int _maxStreamBufferBytes;

    /// <summary>
    /// Limite aproximado de bytes en cola por stream; 0 desactiva el limite. Al excederlo se cancela el productor y, tras entregar
    /// lo ya recibido, el enumerador lanza <see cref="StreamBufferOverflowException"/>. No incluye el item en curso ni el transporte.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int MaxStreamBufferBytes
    {
        get => _maxStreamBufferBytes;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxStreamBufferBytes = value;
        }
    }

    /// <param name="coalesceStreams">Por defecto: el lector agrupa los items de stream de cada lectura en una sola entrega (sin espera ni cambio de cable).</param>
    /// <param name="maxMessageSize">Limite por operacion (<c>[MaxMessageSize]</c>) que emite el cliente generado; null = <see cref="Framing.DefaultMaxMessageSize"/>.</param>
    /// <param name="continuations">Donde se reanudan los llamantes unarios (<c>[ServiceClient(Continuations)]</c>).</param>
    private protected StreamConnection(bool coalesceStreams = true, Func<long, int>? maxMessageSize = null, ClientContinuations continuations = ClientContinuations.PerRead)
        => (_coalesce, _maxMessageSize, _continuations) = (coalesceStreams, maxMessageSize, continuations);

    /// <summary>
    /// Abre el flujo ya conectado (y autenticado, si aplica). <c>name</c> identifica al remoto en errores. <paramref name="token"/> se
    /// cancela al liberar la conexion: aborta el connect y el handshake, y quien abre libera lo que tenga a medias.
    /// </summary>
    private protected abstract Task<(Stream Stream, string Name)> OpenAsync(CancellationToken token);

    /// <summary>Cierra el recurso de transporte antes de liberar el canal.</summary>
    private protected abstract void Close();

    /// <summary>
    /// Cancela la conexion en curso y espera a que termine (si llego a abrirse, no se engancha y se libera); luego cierra el canal y
    /// el flujo. Las llamadas posteriores lanzan <see cref="ObjectDisposedException"/> en vez de reconectar.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task<MultiplexedChannel>? connecting;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            connecting = _connecting;
        }

        _disposing.Cancel();
        Close();
        if (connecting is not null)
        {
            try { await connecting.ConfigureAwait(false); }
            catch { /* Cancelada o fallida: ya libero lo suyo. */ }
        }

        // El flujo (y con el el socket) se libera aunque el canal falle al cerrarse.
        try
        {
            if (_channel is not null) await _channel.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_stream is not null) await _stream.DisposeAsync().ConfigureAwait(false);
            _disposing.Dispose();
        }
    }

    private protected ValueTask<MultiplexedChannel> GetChannelAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _channel) is { IsUsable: true } ready) return new(ready);

        // Una sola conexion en curso; si fallo, se cancelo o la ya abierta se cerro (trama de cierre del host, corte), la siguiente
        // llamada reconecta.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connecting is null or { IsFaulted: true } or { IsCanceled: true } || _connecting is { IsCompletedSuccessfully: true, Result.IsUsable: false })
                _connecting = ConnectAsync();
        }

        return new(_connecting.WaitAsync(token));
    }

    private async Task<MultiplexedChannel> ConnectAsync()
    {
        var (previous, previousStream) = (_channel, _stream);
        var (stream, name) = await OpenAsync(_disposing.Token).ConfigureAwait(false);

        // Liberada mientras se abria: el flujo nuevo no se engancha. Sin await entre la comprobacion y la asignacion, DisposeAsync (que
        // espera a esta tarea) ve el canal ya enganchado.
        bool attach;
        lock (_gate)
        {
            attach = !_disposed;
            if (attach) _stream = stream;
        }

        if (!attach)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(GetType().Name);
        }

        var channel = new MultiplexedChannel(PipeReader.Create(stream), Framing.CreateWriter(stream), name, _coalesce, _maxMessageSize,
            _reconnect ??= GetChannelAsync, _continuations, _lost ??= OnLost, _maxStreamBufferBytes);
        Volatile.Write(ref _channel, channel);

        // La anterior ya no admite llamadas y lo pendiente en ella ya fallo o se reintento aqui.
        if (previous is not null) _ = CloseAsync(previous, previousStream);

        return channel;
    }

    private Func<CancellationToken, ValueTask<MultiplexedChannel>>? _reconnect;
    private Action<Exception>? _lost;

    /// <summary>
    /// La conexion abierta se perdio (corte, reset, host caido o cerrado sin la trama de cierre), haya o no llamadas en curso: una vez
    /// por conexion abierta, desde su bucle de lectura y despues de fallar lo pendiente; la siguiente llamada reconecta. No se lanza al
    /// liberar esta conexion (salvo una perdida que coincida con la liberacion) ni tras la trama de cierre del host (ociosidad). Los
    /// handlers corren en el lector: no deben bloquear ni lanzar.
    /// </summary>
    public event Action<Exception>? ConnectionLost;

    private void OnLost(Exception ex)
    {
        if (!Volatile.Read(ref _disposed)) ConnectionLost?.Invoke(ex);
    }

    private static async Task CloseAsync(MultiplexedChannel channel, Stream? stream)
    {
        try
        {
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Ya cerrada por el remoto.
        }
    }

    // Canal ya conectado: se devuelve la llamada del canal sin maquina de estados propia (como EnumerateAsync).
    public ValueTask<TOut?> GetAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.GetAsync<TIn, TOut>(op, payload, true, token)
            : ConnectThenGetAsync<TIn, TOut>(op, payload, true, token);

    public ValueTask<TOut?> GetAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.GetAsync<byte, TOut>(op, default, false, token)
            : ConnectThenGetAsync<byte, TOut>(op, default, false, token);

    public ValueTask<TOut> GetRawAsync<TState, TOut>(long op, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token = default) =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.GetRawAsync(op, state, write, read, token)
            : ConnectThenGetRawAsync(op, state, write, read, token);

    public ValueTask SendAsync<TIn>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.SendAsync(op, payload, true, token)
            : ConnectThenSendAsync(op, payload, true, token);

    public ValueTask SendAsync(long op, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.SendAsync<byte>(op, default, false, token)
            : ConnectThenSendAsync<byte>(op, default, false, token);

    // Solo antes de conectar (una vez por conexion).
    private async ValueTask<TOut?> ConnectThenGetAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn? payload, bool hasPayload, CancellationToken token) =>
        await (await GetChannelAsync(token).ConfigureAwait(false)).GetAsync<TIn, TOut>(op, payload, hasPayload, token).ConfigureAwait(false);

    private async ValueTask<TOut> ConnectThenGetRawAsync<TState, TOut>(long op, TState state, Action<IBufferWriter<byte>, TState> write, RawReader<TOut> read, CancellationToken token) =>
        await (await GetChannelAsync(token).ConfigureAwait(false)).GetRawAsync(op, state, write, read, token).ConfigureAwait(false);

    private async ValueTask ConnectThenSendAsync<TIn>(long op, TIn? payload, bool hasPayload, CancellationToken token) =>
        await (await GetChannelAsync(token).ConfigureAwait(false)).SendAsync(op, payload, hasPayload, token).ConfigureAwait(false);

    public IAsyncEnumerable<TOut?> EnumerateAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn payload, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.EnumerateAsync<TIn, TOut>(op, payload, true, token)
            : ConnectThenEnumerateAsync<TIn, TOut>(op, payload, true, token);

    public IAsyncEnumerable<TOut?> EnumerateAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, CancellationToken token = default, [CallerMemberName] string name = "") =>
        Volatile.Read(ref _channel) is { IsUsable: true } channel
            ? channel.EnumerateAsync<byte, TOut>(op, default, false, token)
            : ConnectThenEnumerateAsync<byte, TOut>(op, default, false, token);

    /// <summary>Solo antes de conectar (una vez por conexion): despues el canal se devuelve directo, sin iterador intermedio.</summary>
    private async IAsyncEnumerable<TOut?> ConnectThenEnumerateAsync<TIn, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TOut>
        (long op, TIn? payload, bool hasPayload, [EnumeratorCancellation] CancellationToken token)
    {
        var channel = await GetChannelAsync(token).ConfigureAwait(false);
        await foreach (var item in channel.EnumerateAsync<TIn, TOut>(op, payload, hasPayload, token).ConfigureAwait(false))
            yield return item;
    }
}

/// <summary>El consumidor de un stream acotado no leyo antes de que su cola alcanzara el limite.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class StreamBufferOverflowException() : IOException("The stream's client buffer limit was exceeded.");
