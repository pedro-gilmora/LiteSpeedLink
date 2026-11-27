using LiteSpeedLink.Partials.Tests;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>Salida del parcial de grains sobre el host generado (arnes Roslyn en memoria).</summary>
public class GeneratorTest
{
    const string Runtime = "SourceCrafter.LiteSpeedLink.Grains";

    static string Source(
        string contract = """
            ValueTask Add([GrainKey] long id, int n);
            int Get([GrainKey] long id);
            [Interleave] int Peek([GrainKey] long id);
            """,
        string grain = "[Grain]",
        string registration = "[Transient<ICounter, Counter>]",
        string impl = """
            public ValueTask Add(long id, int n) { total += n; return default; }
            public int Get(long id) => total;
            public int Peek(long id) => total;
            """,
        string hostBody = ";",
        string extra = "") => $$"""
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        public interface ICounter : IServiceUnit
        {
            {{contract}}
        }

        {{grain}}
        public sealed class Counter : ICounter
        {
            int total;
            {{impl}}
        }

        {{extra}}

        [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
        [ServiceProvider(exportTransients: true)]
        {{registration}}
        public partial class Host{{hostBody}}
        """;

    static PartialHarness.Result Run(string source) => PartialHarness.Run(source, null, Runtime);

    /// <summary>Texto del metodo manejador de <paramref name="op"/> (desde su firma hasta su llave de cierre).</summary>
    static string Handler(string host, string op)
    {
        var at = host.IndexOf(" __" + op + "_", StringComparison.Ordinal);
        Assert.True(at >= 0, "no handler for " + op + ":\n" + host);
        var start = host.LastIndexOf('\n', at) + 1;
        var end = host.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return host[start..(end + 6)];
    }

    static void NoErrors(PartialHarness.Result r) => Assert.True(r.Errors.Count == 0, string.Join("\n", r.Errors) + "\n" + r.Host);

    [Fact]
    public void GrainOperationsEnterTheTurn()
    {
        var r = Run(Source());

        NoErrors(r);
        Assert.Contains("__grains_Counter = new(900000, 30000)", r.Host);

        var add = Handler(r.Host, "Add");
        Assert.Contains(".EnterAsync(id, this,", add);
        Assert.Contains("true,", add);
        Assert.Contains("__grain.Grain.Add(", add);

        var peek = Handler(r.Host, "Peek");
        Assert.Contains(".EnterAsync(id, this,", peek);
        Assert.Contains("false,", peek);
    }

    [Fact]
    public void NonGrainUnitsAreUntouched()
    {
        var r = Run(Source(
            registration: "[Transient<ICounter, Counter>, Scoped<IEcho, Echo>]",
            extra: """
                public interface IEcho : IServiceUnit
                {
                    int Say(int value);
                }

                public sealed class Echo : IEcho
                {
                    public int Say(int value) => value;
                }
                """));

        NoErrors(r);
        Assert.DoesNotContain("EnterAsync", Handler(r.Host, "Say"));
        Assert.Contains("EnterAsync", Handler(r.Host, "Add"));
    }

    [Fact]
    public void NotOptedInIsIdentical()
    {
        var r = PartialHarness.RunNotOptedIn(Source());

        Assert.DoesNotContain("__grains_", r.Host);
    }

    static void Rejected(string source, string id)
    {
        var r = Run(source);

        Assert.True(r.HasDiagnostic(id), id + " expected:\n" + string.Join("\n", r.All));
        Assert.DoesNotContain("__grains_", r.Host);
    }

    [Fact]
    public void MissingKeyReportsLSLGR001() => Rejected(Source(contract: """
        ValueTask Add([GrainKey] long id, int n);
        int Get(long id);
        [Interleave] int Peek([GrainKey] long id);
        """), "LSLGR001");

