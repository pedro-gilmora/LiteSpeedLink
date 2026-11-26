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
    }
}
