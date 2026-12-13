using System.Text.RegularExpressions;

using LiteSpeedLink.Partials.Tests;

using Microsoft.CodeAnalysis;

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

        // Sin Storage: ni activacion persistente ni archivo .persistence.
        Assert.DoesNotContain("_Activate", r.Host);
        Assert.DoesNotContain(r.Sources.Keys, k => k.Contains(".persistence", StringComparison.Ordinal));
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

    // Una unidad [Grain] sin operaciones no tiene clave que enrutar: no genera tabla (antes salia "GrainTable<, ...>", un error de
    // compilacion dentro del codigo generado).
    [Fact]
    public void GrainWithoutOperationsCompiles()
    {
        var r = Run(Source(contract: "", impl: ""));

        NoErrors(r);
        Assert.DoesNotContain("GrainTable<,", r.Host);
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

    const string TcpHost = "[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]";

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
        string extra = "",
        string host = TcpHost) => $$"""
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
        public sealed class Counter : {{(withState ? "Grain<" + stateType + ">, " : "")}}ICounter{{bases}}
        {
            {{(withState ? "" : "public " + stateType + " State { get; set; } = new();")}}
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

        {{(host.Length == 0 ? "" : host + "\n[ServiceProvider(exportTransients: true)]\n" + registration + "\npublic partial class Host\n{\n    private partial GrainsSetup ConfigureGrains() => throw new NotSupportedException();\n}")}}

        [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ICounter>, ServiceProvider]
        public sealed partial class Link;
        """;

    static PartialHarness.Result RunReplicated(string source, bool network = true) =>
        network ? PartialHarness.Run(source, null, Runtime, Network) : PartialHarness.Run(source, null, Runtime);

    /// <summary>
    /// Un cliente cuyas unidades van todas al cluster se crea sin host, puerto ni certificado de LSL (<c>new Link { Grains = grains }</c>),
    /// en cualquier transporte; con una unidad de LSL sin enrutar conserva su constructor.
    /// </summary>
    [Theory]
    [InlineData("[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual)")]
    [InlineData("[ServiceClient(ServiceConnectionType.Local)")]
    [InlineData("[ServiceClient(ServiceConnectionType.Udp)")]
    [InlineData("[ServiceClient(ServiceConnectionType.Quic)")]
    public void AClientWhoseUnitsAllGoToTheClusterNeedsNoLslEndpoint(string client)
    {
        const string use = "static class Use { public static Link Make(GrainsClient grains) => new Link { Grains = grains }; }";
        var r = RunReplicated(Replicated(extra: use).Replace("[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None)", client));

        NoErrors(r);
        Assert.DoesNotContain("public Link(", Generated(r, "Probe.Link.client"));

        var mixed = RunReplicated(Replicated(extra: """
            public interface IPlain : IServiceUnit { int Echo(int value); }
            static class Use { public static Link Make(GrainsClient grains) => new Link("localhost", 5000) { Grains = grains }; }
            """).Replace("ServiceUnit<ICounter>", "ServiceUnit<ICounter>, ServiceUnit<IPlain>"));

        NoErrors(mixed);
        Assert.Contains("public Link(string hostname, int port)", Generated(mixed, "Probe.Link.client"));
    }

    static string Generated(PartialHarness.Result r, string name) => r.Sources.Single(s => s.Key.Contains(name, StringComparison.Ordinal)).Value;

    /// <param name="contract">Regla del contrato: el cliente tampoco enruta. Las de la clase solo las ve el host (que no compila).</param>
    static void RejectedReplicated(string source, string id, bool network = true, bool contract = true)
    {
        var r = RunReplicated(source, network);

        Assert.True(r.HasDiagnostic(id), id + " expected:\n" + string.Join("\n", r.All));
        Assert.DoesNotContain(r.Sources.Keys, k => k.Contains("Host.grains", StringComparison.Ordinal));
        Assert.DoesNotContain("StartGrainsAsync", r.Host);

        if (contract) Assert.DoesNotContain("GrainCallSite", string.Concat(r.Sources.Values));
    }

    [Fact]
    public void ReplicatedUnitGeneratesDispatcherAndRouter()
    {
        var r = RunReplicated(Replicated());

        NoErrors(r);

        var node = Generated(r, "Host.grains");
        Assert.Contains("GrainsNode.Create(__setup.Options, __setup.Certificate, __setup.ClusterCa, __setup.Raft, __setup.Host, __setup.Logger, __setup.OtherClusterCas)", node);
        Assert.Contains("__node.AddUnit<long, __grains_Counter_Key, global::Probe.CounterState, __grains_Counter_State>(", node);
        Assert.Contains("new() { Partitions = 16, Replicas = 3, Durability = global::SourceCrafter.LiteSpeedLink.GrainDurability.LocalLog }, new() { DedupRetentionMs = 600000 }", node);
        // P4d: restauracion (solo si el setup la pide) y subida, entre las unidades y el arranque.
        Assert.Matches(@"(?s)AddUnit<.*if \(__setup\.RestoreSnapshots\) await __node\.RestoreSnapshotsAsync\(__snapshots\).*__node\.ExportSnapshotsTo\(__snapshots, .*__node\.StartAsync\(token\)", node);
        // (id de operacion de LSL, handler, [Durable]); las constantes de id las escribe WriteMembers en el host.
        Assert.Contains("new(__grains_Counter_Add_0_Id, __grains_Counter_Add_0, false),", node);
        Assert.Contains("new(__grains_Counter_AddAndGet_1_Id, __grains_Counter_AddAndGet_1, true),", node);
        Assert.Contains("new(__grains_Counter_Get_2_Id, __grains_Counter_Get_2, true),", node);
        Assert.Contains("__state.State = __call.State;", node);
        Assert.Contains("__call.State = __state.State;", node);

        // Arranca antes de escuchar, se para si el servidor no arranca y en su onFinalize, antes de liberar el contenedor.
        AssertLifecycle(r.Host);
        Assert.Contains("public async global::System.Threading.Tasks.Task StartGrainsAsync(global::System.Threading.CancellationToken token = default)", node);
        Assert.Contains("public async global::System.Threading.Tasks.Task StopGrainsAsync()", node);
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
        Assert.Contains("    provider.StopGrainsAsync().GetAwaiter().GetResult();\n                    }\n                    finally\n                    {\n                        provider.DisposeAsync().GetAwaiter().GetResult();\n", disposable.Host);
        Assert.Contains("__call.State = __state.State;\n            ((global::System.IDisposable)__grain).Dispose();", Generated(disposable, "Host.grains"));

        // Cada operacion va por su GrainCallSite y conserva el camino directo de LSL (sin async).
        var client = string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value));
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, false, __connection).GetRawAsync(", client);
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, true, __connection).GetRawAsync(", client);
        Assert.Contains("GrainCallSite.Of(__provider.__grains_Counter, id, true, __connection).GetRaw(", client);
        Assert.Contains("public global::System.Threading.Tasks.ValueTask<long> AddAndGetAsync(", client);

        // La clave viaja una vez, en la cabecera del router: el escritor de la peticion no la repite (__p0 es la clave en todas las
        // operaciones del contrato) y el host lee los args sin ella.
        Assert.DoesNotContain("__w.WriteUnmanaged(__p0);", client);
        Assert.Contains("__w.WriteUnmanaged(__p1);", client);
        Assert.DoesNotContain("_ = __r.ReadUnmanaged<long>();", node);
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
        Assert.DoesNotContain("StartGrainsAsync", grains.Host);
        // Start: la tabla drena sus llamadas en onFinalize, antes de liberar el contenedor si este es liberable (orden de liberacion de P1).
        Assert.Matches(@"\(\) =>\n\s*\{\n(\s*try\n\s*\{\n)?\s*provider\.__grains_Counter\.DisposeAsync\(\)\.GetAwaiter\(\)\.GetResult\(\);", grains.Host);
        Assert.Equal(plainClient.Sources.Where(s => s.Key.Contains("Link")).OrderBy(s => s.Key), grains.Sources.Where(s => s.Key.Contains("Link")).OrderBy(s => s.Key));
    }

    // ---- Colocadas (G2): Replicas = 1 con [GrainCluster]; el host sirve la unidad tambien por su GrainsNode y el cliente va al dueno. ----

    static string PlacedSource(
        string grain = "[Grain(Partitions = 32)]",
        string contract = """
            ValueTask<long> Add([GrainKey] long id, int n);
            int Get([GrainKey] long id);
            [Interleave] ValueTask TouchAsync([GrainKey] long id, CancellationToken token);
            """,
        string impl = """
            public ValueTask<long> Add(long id, int n) => new(State.Value += n);
            public int Get(long id) => (int)State.Value;
            public ValueTask TouchAsync(long id, CancellationToken token) => default;
            """,
        string classGrain = "",
        bool host = true,
        bool client = true)
    {
        var source = Replicated(grain: grain, contract: contract, impl: impl, classGrain: classGrain, withState: false, host: TcpHost + (host ? "\n[GrainCluster]" : ""));
        if (!host) source = source.Replace("private partial GrainsSetup ConfigureGrains() => throw new NotSupportedException();", "");
        return client ? source.Replace("public sealed partial class Link;", "[GrainCluster]\npublic sealed partial class Link;") : source;
    }

    [Fact]
    public void PlacedUnitIsServedByTheNodeAndRoutedToItsOwner()
    {
        var r = RunReplicated(PlacedSource());

        NoErrors(r);

        // Host: la operacion LSL entra en la tabla como en un host; el nodo sirve ademas la unidad por id, en la misma tabla.
        Assert.Contains("__grains_Counter = new(900000, 30000)", r.Host);
        Assert.Contains(".EnterAsync(id, this,", Handler(r.Host, "Add"));
        AssertLifecycle(r.Host);

        var node = Generated(r, "Host.grains");
        Assert.Contains("GrainsNode.Create(__setup.Options, __setup.Certificate, __setup.ClusterCa, __setup.Raft, __setup.Host, __setup.Logger, __setup.OtherClusterCas)", node);
        Assert.Contains("__node.AddPlacedUnit(", node);
        Assert.Contains("new(__grains_Counter_Add_0_Id, __grains_Counter_Add_0),", node);
        Assert.Contains("new(__grains_Counter_Get_1_Id, __grains_Counter_Get_1),", node);
        Assert.Contains("new(__grains_Counter_TouchAsync_2_Id, __grains_Counter_TouchAsync_2),", node);
        Assert.DoesNotContain("AddUnit<", node);
        Assert.Contains("private const int __grains_Counter_Add_0_Id = ", r.Host);

        Assert.Contains("using var __grain = await __grains_Counter.EnterAsync(__a.Item1, this, static __h => __h.Counter, true, default).ConfigureAwait(false);", node);
        Assert.Contains("var __result = await __grain.Grain.Add(__a.Item1, __a.Item2).ConfigureAwait(false);", node);
        Assert.Contains("PlacedReply.Of(__result, static (__o, __v) => __grains_Counter_Add_0_Out(__o, __v));", node);
        Assert.Contains("var __result = __grain.Grain.Get(__a);", node);
        // [Interleave] entra sin el turno exclusivo; el token del grain es default y una operacion sin resultado responde Empty.
        Assert.Contains("__grains_Counter.EnterAsync(__a, this, static __h => __h.Counter, false, default)", node);
        Assert.Contains("await __grain.Grain.TouchAsync(__a, default).ConfigureAwait(false);\n        return global::SourceCrafter.LiteSpeedLink.Grains.Network.PlacedReply.Empty;", node);

        // Cliente: un router colocado por unidad (sin liberar ni Failover) y cada operacion por su PlacedCallSite.
        var routers = Generated(r, "Link.grains");
        Assert.Contains("public required global::SourceCrafter.LiteSpeedLink.Grains.Network.GrainsClient Grains", routers);
        Assert.Contains("private global::SourceCrafter.LiteSpeedLink.Grains.Network.PlacedRouter<long, __grains_Counter_Key> __grains_Counter = null!;", routers);
        Assert.Matches(@"__grains_Counter = value\.Placed<long, __grains_Counter_Key>\(\d+, 32\);", routers);
        Assert.DoesNotContain("Failover", routers);

        var link = string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value));
        Assert.Contains("PlacedCallSite.Of(__provider.__grains_Counter, id, __connection).GetRawAsync(", link);
        Assert.Contains("PlacedCallSite.Of(__provider.__grains_Counter, id, __connection).GetRaw(", link);
        Assert.DoesNotContain("GrainCallSite", link);
    }

    [Fact]
    public void PlacementIsOptInPerContainer()
    {
        var none = RunReplicated(PlacedSource(host: false, client: false));
        var hostOnly = RunReplicated(PlacedSource(client: false));
        var clientOnly = RunReplicated(PlacedSource(host: false));

        NoErrors(none);
        NoErrors(hostOnly);
        NoErrors(clientOnly);

        // Sin [GrainCluster] en el cliente, su salida es la de P1 (sin GrainsClient); sin el en el host, la del host tampoco cambia.
        static IEnumerable<KeyValuePair<string, string>> Of(PartialHarness.Result r, bool link) =>
            r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal) == link).OrderBy(s => s.Key);

        Assert.Equal(Of(none, link: true), Of(hostOnly, link: true));
        Assert.Equal(Of(none, link: false), Of(clientOnly, link: false));
        Assert.DoesNotContain(none.Sources.Keys, k => k.Contains(".grains", StringComparison.Ordinal));
    }

    [Fact]
    public void PlacedGrainOnlyOnItsClassReportsLSLGR025() =>
        RejectedReplicated(PlacedSource(grain: "", classGrain: "[Grain]", client: false), "LSLGR025", contract: false);

    [Fact]
    public void PlacedStreamReportsLSLGR026() => RejectedReplicated(PlacedSource(
        contract: "IAsyncEnumerable<long> Watch([GrainKey] long id, CancellationToken token);",
        impl: "public async IAsyncEnumerable<long> Watch(long id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { yield return State.Value; await Task.Yield(); }"),
        "LSLGR026");

    [Fact]
    public void BadReplicasReportsLSLGR008() => RejectedReplicated(Replicated(grain: "[Grain(Replicas = 2)]"), "LSLGR008");

    [Fact]
    public void ValueFromInputReportsLSLGR009() => RejectedReplicated(Replicated(
        contract: "ValueTask<long> Peek([GrainKey] long id);",
        impl: "public ValueTask<long> Peek(long id) => new(State.Value);"), "LSLGR009");

    // P3c: una lectura [ReadOnly] devuelve valor sin ser [Durable]; host y cliente la emiten con su antiguedad.
    [Fact]
    public void ReadOnlyIsEmittedOnHostAndClient()
    {
        var r = RunReplicated(Replicated(
            contract: """
                ValueTask Add([GrainKey] long id, int n);
                [ReadOnly] ValueTask<long> Peek([GrainKey] long id);
                [ReadOnly(MaxStalenessMs = 2000)] long Stale([GrainKey] long id);
                """,
            impl: """
                public ValueTask Add(long id, int n) { State.Value += n; return default; }
                public ValueTask<long> Peek(long id) => new(State.Value);
                public long Stale(long id) => State.Value;
                """));
        NoErrors(r);
        string all = string.Concat(r.Sources.Values);
        Assert.Contains("_Peek_1, false, ReadOnly: true, MaxStalenessMs: 0)", all);
        Assert.Contains("_Stale_2, false, ReadOnly: true, MaxStalenessMs: 2000)", all);
        Assert.Contains("GrainCallSite.OfRead(", all);
        Assert.Contains(", 2000, ", all);
    }

    [Theory]
    [InlineData("[ReadOnly, Durable] ValueTask<long> Peek([GrainKey] long id);", "public ValueTask<long> Peek(long id) => new(State.Value);")]
    [InlineData("[ReadOnly] ValueTask Peek([GrainKey] long id);", "public ValueTask Peek(long id) => default;")]
    [InlineData("[ReadOnly(MaxStalenessMs = -1)] long Peek([GrainKey] long id);", "public long Peek(long id) => State.Value;")]
    public void BadReadOnlyReportsLSLGR029(string contract, string impl) => RejectedReplicated(Replicated(contract: contract, impl: impl), "LSLGR029");

    [Fact]
    public void ReadOnlyWithoutReplicationReportsLSLGR028() =>
        Rejected(Source(contract: "[ReadOnly] ValueTask<long> Peek([GrainKey] long id);", impl: "public ValueTask<long> Peek(long id) => default;"), "LSLGR028");

    [Fact]
    public void ReplicatedStreamReportsLSLGR010() => RejectedReplicated(Replicated(
        contract: "IAsyncEnumerable<long> Watch([GrainKey] long id, CancellationToken token);",
        impl: "public async IAsyncEnumerable<long> Watch(long id, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { yield return State.Value; await Task.Yield(); }"),
        "LSLGR010");

    [Fact]
    public void ReplicatedEventStreamGeneratesClientAndHost()
    {
        var r = RunReplicated(Replicated(
            stateType: "CounterState, long",
            contract: """
                ValueTask Add([GrainKey] long id, int n);
                [Durable] IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id, CancellationToken token);
                """,
            impl: """
                public ValueTask Add(long id, int n) { Publish(n); return default; }
                public IAsyncEnumerable<GrainEvent<long>> Watch(long id, CancellationToken token) => Subscription();
                """));
        NoErrors(r);
        Assert.Contains("Stream: true", Generated(r, "Host.grains"));
        Assert.Contains("GrainStreamCallSite.Of<", string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value)));
    }

    [Fact]
    public void ReplicatedEventStreamWithoutTokenGeneratesClientAndHost()
    {
        var r = RunReplicated(Replicated(
            stateType: "CounterState, long",
            contract: "IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id);",
            impl: "public IAsyncEnumerable<GrainEvent<long>> Watch(long id) => Subscription();"));
        NoErrors(r);
        Assert.Contains("Stream: true", Generated(r, "Host.grains"));
        Assert.Contains("GrainStreamCallSite.Of<", string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value)));
    }

    [Fact]
    public void StreamEventMustMatchHostGrainEvent()
    {
        RejectedReplicated(Replicated(
            stateType: "CounterState, int",
            contract: "IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id);",
            impl: "public IAsyncEnumerable<GrainEvent<long>> Watch(long id) => throw new System.NotSupportedException();"),
            "LSLGR010", contract: false);
    }

    [Fact]
    public void StreamCannotHaveExtraArguments()
    {
        RejectedReplicated(Replicated(
            stateType: "CounterState, long",
            contract: "IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id, int filter);",
            impl: "public IAsyncEnumerable<GrainEvent<long>> Watch(long id, int filter) => Subscription();"),
            "LSLGR031");
    }

    [Fact]
    public void StreamsOfTheSameGrainMustShareEventType()
    {
        RejectedReplicated(Replicated(
            stateType: "CounterState, long",
            contract: """
                IAsyncEnumerable<GrainEvent<long>> Watch([GrainKey] long id);
                IAsyncEnumerable<GrainEvent<int>> Other([GrainKey] long id);
                """,
            impl: """
                public IAsyncEnumerable<GrainEvent<long>> Watch(long id) => Subscription();
                public IAsyncEnumerable<GrainEvent<int>> Other(long id) => throw new System.NotSupportedException();
                """),
            "LSLGR010");
    }

    [Fact]
    public void MissingGrainStateReportsLSLGR011() => RejectedReplicated(Replicated(withState: false), "LSLGR011", contract: false);

    // Una union de eventos con un caso valor (spec 6.9): cada Publish lo encajonaria; aviso informativo, sin bloquear. Union escrita a mano
    // (el patron [Union] de C# 15): el Roslyn del arnes no conoce la palabra clave, y el generador las reconoce igual.
    [Fact]
    public void ValueTypeEventCaseReportsLSLGR032()
    {
        var r = RunReplicated(Replicated(stateType: "CounterState, Ev", extra: """
            [System.Runtime.CompilerServices.Union]
            public readonly struct Ev : System.Runtime.CompilerServices.IUnion
            {
                readonly object? _value;
                public Ev(int value) => _value = value;
                public Ev(string value) => _value = value;
                public object? Value => _value;
            }
            """));
        Assert.True(r.HasDiagnostic("LSLGR032"), "LSLGR032 expected:\n" + string.Join("\n", r.All));
        Assert.Contains("__w.WriteUnmanaged((byte)1); __w.WriteString(__u);", string.Concat(r.Sources.Values));
    }

    // PG-7: el resultado y cada evento se escriben en el buffer del hilo (GrainBuffer); solo se asigna la copia exacta que se guarda.
    [Fact]
    public void ResultsAndEventsReuseTheThreadBuffer()
    {
        var r = RunReplicated(Replicated(stateType: "CounterState, long"));
        NoErrors(r);
        string all = string.Concat(r.Sources.Values);
        Assert.Contains("var __buffer = global::SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainBuffer.Rent();", all);
        Assert.Contains("return global::SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainBuffer.Take(__buffer);", all);
        Assert.Contains("__call.AddEvent(global::SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainBuffer.Take(__buffer));", all);
    }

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

    // LSLGR037: lo que se guarda y se replica (estado, eventos, resultados; con Log tambien los argumentos) con el layout por defecto de
    // MemoryPack, que un lector viejo no lee si el tipo cambia: en una actualizacion rodante, un host viejo que lidera falla con esa clave.
    [Fact]
    public void DefaultLayoutTypesOnAReplicatedUnitReportLSLGR037()
    {
        const string Tolerant = """
            [MemoryPackable(GenerateType.VersionTolerant)]
            public partial class TolerantState : IMemoryPackable<TolerantState>
            {
                public long Value;
                static void IMemoryPackFormatterRegister.RegisterFormatter() { }
                static void IMemoryPackable<TolerantState>.Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref TolerantState? value) =>
                    writer.WriteUnmanaged(value!.Value);
                static void IMemoryPackable<TolerantState>.Deserialize(ref MemoryPackReader reader, scoped ref TolerantState? value) =>
                    value = new() { Value = reader.ReadUnmanaged<long>() };
            }
            """;

        var state = RunReplicated(Replicated());
        NoErrors(state);
        Assert.True(state.HasDiagnostic("LSLGR037"), string.Join("\n", state.All));
        Assert.Contains(state.All, d => d.Id == "LSLGR037" && d.GetMessage().Contains("CounterState"));

        var tolerant = RunReplicated(Replicated(stateType: "TolerantState", extra: Tolerant,
            contract: "[Durable] long Get([GrainKey] long id);", impl: "public long Get(long id) => State.Value;"));
        NoErrors(tolerant);
        Assert.False(tolerant.HasDiagnostic("LSLGR037"), string.Join("\n", tolerant.All));

        var result = RunReplicated(Replicated(stateType: "TolerantState", extra: Tolerant,
            contract: "[Durable] CounterState Copy([GrainKey] long id);", impl: "public CounterState Copy(long id) => new() { Value = State.Value };"));
        NoErrors(result);
        Assert.Contains(result.All, d => d.Id == "LSLGR037" && d.GetMessage().Contains("CounterState"));
    }

    // Revision: el escritor sin la clave copiaba la firma de LSL con [^)]*, que se cortaba en el primer ')' de una tupla.
    [Fact]
    public void ReplicatedOperationWithTupleParametersCompiles()
    {
        var r = RunReplicated(Replicated(
            contract: "[Durable] long Move([GrainKey] long id, (int X, int Y) to, global::System.Collections.Generic.List<(int, string)> tags);",
            impl: "public long Move(long id, (int X, int Y) to, global::System.Collections.Generic.List<(int, string)> tags) => State.Value += to.X;"));

        NoErrors(r);
        var client = string.Concat(r.Sources.Where(s => s.Key.Contains("Link", StringComparison.Ordinal)).Select(s => s.Value));
        Assert.DoesNotContain("(__p0)", client);
        Assert.Contains("__p1", client);
        Assert.Contains("__p2", client);
    }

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
    public void ReplicasOnClassReportsLSLGR018()
    {
        RejectedReplicated(Replicated(classGrain: "[Grain(Replicas = 3)]"), "LSLGR018", contract: false);
        RejectedReplicated(Replicated(classGrain: "[Grain(Id = 7)]"), "LSLGR018", contract: false);
    }

    [Fact]
    public void DurabilityOnClassReportsLSLGR018() =>
        RejectedReplicated(Replicated(classGrain: "[Grain(Durability = GrainDurability.Memory)]"), "LSLGR018", contract: false);

    [Theory]
    [InlineData("", "LocalLog")]
    [InlineData(", Durability = GrainDurability.LocalLogSync", "LocalLogSync")]
    [InlineData(", Durability = GrainDurability.Memory", "Memory")]
    public void DurabilityIsEmittedIntoTheUnitOptions(string durability, string expected)
    {
        var r = RunReplicated(Replicated(grain: $"[Grain(Replicas = 3{durability})]"));
        NoErrors(r);
        Assert.Contains($"Durability = global::SourceCrafter.LiteSpeedLink.GrainDurability.{expected} }}", string.Concat(r.Sources.Values));
    }

    // P3e (spec 6.1, 6.11): Replication = Log va en las opciones de la unidad y el grain ve el Clock y el Random de la llamada.
    const string LogGrain = "[Grain(Replicas = 3, Partitions = 16, Replication = GrainReplication.Log)]";

    [Fact]
    public void LogReplicationIsEmittedAndGrainsSeeTheCall()
    {
        var r = RunReplicated(Replicated(grain: LogGrain, impl: """
            public ValueTask Add(long id, int n) { State.Value += n + Clock + Random.Next(3); return default; }
            public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);
            public long Get(long id) => State.Value;
            """));
        NoErrors(r);
        string all = string.Concat(r.Sources.Values);
        Assert.Contains("Replication = global::SourceCrafter.LiteSpeedLink.GrainReplication.Log", all);
        Assert.Contains("__state.Context = __call;", all);
        Assert.False(r.HasDiagnostic("LSLGR033"), string.Join("\n", r.All));
        Assert.DoesNotContain("GrainReplication", string.Concat(RunReplicated(Replicated()).Sources.Values));
    }

    // Aviso sintactico (la unidad se genera): cada llamada no determinista comun una vez por operacion, solo en unidades Log.
    [Fact]
    public void NonDeterministicCallsInALogGrainReportLSLGR033()
    {
        const string impl = """
            public ValueTask Add(long id, int n)
            {
                State.Value += System.DateTime.UtcNow.Ticks + new System.Random().Next() + System.Random.Shared.Next() + System.Guid.NewGuid().GetHashCode()
                    + System.Diagnostics.Stopwatch.GetTimestamp() + System.DateTime.UtcNow.Ticks;
                return default;
            }
            public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);
            public long Get(long id) => State.Value;
            """;
        var r = RunReplicated(Replicated(grain: LogGrain, impl: impl));
        NoErrors(r);
        string[] found = [.. r.All.Where(d => d.Id == "LSLGR033").Select(d => d.GetMessage())];
        Assert.Equal(5, found.Length);
        foreach (string what in new[] { "System.DateTime.UtcNow", "new Random()", "System.Random.Shared", "System.Guid.NewGuid", "System.Diagnostics.Stopwatch.GetTimestamp" })
            Assert.Contains(found, m => m.Contains($"'{what}'", StringComparison.Ordinal));
        Assert.False(RunReplicated(Replicated(impl: impl)).HasDiagnostic("LSLGR033"), "State units may use the machine's clock");
    }

    [Fact]
    public void AsyncOperationOfALogGrainReportsLSLGR034() =>
        RejectedReplicated(Replicated(grain: LogGrain, impl: """
            public async ValueTask Add(long id, int n) { await System.Threading.Tasks.Task.Yield(); State.Value += n; }
            public ValueTask<long> AddAndGet(long id, int n) => new(State.Value += n);
            public long Get(long id) => State.Value;
            """), "LSLGR034", contract: false);

    [Fact]
    public void LogOnANonReplicatedUnitReportsLSLGR035() =>
        Assert.True(RunReplicated(Replicated(grain: "[Grain(Replicas = 1, Replication = GrainReplication.Log)]")).HasDiagnostic("LSLGR035"));

    // P4c: MaxReplicas va a las opciones de la unidad en el host; par, menor que Replicas o en una unidad no replicada es LSLGR036.
    [Fact]
    public void MaxReplicasReachesTheHostOrReportsLSLGR036()
    {
        var r = RunReplicated(Replicated(grain: "[Grain(Replicas = 3, MaxReplicas = 5)]"));
        NoErrors(r);
        Assert.Contains("Replicas = 3, MaxReplicas = 5,", string.Concat(r.Sources.Values));
        foreach (string bad in new[] { "[Grain(Replicas = 3, MaxReplicas = 4)]", "[Grain(Replicas = 5, MaxReplicas = 3)]", "[Grain(Replicas = 1, MaxReplicas = 3)]" })
            Assert.True(RunReplicated(Replicated(grain: bad)).HasDiagnostic("LSLGR036"), bad);
    }
    [Fact]
    public void ExplicitIdIsTheUnitIdOnHostAndClient()
    {
        var r = RunReplicated(Replicated(grain: "[Grain(Replicas = 3, Id = 4242)]"));
        NoErrors(r);
        string all = string.Concat(r.Sources.Values);
        Assert.Contains("_State>(4242, new()", all);
        Assert.Contains("_Key>(4242,", all);
    }

    [Fact]
    public void NegativeIdReportsLSLGR027() => RejectedReplicated(Replicated(grain: "[Grain(Replicas = 3, Id = -1)]"), "LSLGR027");

    [Fact]
    public void ExplicitIdsCollideOrResolveACollision()
    {
        // Mismo Id explicito en dos contratos: LSLGR020. Y un Id explicito en uno de los dos que colisionaban por hash lo resuelve.
        static string Two(string first, string second) => Replicated(registration: "[Transient<IUnit268724, Unit1>, Transient<IUnit698200, Unit2>]", extra: $$"""
            {{first}} public interface IUnit268724 : IServiceUnit { ValueTask Add([GrainKey] long id); }
            {{second}} public interface IUnit698200 : IServiceUnit { ValueTask Add([GrainKey] long id); }
            public sealed class Unit1 : Grain<CounterState>, IUnit268724 { public ValueTask Add(long id) => default; }
            public sealed class Unit2 : Grain<CounterState>, IUnit698200 { public ValueTask Add(long id) => default; }
            """).Replace("ServiceUnit<ICounter>", "ServiceUnit<IUnit268724>, ServiceUnit<IUnit698200>");

        var same = RunReplicated(Two("[Grain(Replicas = 3, Id = 9)]", "[Grain(Replicas = 3, Id = 9)]"));
        Assert.Contains(same.All, d => d.Id == "LSLGR020" && d.GetMessage().Contains("unit id 9 "));

        var resolved = RunReplicated(Two("[Grain(Replicas = 3, Id = 9)]", "[Grain(Replicas = 3)]"));
        Assert.DoesNotContain(resolved.All, d => d.Id == "LSLGR020");
    }

    [Fact]
    public void PartitionsAbove65536ReportLSLGR008()
    {
        RejectedReplicated(Replicated(grain: "[Grain(Replicas = 3, Partitions = 65537)]"), "LSLGR008");
        NoErrors(RunReplicated(Replicated(grain: "[Grain(Replicas = 3, Partitions = 65536)]")));
    }

    [Theory]
    [InlineData("[ClientRetry] ValueTask Add([GrainKey] long id, int n);", "public ValueTask Add(long id, int n) => default;")]
    [InlineData("[ServerRetry] ValueTask Add([GrainKey] long id, int n);", "public ValueTask Add(long id, int n) => default;")]
    [InlineData("[Durable, ServerCache(1000)] long Get([GrainKey] long id);", "public long Get(long id) => 0;")]
    // Un Deposit cacheado devolveria el resultado anterior sin ejecutar el cargo; las lecturas cacheadas son [ReadOnly(MaxStalenessMs)].
    [InlineData("[Durable, ClientCache(1000)] long Get([GrainKey] long id);", "public long Get(long id) => 0;")]
    [InlineData("ValueTask Add([GrainKey] long id, [Singleton] Resource resource);", "public ValueTask Add(long id, Resource resource) => default;")]
    [InlineData("ValueTask Add([GrainKey] long id, CancellationToken a, CancellationToken b);", "public ValueTask Add(long id, CancellationToken a, CancellationToken b) => default;")]
    public void UnsupportedReplicatedShapeReportsLSLGR014(string contract, string impl) => RejectedReplicated(Replicated(contract: contract, impl: impl,
        registration: "[Transient<ICounter, Counter>, Singleton<Resource>]", extra: "public sealed class Resource;"), "LSLGR014");

    [Fact]
    public void ClientOfInvalidReplicatedContractReportsLSLGR019()
    {
        // Sin host en la compilacion: el cliente no cae en silencio al camino de LSL.
        var r = RunReplicated(Replicated(grain: "[Grain(Replicas = 2)]", host: ""));

        var error = Assert.Single(r.All, d => d.Id == "LSLGR019");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("'Link'", error.GetMessage());
        Assert.Contains("'Probe.ICounter'", error.GetMessage());
        Assert.Contains("(LSLGR008)", error.GetMessage());
        Assert.DoesNotContain("GrainCallSite", string.Concat(r.Sources.Values));
    }

    [Theory]
    [InlineData("[Grain]")]
    [InlineData("")]
    public void ClientOfDurableWithoutReplicationReportsLSLGR019(string grain)
    {
        var r = RunReplicated(Replicated(grain: grain, contract: "[Durable] ValueTask Add([GrainKey] long id, int n);",
            impl: "public ValueTask Add(long id, int n) => default;", withState: false, host: ""));

        var error = Assert.Single(r.All, d => d.Id == "LSLGR019");
        Assert.Contains("(LSLGR012)", error.GetMessage());
    }

    [Fact]
    public void UnitIdCollisionReportsLSLGR020()
    {
        // "Probe.IUnit268724" y "Probe.IUnit698200" dan el mismo FNV-1a de 31 bits (1719487341).
        var r = RunReplicated(Replicated(registration: "[Transient<IUnit268724, Unit1>, Transient<IUnit698200, Unit2>]", extra: """
            [Grain(Replicas = 3)] public interface IUnit268724 : IServiceUnit { ValueTask Add([GrainKey] long id); }
            [Grain(Replicas = 3)] public interface IUnit698200 : IServiceUnit { ValueTask Add([GrainKey] long id); }
            public sealed class Unit1 : Grain<CounterState>, IUnit268724 { public ValueTask Add(long id) => default; }
            public sealed class Unit2 : Grain<CounterState>, IUnit698200 { public ValueTask Add(long id) => default; }
            """).Replace("ServiceUnit<ICounter>", "ServiceUnit<IUnit268724>, ServiceUnit<IUnit698200>"));

        var collisions = r.All.Where(d => d.Id == "LSLGR020").Select(d => d.GetMessage()).ToArray();
        Assert.Contains(collisions, m => m.Contains("1719487341") && m.Contains("'Host'"));
        Assert.Contains(collisions, m => m.Contains("1719487341") && m.Contains("'Link'"));
        Assert.DoesNotContain(r.Sources.Keys, k => k.Contains(".grains", StringComparison.Ordinal));
        Assert.DoesNotContain("GrainCallSite", string.Concat(r.Sources.Values));
    }

    [Fact]
    public void SameNamedReplicatedContractsDoNotCollideOnTheClient()
    {
        var r = RunReplicated("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;

            namespace A
            {
                [Grain(Replicas = 3)]
                public interface ICounter : IServiceUnit
                {
                    ValueTask Add([GrainKey] long id, int n);
                }
            }

            namespace B
            {
                [Grain(Replicas = 3)]
                public interface ICounter : IServiceUnit
                {
                    ValueTask Put([GrainKey] long id, int n);
                }
            }

            namespace Probe
            {
                [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<A.ICounter>, ServiceUnit<B.ICounter>, ServiceProvider]
                public sealed partial class Link;
            }
            """);

        // Los miembros de LSL y de grains llevan el nombre completo (A_ICounter) y no chocan.
        Assert.Empty(r.Errors);

        var routers = Generated(r, "Link.grains");
        Assert.Contains("__grains_A_ICounter = value.Router<long, __grains_A_ICounter_Key>(", routers);
        Assert.Contains("__grains_B_ICounter = value.Router<long, __grains_B_ICounter_Key>(", routers);
        Assert.Contains("A_ICounterFailover", routers);
        Assert.Contains("B_ICounterFailover", routers);
    }

    /// <summary>Los ids que el host registra son los del despacho de LSL (FNV-1a de la firma), no un indice que cambia al anadir operaciones.</summary>
    [Fact]
    public void ReplicatedOpIdsAreLslOpIds()
    {
        var r = RunReplicated(Replicated());

        NoErrors(r);

        foreach (var (method, index) in new[] { ("Add", 0), ("AddAndGet", 1), ("Get", 2) })
        {
            var lsl = Regex.Match(r.Host, @"\n\s*(-?\d+) => [^\n]*__" + method + @"_\w*\(__context, __token\)");
            Assert.True(lsl.Success, method + " not dispatched by LSL:\n" + r.Host);
            Assert.Contains("private const int __grains_Counter_" + method + "_" + index + "_Id = " + lsl.Groups[1].Value + ";", r.Host);
        }
    }

    static void AssertLifecycle(string host)
    {
        // Por la costura de ciclo de vida de LSL: arranca antes de escuchar, se para en onFinalize antes de liberar el contenedor
        // (primero el nodo, despues las tablas) y si el servidor no arranca.
        Assert.Matches(@"try\n\s*\{\n\s*(await )?provider\.StartGrainsAsync\(cancelToken\)", host);
        Assert.Matches(@"\(\) =>\n\s*\{\n(\s*try\n\s*\{\n)?\s*provider\.StopGrainsAsync\(\)\.GetAwaiter\(\)\.GetResult\(\);", host);
        Assert.Matches(@"catch\n\s*\{\n\s*(await )?provider\.StopGrainsAsync\(\)[^\n]*\n(\s*(await )?provider\.__grains_\w+\.DisposeAsync\(\)[^\n]*\n)*\s*throw;", host);
    }

    [Theory]
    [InlineData("[ServiceHost(ServiceConnectionType.Quic, AllowUntrustedPeers = true)]")]
    [InlineData("[ServiceHost(ServiceConnectionType.Local)]")]
    public void LifecycleOnQuicAndLocalHosts(string host)
    {
        var r = RunReplicated(Replicated(host: host));

        NoErrors(r);
        AssertLifecycle(r.Host);
    }

    // ---- Persistentes (Orleans parity): Replicas = 1 con [Grain(Storage)] e IPersistentGrain<TState>. ----

    const string PackableState = """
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
        """;

    static string Persistent(
        string grain = "[Grain(Storage = \"store\")]",
        string contractGrain = "",
        string stateType = "CounterState",
        bool persistent = true,
        string bases = "",
        string storage = "[Singleton<IGrainStorage, MemoryGrainStorage>(\"store\")]",
        string extra = "") => $$"""
        using MemoryPack;
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;

        namespace Probe;

        {{contractGrain}}
        public interface ICounter : IServiceUnit
        {
            ValueTask<long> Add([GrainKey] long id, int n);
            [Interleave] long Peek([GrainKey] long id);
        }

        {{grain}}
        public sealed class Counter : ICounter{{(persistent ? ", IPersistentGrain<" + stateType + ">" : "")}}{{bases}}
        {
            public IPersistentState<{{stateType}}> State { get; set; } = null!;
            public async ValueTask<long> Add(long id, int n) { await State.WriteStateAsync(); return n; }
            public long Peek(long id) => 0;
        }

        {{PackableState}}

        {{extra}}

        {{TcpHost}}
        [ServiceProvider(exportTransients: true)]
        [Transient<ICounter, Counter>]
        {{storage}}
        public partial class Host;
        """;

    static void RejectedPersistent(string source, string id)
    {
        var r = Run(source);

        Assert.True(r.HasDiagnostic(id), id + " expected:\n" + string.Join("\n", r.All));
        Assert.DoesNotContain("__grains_", r.Host);
        Assert.DoesNotContain(r.Sources.Keys, k => k.Contains(".persistence", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[Grain(Storage = \"store\")]", "")]
    [InlineData("[Grain]", "[Grain(Storage = \"store\")]")]
    [InlineData("", "[Grain(Storage = \"store\")]")]
    public void PersistentGrainReadsItsStateBeforeTheFirstCall(string grain, string contractGrain)
    {
        var r = Run(Persistent(grain: grain, contractGrain: contractGrain));

        NoErrors(r);

        // Exclusiva y entrelazada pasan por la activacion: el estado se lee antes de la primera llamada.
        foreach (var (op, exclusive) in new[] { ("Add", "true"), ("Peek", "false") })
            Assert.Contains(".EnterAsync(id, this, static __h => __h.Counter, static (__h, __k, __g) => __h.__grains_Counter_Activate(__k, __g), " + exclusive + ",",
                Handler(r.Host, op));

        var file = Generated(r, "Host.persistence");
        Assert.Contains("private readonly struct __grains_Counter_Key : global::SourceCrafter.LiteSpeedLink.Replication.IKeyCodec<long>", file);
        Assert.Contains("private readonly struct __grains_Counter_State : global::SourceCrafter.LiteSpeedLink.Grains.Cluster.IStateCodec<global::Probe.CounterState>", file);
        Assert.Contains("private global::SourceCrafter.LiteSpeedLink.PersistentState __grains_Counter_Activate(long key, global::Probe.ICounter grain)", file);
        // El almacen es el miembro del contenedor de la clave "store" (resuelto en compilacion); la unidad, el nombre del contrato.
        Assert.Matches(@"new global::SourceCrafter\.LiteSpeedLink\.PersistentState<global::Probe\.CounterState, __grains_Counter_State>\(\w+, ""Probe\.ICounter"", __key\.WrittenMemory\);", file);
        Assert.Contains("((global::SourceCrafter.LiteSpeedLink.IPersistentGrain<global::Probe.CounterState>)grain).State = __state;", file);
    }

    [Fact]
    public void StorageOnReplicatedReportsLSLGR021()
    {
        RejectedReplicated(Replicated(grain: "[Grain(Replicas = 3, Partitions = 16, Storage = \"store\")]"), "LSLGR021", contract: false);
        RejectedReplicated(Replicated(classGrain: "[Grain(Storage = \"store\")]"), "LSLGR021", contract: false);
    }

    [Theory]
    [InlineData("[Grain(Storage = \"store\")]", false, "")]
    [InlineData("[Grain]", true, "")]
    [InlineData("[Grain(Storage = \"store\")]", true, ", IPersistentGrain<OtherState>")]
    public void StorageAndIPersistentGrainMismatchReportsLSLGR022(string grain, bool persistent, string bases) =>
        RejectedPersistent(Persistent(grain: grain, persistent: persistent, bases: bases, extra: "public sealed class OtherState;"), "LSLGR022");

    [Theory]
    [InlineData("PlainState", "public sealed class PlainState;")]
    [InlineData("NoCtorState", "[MemoryPackable] public partial class NoCtorState { public NoCtorState(long value) { } }")]
    public void InvalidStateReportsLSLGR023(string state, string extra) => RejectedPersistent(Persistent(stateType: state, extra: extra), "LSLGR023");

    [Theory]
    [InlineData("")]
    [InlineData("[Singleton<IGrainStorage, MemoryGrainStorage>(\"other\")]")]
    [InlineData("[Transient<IGrainStorage, MemoryGrainStorage>(\"store\")]")]
    [InlineData("[Singleton<IGrainStorage, MemoryGrainStorage>]")]
    public void UnregisteredStorageReportsLSLGR024(string storage) => RejectedPersistent(Persistent(storage: storage), "LSLGR024");

    [Fact]
    public void EmptyStorageNameReportsLSLGR024() =>
        RejectedPersistent(Persistent(grain: "[Grain(Storage = \"\")]", storage: "[Singleton<IGrainStorage, MemoryGrainStorage>]"), "LSLGR024");
}