    [Fact]
    public void MixedKeyTypesReportLSLGR002() => Rejected(Source(
        contract: """
            ValueTask Add([GrainKey] long id, int n);
            int Get([GrainKey] string id);
            [Interleave] int Peek([GrainKey] long id);
            """,
        impl: """
            public ValueTask Add(long id, int n) { total += n; return default; }
            public int Get(string id) => total;
            public int Peek(long id) => total;
            """), "LSLGR002");

    [Fact]
    public void ScopedRegistrationReportsLSLGR003() => Rejected(Source(registration: "[Scoped<ICounter, Counter>]"), "LSLGR003");

    [Fact]
    public void AsyncFactoryReportsLSLGR004() => Rejected(Source(
        registration: "[Transient<ICounter, Counter>(source: nameof(_CreateCounterAsync))]",
        hostBody: """

            {
                private static ValueTask<ICounter> _CreateCounterAsync() => new(new Counter());
            }
            """), "LSLGR004");

    [Fact]
    public void TokenKeyReportsLSLGR005() => Rejected(Source(
        contract: """
            ValueTask Add([GrainKey] long id, int n);
            int Get(long id, [GrainKey] CancellationToken token);
            [Interleave] int Peek([GrainKey] long id);
            """,
        impl: """
            public ValueTask Add(long id, int n) { total += n; return default; }
            public int Get(long id, CancellationToken token) => total;
            public int Peek(long id) => total;
            """), "LSLGR005");

    [Fact]
    public void ZeroTimeoutReportsLSLGR006() => Rejected(Source(grain: "[Grain(TurnTimeoutMs = 0)]"), "LSLGR006");

    [Fact]
    public void ReferenceKeyReportsLSLGR007() => Rejected(Source(
        contract: """
            ValueTask Add([GrainKey] Key id, int n);
            int Get([GrainKey] Key id);
            """,
        impl: """
            public ValueTask Add(Key id, int n) { total += n; return default; }
            public int Get(Key id) => total;
            """,
        extra: "public sealed class Key { public long Id { get; set; } }"), "LSLGR007");

    [Fact]
    public void ValueEqualityKeysAreAccepted()
    {
        foreach (var key in new[] { "RecordKey", "EquatableKey", "System.Guid" })
            NoErrors(Run(Source(
                contract: "int Get([GrainKey] " + key + " id);",
                impl: "public int Get(" + key + " id) => total;",
                extra: """
                    public sealed record RecordKey(long Id);
                    public sealed class EquatableKey : System.IEquatable<EquatableKey>
                    {
                        public bool Equals(EquatableKey? other) => other is not null;
                        public override bool Equals(object? obj) => Equals(obj as EquatableKey);
                        public override int GetHashCode() => 0;
                    }
                    """)));
    }

    [Fact]
    public void ReentrantGrainSkipsTheTurnEverywhere()
    {
        var r = Run(Source(grain: "[Grain(Reentrant = true)]"));

        NoErrors(r);

        foreach (var op in new[] { "Add", "Get", "Peek" })
        {
            var handler = Handler(r.Host, op);
            Assert.Contains(".EnterAsync(id, this,", handler);
            Assert.Contains(", false,", handler);
        }
    }

    [Fact]
    public void SameNamedContractsDoNotCollide()
    {
        var r = Run("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace A
            {
                public interface ICounter : IServiceUnit
                {
                    int Get([GrainKey] long id);
                }

                [Grain]
                public sealed class Counter : ICounter
                {
                    public int Get(long id) => 1;
                }
            }

            namespace B
            {
                public interface ICounter : IServiceUnit
                {
                    int Read([GrainKey] long id);
                }

                [Grain]
                public sealed class Counter : ICounter
                {
                    public int Read(long id) => 2;
                }
            }

            namespace Probe
            {
                [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
                [ServiceProvider(exportTransients: true)]
                [Transient<A.ICounter, A.Counter>, Transient<B.ICounter, B.Counter>]
                public partial class Host;
            }
            """);

        NoErrors(r);
        Assert.Contains("EnterAsync", Handler(r.Host, "Get"));
        Assert.Contains("EnterAsync", Handler(r.Host, "Read"));
    }
}
