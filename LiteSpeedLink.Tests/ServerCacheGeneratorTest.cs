using FluentAssertions;

namespace LiteSpeedLink.Tests;

/// <summary>[ServerCache]: consulta/single-flight/guardado en el host generado y SCLSL017.</summary>
public class ServerCacheGeneratorTest
{
    const string Source = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public sealed class Trim : IPipeline<string>
        {
            public (ResponseStatus, string) Process(string input) => (ResponseStatus.Success, input.Trim());
        }

        public interface IContract : IServiceUnit
        {
            [ServerCache(5000, 16)] int Hit(int n);
            [ServerCache(5000)] System.Threading.Tasks.Task<string> EchoAsync(string s);
            [ServerCache(5000)] string Shout([ServerProcessor<Trim>] string s);
            [ServerCache(5000)] void Ping();
            [ServerCache(5000)] bool TryGet(int key, out string value);
            [ServerCache(0)] int Zero(int n);
            int Plain(int n);
        }

        public sealed class Impl : IContract
        {
            public int Hit(int n) => n;
            public System.Threading.Tasks.Task<string> EchoAsync(string s) => System.Threading.Tasks.Task.FromResult(s);
            public string Shout(string s) => s;
            public void Ping() { }
            public bool TryGet(int key, out string value) { value = ""; return true; }
            public int Zero(int n) => n;
            public int Plain(int n) => n;
        }

        [ServiceHost(ServiceConnectionType.CONN, AllowUntrustedPeers = true)]
        [ServiceProvider]
        [Singleton<Trim>]
        [Scoped<IContract, Impl>]
        public partial class Host;
        """;

    // Cuerpo del metodo generado para la operacion: desde su firma hasta su llave de cierre (nivel de clase).
    static string Case(string host, string method)
    {
        var start = host.IndexOf(" __" + method + "_");
        return host[start..host.IndexOf("\n    }\n", start)];
    }

    [Theory]
    [InlineData("Tcp", "await __context.ReturnRawAsync(__cached)")]
    [InlineData("Udp", "await __context.ReturnRawAsync(__cached)")]
    [InlineData("Memory", "__context.ReturnRaw(__cached)")]
    public void HostLooksUpSingleFlightsAndReturnsRawBytes(string conn, string rawReturn)
    {
        var r = GeneratorHarness.Run(Source.Replace("CONN", conn));

        r.Errors.Should().BeEmpty();
        var host = r.Sources.Single(s => s.Key.Contains(".host")).Value;

        // Un manager perezoso y un escritor de respuesta por metodo cacheado (Hit, EchoAsync, Shout).
        host.Split("LazyInitializer.EnsureInitialized(").Length.Should().Be(4);
        host.Should().Contain("new global::SourceCrafter.LiteSpeedLink.ServerCacheManager(5000, 16)")
            .And.Contain("new global::SourceCrafter.LiteSpeedLink.ServerCacheManager(5000, 1024)");
        host.Split("var __cacheKey = __context.Body;").Length.Should().Be(4);
        host.Split("__cache.TryLead(__cacheKey").Length.Should().Be(4);
        host.Should().Contain(rawReturn);

        var hit = Case(host, "Hit");
        hit.IndexOf("__cache.TryGet(__cacheKey").Should().BeLessThan(hit.IndexOf("__Req"), "sin processors se consulta antes de deserializar");
        hit.IndexOf(".Hit(").Should().BeLessThan(hit.IndexOf("__cache.Complete("));

        var shout = Case(host, "Shout");
        shout.IndexOf(".Process(").Should().BeLessThan(shout.IndexOf("__cache.TryGet("), "un acierto no se salta los param processors");

        Case(host, "Plain").Should().NotContain("__cache");
    }

    const string DistributedSource = """
        using Microsoft.Extensions.Caching.Distributed;
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public sealed partial record Query(int Sku, string Note);

        public interface IContract : IServiceUnit
        {
            [ServerCache(5000, Distributed = true)] int Hit(int n);
            [ServerCache(5000, Distributed = true)] string Quote([CacheKey(nameof(Query.Sku))] Query q);
            [ServerCache(5000)] int Local(int n);
        }

