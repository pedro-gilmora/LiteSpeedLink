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

    // ---- Replicadas (P2c2): Replicas en el [Grain] del contrato; el host arranca un GrainsNode y el cliente enruta por GrainRouter. ----

    const string Network = "SourceCrafter.LiteSpeedLink.Grains.Network";

    static string Replicated(
        string grain = "[Grain(Replicas = 3, Partitions = 16)]",
        string contract = """
            ValueTask Add([GrainKey] long id, int n);
            [Durable] ValueTask<long> AddAndGet([GrainKey] long id, int n);
            [Durable] long Get([GrainKey] long id);
            """,
        string impl = """
            public ValueTask Add(long id, int n) { State.Value += n; return default; }
            public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);
            public long Get(long id) => State.Value;
            """,
        string classGrain = "",
        string registration = "[Transient<ICounter, Counter>]",
        string stateType = "CounterState",
        bool withState = true,
        string bases = "",
        string extra = "") => $$"""
        using MemoryPack;
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;
        using SourceCrafter.LiteSpeedLink.Grains.Network;

        namespace Probe;

        {{grain}}
        public interface ICounter : IServiceUnit
        {
            {{contract}}
        }

        {{classGrain}}
        public sealed class Counter : ICounter{{(withState ? ", IGrainState<" + stateType + ">" : "")}}{{bases}}
        {
            public {{stateType}} State { get; set; } = new();
            {{impl}}
            {{(bases.Contains("IDisposable") ? "public void Dispose() { }" : "")}}
        }

        // Sin el generador de MemoryPack en el arnes: la implementacion que el emitiria, a mano.
        [MemoryPackable]
        public partial class CounterState : IMemoryPackable<CounterState>
        {
            public long Value;

            static void IMemoryPackFormatterRegister.RegisterFormatter() { }

            static void IMemoryPackable<CounterState>.Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref CounterState? value) =>
                writer.WriteUnmanaged(value!.Value);

            static void IMemoryPackable<CounterState>.Deserialize(ref MemoryPackReader reader, scoped ref CounterState? value) =>
                value = new() { Value = reader.ReadUnmanaged<long>() };
        }

        {{extra}}

        [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
        [ServiceProvider(exportTransients: true)]
        {{registration}}
        public partial class Host
        {
            private partial GrainsSetup ConfigureGrains() => throw new NotSupportedException();
        }

        [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ICounter>, ServiceProvider]
        public sealed partial class Link;
        """;

    static PartialHarness.Result RunReplicated(string source, bool network = true) =>
        network ? PartialHarness.Run(source, null, Runtime, Network) : PartialHarness.Run(source, null, Runtime);

    static string Generated(PartialHarness.Result r, string name) => r.Sources.Single(s => s.Key.Contains(name, StringComparison.Ordinal)).Value;

    /// <param name="contract">Regla del contrato: el cliente tampoco enruta. Las de la clase solo las ve el host (que no compila).</param>
    static void RejectedReplicated(string source, string id, bool network = true, bool contract = true)
    {
        var r = RunReplicated(source, network);

        Assert.True(r.HasDiagnostic(id), id + " expected:\n" + string.Join("\n", r.All));
        Assert.DoesNotContain(r.Sources.Keys, k => k.Contains("Host.grains", StringComparison.Ordinal));
        Assert.DoesNotContain("__grains_Start", r.Host);

        if (contract) Assert.DoesNotContain("GrainCallSite", string.Concat(r.Sources.Values));
    }

    [Fact]
    public void ReplicatedUnitGeneratesDispatcherAndRouter()
    {
        var r = RunReplicated(Replicated());

        NoErrors(r);

        var node = Generated(r, "Host.grains");
        Assert.Contains("GrainsNode.Create(__setup.Options, __setup.Certificate, __setup.ClusterCa, __setup.Raft, __setup.Host)", node);
        Assert.Contains("__node.AddUnit<long, __grains_Counter_Key, global::Probe.CounterState, __grains_Counter_State>(", node);
        Assert.Contains("new() { Partitions = 16, Replicas = 3 }, new() { DedupRetentionMs = 600000 }", node);
        // Indice op = orden ordinal de la firma (igual en host y cliente), con su [Durable].
        Assert.Contains("new(__grains_Counter_Add_0, false),", node);
        Assert.Contains("new(__grains_Counter_AddAndGet_1, true),", node);
        Assert.Contains("new(__grains_Counter_Get_2, true),", node);
        Assert.Contains("__state.State = __call.State;", node);
        Assert.Contains("__call.State = __state.State;", node);

        // Arranca antes de escuchar, se para si el servidor no arranca y en su onFinalize, antes de liberar el contenedor.
        Assert.Contains("provider.__grains_Start(cancelToken);", r.Host);
        Assert.Contains("() => provider.__grains_Stop(),", r.Host);
        Assert.Contains("catch\n        {\n            provider.__grains_Stop();\n            throw;", r.Host);
        Assert.Contains("NotSupportedException", Handler(r.Host, "Add"));
        Assert.DoesNotContain("GrainTable", r.Host);

        var routers = Generated(r, "Link.grains");
        Assert.Contains("public required global::SourceCrafter.LiteSpeedLink.Grains.Network.GrainsClient Grains", routers);
        Assert.Contains("value.Router<long, __grains_Counter_Key>(", routers);
        Assert.Contains(", 16, 3, new() { DedupRetentionMs = 600000 });", routers);
        Assert.Contains("CounterFailover", routers);

        // Con liberadores, el contenedor se libera despues de parar el nodo; un grain desechable se libera tras cada llamada.
        var disposable = RunReplicated(Replicated(registration: "[Transient<ICounter, Counter>, Singleton<Resource>]", bases: ", IDisposable",
            extra: "public sealed class Resource : IAsyncDisposable { public ValueTask DisposeAsync() => default; }"));
        NoErrors(disposable);
        Assert.Contains("() => { provider.__grains_Stop(); provider.DisposeAsync().GetAwaiter().GetResult(); }", disposable.Host);
        Assert.Contains("__call.State = __state.State;\n            ((global::System.IDisposable)__grain).Dispose();", Generated(disposable, "Host.grains"));

        // Cada operacion va por su GrainCallSite y conserva el camino directo de LSL (sin async).
        var client = string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value));
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, 0, false, __connection).GetRawAsync(", client);
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, 1, true, __connection).GetRawAsync(", client);
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, 2, true, __connection).GetRaw(", client);
        Assert.Contains("public global::System.Threading.Tasks.ValueTask<long> AddAndGetAsync(", client);
    }

    [Fact]
    public void NotReplicatedIsIdentical()
    {
        // Sin grains: host y cliente identicos a los de una compilacion sin el parcial.
        const string plain = """
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace Probe;

            public interface IEcho : IServiceUnit
            {
                int Say(int value);
                ValueTask<string> Name(string value);
            }

            public sealed class Echo : IEcho
            {
                public int Say(int value) => value;
                public ValueTask<string> Name(string value) => new(value);
            }

            [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider, Singleton<IEcho, Echo>]
            public partial class Host;

            [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IEcho>, ServiceProvider]
            public sealed partial class Link;
            """;

        var on = Run(plain);
        var off = PartialHarness.RunNotOptedIn(plain);

        NoErrors(on);
        Assert.Equal(off.Sources.OrderBy(s => s.Key), on.Sources.OrderBy(s => s.Key));

        // Un grain de un host (Replicas = 1, tambien en el contrato): sin nodo ni routers; el cliente identico.
        var p1 = Replicated(grain: "[Grain]", contract: "ValueTask Add([GrainKey] long id, int n);",
            impl: "public ValueTask Add(long id, int n) => default;", withState: false)
            .Replace("private partial GrainsSetup ConfigureGrains() => throw new NotSupportedException();", "");
        var grains = RunReplicated(p1);
        var plainClient = PartialHarness.RunNotOptedIn(p1);

        NoErrors(grains);
        Assert.Contains("EnterAsync", Handler(grains.Host, "Add"));
        Assert.DoesNotContain(grains.Sources.Keys, k => k.Contains(".grains", StringComparison.Ordinal));
        Assert.DoesNotContain("__grains_Start", grains.Host);
        Assert.Equal(plainClient.Sources.Where(s => s.Key.Contains("Link")).OrderBy(s => s.Key), grains.Sources.Where(s => s.Key.Contains("Link")).OrderBy(s => s.Key));
    }

    [Fact]
    public void BadReplicasReportsLSLGR008() => RejectedReplicated(Replicated(grain: "[Grain(Replicas = 2)]"), "LSLGR008");

    [Fact]
    public void ValueFromInputReportsLSLGR009() => RejectedReplicated(Replicated(
        contract: "ValueTask<long> Peek([GrainKey] long id);",
        impl: "public ValueTask<long> Peek(long id) => new(State.Value);"), "LSLGR009");

    [Fact]
    public void ReplicatedStreamReportsLSLGR010() => RejectedReplicated(Replicated(
        contract: "IAsyncEnumerable<long> Watch([GrainKey] long id, CancellationToken token);",
        impl: "public async IAsyncEnumerable<long> Watch(long id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { yield return State.Value; await Task.Yield(); }"),
        "LSLGR010");

    [Fact]
    public void MissingGrainStateReportsLSLGR011() => RejectedReplicated(Replicated(withState: false), "LSLGR011", contract: false);

    [Fact]
    public void DurableWithoutReplicationReportsLSLGR012()
    {
        Rejected(Source(contract: "[Durable] ValueTask Add([GrainKey] long id, int n);", impl: "public ValueTask Add(long id, int n) => default;"), "LSLGR012");

        // Tambien en una unidad que no es grain.
        var r = Run(Source(
            registration: "[Transient<ICounter, Counter>, Scoped<IEcho, Echo>]",
            extra: """
                public interface IEcho : IServiceUnit
                {
                    [Durable] int Say(int value);
                }

                public sealed class Echo : IEcho
                {
                    public int Say(int value) => value;
                }
                """));

        Assert.True(r.HasDiagnostic("LSLGR012"), string.Join("\n", r.All));
    }

    [Fact]
    public void InterleaveOrReentrantOnReplicatedReportsLSLGR013()
    {
        RejectedReplicated(Replicated(classGrain: "[Grain(Reentrant = true)]"), "LSLGR013", contract: false);
        RejectedReplicated(Replicated(contract: "[Interleave] ValueTask Add([GrainKey] long id, int n);", impl: "public ValueTask Add(long id, int n) => default;"), "LSLGR013");
    }

    [Fact]
    public void RefParameterOnReplicatedReportsLSLGR014() => RejectedReplicated(Replicated(
        contract: "[Durable] long Swap([GrainKey] long id, ref long value);",
        impl: "public long Swap(long id, ref long value) => value;"), "LSLGR014");

    [Fact]
    public void StateNotPackableReportsLSLGR015() => RejectedReplicated(Replicated(stateType: "PlainState", impl: """
        public ValueTask Add(long id, int n) => default;
        public ValueTask<long> AddAndGet(long id, int n) => new(n);
        public long Get(long id) => 0;
        """, extra: "public sealed class PlainState;"), "LSLGR015", contract: false);

    [Fact]
    public void KeyWithoutIEquatableReportsLSLGR016() => RejectedReplicated(Replicated(
        contract: "ValueTask Add([GrainKey] Key id, int n);",
        impl: "public ValueTask Add(Key id, int n) => default;",
        extra: "public readonly struct Key { public readonly long Id; }"), "LSLGR016");

    [Fact]
    public void MissingNetworkReportsLSLGR017() => RejectedReplicated(Replicated(), "LSLGR017", network: false);

    [Fact]
    public void ReplicasOnClassReportsLSLGR018() => RejectedReplicated(Replicated(classGrain: "[Grain(Replicas = 3)]"), "LSLGR018", contract: false);
}
