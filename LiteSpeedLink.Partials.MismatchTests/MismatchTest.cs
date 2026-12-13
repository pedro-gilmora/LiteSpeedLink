using LiteSpeedLink.Partials.Tests;

namespace LiteSpeedLink.Partials.MismatchTests;

public class MismatchTest
{
    const string Source = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public interface IContract : IServiceUnit
        {
            int Add(int a, int b);
        }

        public sealed class Impl : IContract
        {
            public int Add(int a, int b) => a + b;
        }

        [ServiceHost]
        [ServiceProvider]
        [Scoped<IContract, Impl>]
        public partial class Host;

        [ServiceClient]
        [ServiceUnit<IContract>]
        [ServiceProvider]
        public sealed partial class Client;
        """;

    [Fact]
    public void Mismatch_GivesSCLSL029_OnEveryContainer()
    {
        var r = PartialHarness.Run(Source);

        var diagnostics = r.All.Where(d => d.Id == "SCLSL029").ToList();

        Assert.Equal(2, diagnostics.Count);

        foreach (var d in diagnostics)
        {
            var message = d.GetMessage();

            Assert.Contains("TestMismatch", message);
            Assert.Contains("ContractVersion", message);
        }

        // Un diagnostico por contenedor: cada uno apunta a la declaracion de su propio Host o Client.
        var containers = diagnostics.Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)).Order().ToArray();

        Assert.Equal(new[] { "Client", "Host" }, containers);
    }
}
