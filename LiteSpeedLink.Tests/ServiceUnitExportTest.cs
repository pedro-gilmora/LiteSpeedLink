using FluentAssertions;

namespace LiteSpeedLink.Tests;

/// <summary>Solo los contratos <c>IServiceUnit</c> se exponen como RPC; las dependencias concretas no.</summary>
public class ServiceUnitExportTest
{
    [Fact]
    public void ConcreteSingletonIsNotExported()
    {
        var r = GeneratorHarness.Run("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace Probe;

            public interface IContract : IServiceUnit { int Op(int value); }

            public sealed class Store
            {
                public int Next(int id) => id + 1;
                void Hidden() { }
            }

            public sealed class Impl(Store store) : IContract { public int Op(int value) => store.Next(value); }

            [ServiceHost]
            [ServiceProvider]
            [Singleton<Store>]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        r.Errors.Should().BeEmpty();
        var host = r.Sources.Single(s => s.Key.Contains(".host")).Value;
        host.Should().Contain("IContract.Op").And.NotContain("Store.Next").And.NotContain("Store.Hidden");
    }

    /// <summary>Dos contratos con el mismo nombre corto (en namespaces distintos) en un mismo cliente y un mismo host compilan.</summary>
    [Fact]
    public void ContractsWithTheSameShortNameCompile()
    {
        var r = GeneratorHarness.Run("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace A
            {
                public interface ICounter : IServiceUnit { int Add(int value); }
                public sealed class Counter : ICounter { public int Add(int value) => value + 1; }
            }

            namespace B
            {
                public interface ICounter : IServiceUnit { int Put(int value); }
                public sealed class Counter : ICounter { public int Put(int value) => value + 2; }
            }

            namespace Probe
            {
                [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<A.ICounter>, ServiceUnit<B.ICounter>, ServiceProvider]
                public sealed partial class Link;

                [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider]
                [Singleton<A.ICounter, A.Counter>, Singleton<B.ICounter, B.Counter>]
                public sealed partial class Host;
            }
            """, new Dictionary<string, string> { ["build_property.TargetFramework"] = "net10.0-windows" });

        r.Errors.Select(e => e.Id + " " + e.GetMessage() + " @ " + e.Location.SourceTree?.FilePath).Should().BeEmpty();
        var units = string.Concat(r.Sources.Where(s => s.Key.Contains("Link.") && s.Key.Contains(".client")).Select(s => s.Value));
        units.Should().Contain("public A_ICounterClient A_ICounter").And.Contain("public B_ICounterClient B_ICounter")
            .And.NotContain("CounterClient Counter\n");
    }
}
