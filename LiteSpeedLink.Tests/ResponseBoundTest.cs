using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Quic;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Tests;

/// <summary>
/// Limites de respuesta: lo enmarcado que no cabe falla solo su llamada o su stream, sin cortar la conexion; lo sin longitud (QUIC dedicado)
/// llega entero; un valor de L2 que no cabe es un fallo de cache.
/// </summary>
public class ResponseBoundTest
{
    static CancellationToken Within(int ms = 5000) => new CancellationTokenSource(ms).Token;

    /// <summary>
    /// Cuerpo ya serializado mayor que <see cref="Framing.MaxResponseBody"/> (lo que responde el host con la respuesta de un [ServerCache] que
    /// no cabe): falla solo esa llamada. Antes llevaba una longitud invalida y el cliente cortaba la conexion con la llamada concurrente dentro.
    /// </summary>
    [Fact]
    public async Task ARawBodyOverTheLimitFailsOnlyItsCall()
    {
        using var server = Server.StartTcpServer(0, (op, ctx, _) => op == 0
            ? ctx.ReturnRawAsync(new byte[Framing.MaxResponseBody + 1])
            : ctx.ReturnAsync(ctx.Get<int>() + 1), () => { });
        await using var client = new TcpConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port));

        var failed = client.GetAsync<int, int>(0, 0, Within()).AsTask();
        var concurrent = client.GetAsync<int, int>(1, 41, Within()).AsTask();

        var error = await Record.ExceptionAsync(() => failed);
        error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("Execution failed");
        (await concurrent).Should().Be(42);
        (await client.GetAsync<int, int>(1, 9, Within())).Should().Be(10);
    }

    /// <summary>
    /// QUIC dedicado no tiene longitud: su respuesta cruda sin enmarcar llega entera aunque pase de <see cref="Framing.MaxResponseBody"/>, como
    /// la tipada del mismo tamano. El limite solo aplica a las respuestas enmarcadas (TCP, UDP y los lotes).
    /// </summary>
    [Fact]
    [RequiresPreviewFeatures]
    [SupportedOSPlatform("windows")]
    public async Task AnUnframedQuicRawBodyOverTheLimitIsServed()
    {
        if (!QuicListener.IsSupported) return;

        var cert = Constants.GetDevCert();
        var body = new byte[Framing.MaxResponseBody + 1];
        await using var server = await Server.StartQuicServerAsync(0, (op, ctx, _) => ctx.ReturnRawAsync(body), () => { }, cert);
        await using var client = new DnsEndPoint("localhost", server.LocalEndPoint.Port).AsQuicConnection(cert, unaryStreams: 0);

        (await client.GetRawAsync(0, 0, static (_, _) => { }, static (ReadOnlySpan<byte> raw) => raw.Length, Within())).Should().Be(Framing.MaxResponseBody + 1);
    }

    /// <summary>
    /// Un lote con un item de mas de <see cref="Framing.MaxResponseBody"/> bytes: su Failed termina el stream en el host. El productor no
    /// sigue (ni produce ni escribe mas, ni StreamEnd): antes el Failed del lote se descartaba y el productor corria hasta el final.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedBatchStopsItsStream(bool synchronous)
    {
        int afterFailure = 0;
        var producerEnded = new TaskCompletionSource();

        IEnumerable<byte[]> Sync()
        {
            try
            {
                yield return new byte[Framing.MaxResponseBody];
                for (int i = 0; i < 100; i++) { afterFailure++; yield return [1]; }
            }
            finally { producerEnded.TrySetResult(); }
        }

        async IAsyncEnumerable<byte[]> Async()
        {
            try
            {
                yield return new byte[Framing.MaxResponseBody];
                for (int i = 0; i < 100; i++) { afterFailure++; yield return [1]; }
            }
            finally { producerEnded.TrySetResult(); }
        }

        var input = new Pipe();
        var output = new Pipe();
        var serving = Server.ServePipeAsync(input.Reader, output.Writer,
            new DelegateRequestHandler((op, ctx, _) => synchronous ? ctx.EnumerateAsync(Sync()) : ctx.EnumerateAsync(Async())), default);

        await input.Writer.WriteAsync(TestFrames.Request(1, 0, Array.Empty<byte>()));
        await input.Writer.CompleteAsync();
        await serving.WaitAsync(TimeSpan.FromSeconds(5));
        await producerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        afterFailure.Should().Be(0, "el productor no se reanuda tras el lote fallido");

        var sent = new MemoryStream();
        await output.Reader.CopyToAsync(sent);
        var frames = new ReadOnlySequence<byte>(sent.ToArray());
        var statuses = new List<ResponseStatus>();
        while (Framing.TryReadFrame(ref frames, out int id, out var content))
        {
            id.Should().Be(1);
            statuses.Add(Framing.ReadStatus(content));
        }

        statuses.Should().Equal(new[] { ResponseStatus.Failed }, "un unico Failed: sin lotes ni StreamEnd detras");
    }

    /// <summary>
    /// Valor de L2 mayor que una respuesta: fallo de cache, no se sirve (el host ejecuta el handler y lo sobrescribe). Con exactamente
    /// <see cref="Framing.MaxResponseBody"/> bytes si se sirve.
    /// </summary>
    [Fact]
    public async Task AnL2ValueOverTheLimitIsAMiss()
    {
        (await DistributedServerCache.GetAsync(new FixedCache(new byte[Framing.MaxResponseBody + 1]), "key", Within())).Should().BeNull();
        (await DistributedServerCache.GetAsync(new FixedCache(new byte[Framing.MaxResponseBody]), "key", Within())).Should().HaveCount(Framing.MaxResponseBody);
    }

    static readonly byte[] SigningKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>Lo guardado pasa por la firma y vuelve igual; en el almacen hay tag ‖ valor.</summary>
    [Fact]
    public async Task ASignedCacheRoundTripsTheValue()
    {
        var store = new DictionaryCache();
        var cache = new SignedDistributedCache(store, SigningKey);

        await cache.SetAsync("key", "genuine"u8.ToArray(), new DistributedCacheEntryOptions(), Within());

        (await cache.GetAsync("key", Within())).Should().Equal("genuine"u8.ToArray());
        store.Entries["key"].Should().HaveCount(HMACSHA256.HashSizeInBytes + 7);
    }

    /// <summary>Un valor escrito en el almacen sin firma (lo que deja quien escribe directamente en Redis) es un fallo de cache.</summary>
    [Fact]
    public async Task ASignedCacheTurnsAForgedValueIntoAMiss()
    {
        var store = new DictionaryCache();
        var cache = new SignedDistributedCache(store, SigningKey);
        store.Entries["key"] = "forged value written straight into the store, with no tag"u8.ToArray();

        (await cache.GetAsync("key", Within())).Should().BeNull();
        cache.Get("key").Should().BeNull();
    }

    /// <summary>Un valor genuino con su tag y un byte del valor cambiado es un fallo de cache: el tag cubre el valor, no solo la clave.</summary>
    [Fact]
    public async Task ATamperedValueIsAMiss()
    {
        var store = new DictionaryCache();
        var cache = new SignedDistributedCache(store, SigningKey);
        await cache.SetAsync("key", "genuine"u8.ToArray(), new DistributedCacheEntryOptions(), Within());

        store.Entries["key"][HMACSHA256.HashSizeInBytes] ^= 0x01;

        (await cache.GetAsync("key", Within())).Should().BeNull();
    }

    /// <summary>Un valor firmado para una clave no vale para otra: la clave de L2 entra en la firma.</summary>
    [Fact]
    public void ASignedEntryMovedToAnotherKeyIsAMiss()
    {
        var store = new DictionaryCache();
        var cache = new SignedDistributedCache(store, SigningKey);
        cache.Set("a", "genuine"u8.ToArray(), new DistributedCacheEntryOptions());

        store.Entries["b"] = store.Entries["a"];

        cache.Get("a").Should().Equal("genuine"u8.ToArray());
        cache.Get("b").Should().BeNull();
    }

    /// <summary>Un valor almacenado sin tag completo no se puede verificar: fallo de cache (31 bytes, uno menos que el tag).</summary>
    [Fact]
    public void AStoredValueShorterThanTheTagIsAMiss()
    {
        var store = new DictionaryCache();
        var cache = new SignedDistributedCache(store, SigningKey);
        store.Entries["key"] = new byte[HMACSHA256.HashSizeInBytes - 1];

        cache.Get("key").Should().BeNull();
    }

    /// <summary>La clave de firma se valida en el limite: menos de 32 bytes no se acepta.</summary>
    [Fact]
    public void ASignedCacheRejectsAKeyUnder32Bytes()
    {
        var create = () => new SignedDistributedCache(new DictionaryCache(), new byte[HMACSHA256.HashSizeInBytes - 1]);

        create.Should().Throw<ArgumentException>();
    }

    /// <summary>Segundo nivel que sirve siempre el mismo valor: lo que deja un escritor ajeno en el almacen compartido.</summary>
    sealed class FixedCache(byte[] value) : IDistributedCache
    {
        public byte[]? Get(string key) => value;
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult<byte[]?>(value);
        public void Set(string key, byte[] bytes, DistributedCacheEntryOptions options) { }
        public Task SetAsync(string key, byte[] bytes, DistributedCacheEntryOptions options, CancellationToken token = default) => Task.CompletedTask;
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) { }
        public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    }

    /// <summary>Almacen en memoria sin firma: lo que escribe quien tenga acceso al almacen compartido.</summary>
    sealed class DictionaryCache : IDistributedCache
    {
        public Dictionary<string, byte[]> Entries { get; } = new();

        public byte[]? Get(string key) => Entries.GetValueOrDefault(key);
        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
        public void Set(string key, byte[] bytes, DistributedCacheEntryOptions options) => Entries[key] = bytes;
        public Task SetAsync(string key, byte[] bytes, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, bytes, options);
            return Task.CompletedTask;
        }
        public void Refresh(string key) { }
        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
        public void Remove(string key) => Entries.Remove(key);
        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }
}