        public sealed class Impl : IContract
        {
            public int Hit(int n) => n;
            public string Quote(Query q) => q.Note;
            public int Local(int n) => n;
        }

        public sealed class L2 : IDistributedCache
        {
            public byte[]? Get(string key) => null;
            public System.Threading.Tasks.Task<byte[]?> GetAsync(string key, System.Threading.CancellationToken token = default) => System.Threading.Tasks.Task.FromResult<byte[]?>(null);
            public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { }
            public System.Threading.Tasks.Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, System.Threading.CancellationToken token = default) => System.Threading.Tasks.Task.CompletedTask;
            public void Refresh(string key) { }
            public System.Threading.Tasks.Task RefreshAsync(string key, System.Threading.CancellationToken token = default) => System.Threading.Tasks.Task.CompletedTask;
            public void Remove(string key) { }
            public System.Threading.Tasks.Task RemoveAsync(string key, System.Threading.CancellationToken token = default) => System.Threading.Tasks.Task.CompletedTask;
        }

        [ServiceHost(ServiceConnectionType.Memory)]
        [ServiceProvider]
        REGISTRATION
        [Scoped<IContract, Impl>]
        public partial class Host;
        """;

    [Theory]
    [InlineData("[Singleton<IDistributedCache, L2>]")]
    [InlineData("[Hosted<IDistributedCache>]")]
    public void DistributedLeaderConsultsL2BeforeTheHandlerAndStoresAfter(string registration)
    {
        var r = GeneratorHarness.Run(DistributedSource.Replace("REGISTRATION", registration));

        r.Errors.Should().BeEmpty();
        var host = r.Sources.Single(s => s.Key.Contains(".host")).Value;

        var hit = Case(host, "Hit");
        int lead = hit.IndexOf("__cache.TryLead("), get = hit.IndexOf("DistributedServerCache.GetAsync("),
            call = hit.IndexOf(".Hit("), set = hit.IndexOf("DistributedServerCache.SetAsync("), complete = hit.IndexOf("__cache.Complete(");
        lead.Should().BePositive();
        get.Should().BeGreaterThan(lead, "solo el lider del single-flight consulta L2");
        call.Should().BeGreaterThan(get);
        set.Should().BeGreaterThan(call).And.BeLessThan(complete, "la escritura en L2 se espera antes de responder");
        hit.Should().Contain("DistributedServerCache.Key(").And.Contain("__context.Body");
        if (registration.Contains("Hosted")) hit.Should().Contain("IHostedProvider<global::Microsoft.Extensions.Caching.Distributed.IDistributedCache>)this).GetHostedService()");

        // Con [CacheKey], la clave de L2 son los bytes de la clave tipada, no los de la peticion.
        Case(host, "Quote").Should().Contain("DistributedServerCache.Key(").And.Contain("__L2Key");
        Case(host, "Local").Should().NotContain("DistributedServerCache");
    }

    [Fact]
    public void DistributedWithoutABackendIsACompileError()
    {
        var r = GeneratorHarness.Run(DistributedSource.Replace("REGISTRATION", ""));

        r.All.Where(d => d.Id == "SCLSL030").Select(d => d.GetMessage()).Should().HaveCount(2)
            .And.OnlyContain(m => m.Contains("IDistributedCache"));
    }

    [Fact]
    public void IgnoredCachesWarn()
    {
        var r = GeneratorHarness.Run(Source.Replace("CONN", "Tcp"));

        r.Errors.Should().BeEmpty();
        var ignored = r.All.Where(d => d.Id == "SCLSL017").Select(d => d.GetMessage()).ToList();
        ignored.Should().HaveCount(3);
        ignored.Should().Contain(m => m.Contains("'Ping'") && m.Contains("command"))
            .And.Contain(m => m.Contains("'TryGet'") && m.Contains("out/ref"))
            .And.Contain(m => m.Contains("'Zero'") && m.Contains("positive"));
    }
}
