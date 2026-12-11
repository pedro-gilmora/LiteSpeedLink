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

        [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
        [ServiceProvider]
        [Singleton<IContract, Contract>]
        public sealed partial class Host;
        """;

    const string Hop = "await global::System.Threading.Tasks.Task.Yield();";

    static string HostOf(string mark)
    {
        var r = GeneratorHarness.Run(Source.Replace("MARK", mark));
        r.Errors.Should().BeEmpty();
        return r.Sources.Single(s => s.Key.Contains("Host.host")).Value;
    }

    [Fact]
    public void UnmarkedHandlersEmitTheSameCode()
    {
        string plain = HostOf(""), marked = HostOf("[Blocking]");

        plain.Should().NotContain(Hop);
        Regex.Matches(marked, Regex.Escape(Hop)).Should().HaveCount(1);
        // El salto va en el handler de Slow, tras leer sus argumentos y antes de llamarlo.
        Regex.IsMatch(marked, @"__Slow_\w+\([^)]*\)[\s\S]*?" + Regex.Escape(Hop) + @"[\s\S]*?\.Slow\(").Should().BeTrue();
        // Quitando esa linea (y su linea en blanco) queda exactamente el host sin marcar.
        Regex.Replace(marked, @"[ \t]*" + Regex.Escape(Hop) + @"\r?\n(?:[ \t]*\r?\n)?", "").Should().Be(plain);
    }
}
