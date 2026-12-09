using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Client;

namespace LiteSpeedLink.Tests;

/// <summary>Cuerpos y valores de L2 acotados a una trama: lo que no cabe falla su llamada o es un fallo de cache, sin cortar la conexion.</summary>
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
    /// Valor de L2 mayor que una respuesta: fallo de cache, no se sirve (el host ejecuta el handler y lo sobrescribe). Con exactamente
    /// <see cref="Framing.MaxResponseBody"/> bytes si se sirve.
    /// </summary>
    [Fact]
    public async Task AnL2ValueOverTheLimitIsAMiss()
    {
        (await DistributedServerCache.GetAsync(new FixedCache(new byte[Framing.MaxResponseBody + 1]), "key", Within())).Should().BeNull();
        (await DistributedServerCache.GetAsync(new FixedCache(new byte[Framing.MaxResponseBody]), "key", Within())).Should().HaveCount(Framing.MaxResponseBody);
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
}
