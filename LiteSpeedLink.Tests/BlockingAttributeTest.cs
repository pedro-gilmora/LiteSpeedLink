using System.Text.RegularExpressions;
using FluentAssertions;

namespace LiteSpeedLink.Tests;

/// <summary>PL-2: <c>[Blocking]</c> solo anade el salto al thread pool en el handler marcado; el resto del host generado no cambia.</summary>
public class BlockingAttributeTest
{
    const string Source = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public interface IContract : IServiceUnit
        {
            MARK int Slow(int value);
            int Echo(int value);
        }

        public sealed class Contract : IContract
        {
            public int Slow(int value) => value;
            public int Echo(int value) => value;
        }

        [HOST]
        [ServiceProvider]
        [Singleton<IContract, Contract>]
        public sealed partial class Host;
        """;

    const string Tcp = "ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)";
    const string Hop = "await global::System.Threading.Tasks.Task.Yield();";

    static string HostOf(string mark, string host = Tcp)
    {
        var r = GeneratorHarness.Run(Source.Replace("MARK", mark).Replace("HOST", host));
        r.Errors.Should().BeEmpty();
        return r.Sources.Single(s => s.Key.Contains("Host.host")).Value;
    }

    [Fact]
    public void UnmarkedHandlersEmitTheSameCode()
    {
        string plain = HostOf(""), marked = HostOf("[Blocking]");

        plain.Should().NotContain(Hop);
        Regex.Matches(marked, Regex.Escape(Hop)).Should().HaveCount(1);
        // El salto va dentro del handler de Slow (su definicion, no la llamada del despacho), tras leer sus argumentos y antes de llamarlo.
        int handler = Regex.Match(marked, @"ValueTask<[^\n]*> __Slow_\w+\(").Index, hop = marked.IndexOf(Hop, StringComparison.Ordinal);
        handler.Should().BePositive();
        hop.Should().BeGreaterThan(handler);
        marked.IndexOf(".Slow(", hop, StringComparison.Ordinal).Should().BePositive("the call comes after the hop");
        marked.IndexOf("__Echo_", handler, StringComparison.Ordinal).Should().BeGreaterThan(hop, "the hop is in Slow's handler, not Echo's");
        // Quitando esa linea (y su linea en blanco) queda exactamente el host sin marcar.
        Regex.Replace(marked, @"[ \t]*" + Regex.Escape(Hop) + @"\r?\n(?:[ \t]*\r?\n)?", "").Should().Be(plain);
    }

    // Memory ya ejecuta cada peticion en el thread pool: la marca no cambia nada (ni vuelve async el despacho sincrono del host).
    [Fact]
    public void AMemoryHostIgnoresTheMark() => HostOf("[Blocking]", "ServiceHost").Should().Be(HostOf("", "ServiceHost"));
}
