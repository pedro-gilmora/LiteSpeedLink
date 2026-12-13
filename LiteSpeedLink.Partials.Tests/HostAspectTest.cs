using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace LiteSpeedLink.Partials.Tests;

/// <summary>
/// Aspectos del host con los parciales de prueba cargados (TestA, TestB, TestThrow), cada uno activo solo en las
/// operaciones (o contenedores) con su marcador.
/// </summary>
public class HostAspectTest
{
    const string Usings = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;
        using PartialProbe;

        namespace Probe;

        """;

    static string Plain(string marks, string containerMarks = "") => Usings + $$"""
        public interface IContract : IServiceUnit
        {
            {{marks}} int Add(int a, int b);
            int Sub(int a, int b);
        }

        public sealed class Impl : IContract
        {
            public int Add(int a, int b) => a + b;
            public int Sub(int a, int b) => a - b;
        }

        {{containerMarks}}
        [ServiceHost]
        [ServiceProvider]
        [Scoped<IContract, Impl>]
        public partial class Host;
        """;

    // MiddlewareGeneratorTest.HostSource con marcas en Hit (middleware sync Log).
    static string Middleware(string hitMarks) => Usings + $$"""
        public sealed class Trim : IPipeline<string>
        {
            public (ResponseStatus, string) Process(string input) => (ResponseStatus.Success, input.Trim());
        }

        public sealed class Log : IMiddleware, IAsyncMiddleware
        {
            public TRes Invoke<TState, TRes>(TState state, Func<TState, TRes> next) => next(state);
            public ValueTask<TRes> InvokeAsync<TState, TRes>(TState state, Func<TState, CancellationToken, ValueTask<TRes>> next, CancellationToken token) => next(state, token);
        }

        public sealed class Timing : IMiddleware, IAsyncMiddleware
        {
            public TRes Invoke<TState, TRes>(TState state, Func<TState, TRes> next) => next(state);
            public ValueTask<TRes> InvokeAsync<TState, TRes>(TState state, Func<TState, CancellationToken, ValueTask<TRes>> next, CancellationToken token) => next(state, token);
        }

        public interface IContract : IServiceUnit
        {
            {{hitMarks}} [ClientMiddleware<Log>, ServerMiddleware<Log>] int Hit(int n);
            [ClientMiddleware<Log>, ClientMiddleware<Timing>, ServerMiddleware<Log>, ServerMiddleware<Timing>, ClientRetry(3, 5), ServerRetry(2)] Task<string> EchoAsync(string s, int k);
            [ClientMiddleware<Log>, ServerMiddleware<Log>] bool TryGet(int key, out string value);
            int Plain(int n);
        }

        public sealed class Impl : IContract
        {
            public int Hit(int n) => n;
            public Task<string> EchoAsync(string s, int k) => Task.FromResult(s);
            public bool TryGet(int key, out string value) { value = ""; return true; }
            public int Plain(int n) => n;
        }

        [ServiceHost]
        [ServiceProvider]
        [Singleton<Trim>, Singleton<Log>, Singleton<Timing>]
        [Scoped<IContract, Impl>]
        public partial class Host;
        """;

    static string GoldenDir([CallerFilePath] string file = "") =>
        Path.Combine(Path.GetDirectoryName(file)!, "..", "LiteSpeedLink.Tests", "Golden");

    static string GoldenInput(string name) => File.ReadAllText(Path.Combine(GoldenDir(), name, "input.txt"));

    /// <summary>Texto del metodo manejador de <paramref name="op"/> (desde su firma hasta su llave de cierre).</summary>
    static string Handler(string host, string op)
    {
        var at = host.IndexOf(" __" + op + "_", StringComparison.Ordinal);
        Assert.True(at >= 0, "no handler for " + op);
        var start = host.LastIndexOf('\n', at) + 1;
        var end = host.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return host[start..(end + 6)];
    }

    static void NoErrors(PartialHarness.Result r) => Assert.True(r.Errors.Count == 0, string.Join("\n", r.Errors));

    [Fact]
    public void BeforeCallAndResolution_Plain()
    {
        var r = PartialHarness.Run(Plain("[MarkA]"));

        NoErrors(r);
        var add = Handler(r.Host, "Add");
        var enter = add.IndexOf("var __a = global::PartialProbe.Counters.Enter(\"Add\");", StringComparison.Ordinal);
        Assert.True(enter >= 0, add);
        Assert.True(enter < add.IndexOf("global::PartialProbe.Counters.Pass(__a, ___scope.", StringComparison.Ordinal), add);
        Assert.DoesNotContain("Counters", Handler(r.Host, "Sub"));
    }

    [Fact]
    public void BeforeCall_IsOutsideRetryLoop()
    {
        var r = PartialHarness.Run(Usings + """
            public interface IContract : IServiceUnit
            {
                [MarkA, ServerRetry(3, 50)] int Hit(int n);
                int Plain(int n);
            }

            public sealed class Impl : IContract
            {
                public int Hit(int n) => n;
                public int Plain(int n) => n;
            }

            [ServiceHost]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        NoErrors(r);
        var hit = Handler(r.Host, "Hit");
        var loop = hit.IndexOf("for (", StringComparison.Ordinal);
        Assert.True(loop >= 0, hit);
        Assert.True(hit.IndexOf("Counters.Enter", StringComparison.Ordinal) is var enter && enter >= 0 && enter < loop, hit);
        Assert.True(hit.IndexOf("Counters.Pass(__a", StringComparison.Ordinal) > loop, hit);
    }

    [Fact]
    public void Resolution_InsideSyncMiddleware_CapturesLocal()
    {
        var r = PartialHarness.Run(Middleware("[MarkA]"));

        NoErrors(r);
        var hit = Handler(r.Host, "Hit");
        var state = Regex.Match(hit, @"\.Log\.Invoke\((\([^)]*\))");
        Assert.True(state.Success, hit);
        Assert.Contains("__a", state.Groups[1].Value);
        Assert.Contains("global::PartialProbe.Counters.Pass(__s.__a, __s.___scope.", hit);
        Assert.True(hit.IndexOf("var __a = ", StringComparison.Ordinal) < hit.IndexOf(".Log.Invoke(", StringComparison.Ordinal), hit);
    }

    [Fact]
    public void Self_IsTheContainer_ScopedResolveUsesTheScope()
    {
        var plain = PartialHarness.Run(Plain("[MarkSelf]"));

        NoErrors(plain);
        var add = Handler(plain.Host, "Add");
        Assert.Contains("/*self:__x*/", add);
        Assert.Contains("_ = ___scope.Impl;", add);

        var middleware = PartialHarness.Run(Middleware("[MarkSelf]"));

        NoErrors(middleware);
        var hit = Handler(middleware.Host, "Hit");
        Assert.Contains("/*self:__host.__x*/", hit);
        Assert.Contains("_ = ___scope.Impl;", hit);
    }

    [Fact]
    public void Resolution_AsyncResolvedUnit()
    {
        // Marca tambien ICalc.Add (no es una unidad de servicio): inocuo.
        var r = PartialHarness.Run(GoldenInput("AsyncResolvedUnit").Replace("int Add(int a, int b);", "[PartialProbe.MarkA] int Add(int a, int b);"));

        NoErrors(r);
        Assert.Contains("global::PartialProbe.Counters.Pass(__a, (await ", Handler(r.Host, "Add"));
    }

    [Fact]
    public void BeforeCall_Stream_ScopeCoversEnumeration()
    {
        var r = PartialHarness.Run(Usings + """
            public interface IContract : IServiceUnit
            {
                [MarkA] IAsyncEnumerable<int> Live(int count, CancellationToken token);
            }

            public sealed class Impl : IContract
            {
                public async IAsyncEnumerable<int> Live(int count, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
                {
                    for (var i = 0; i < count; i++) { await Task.Yield(); yield return i; }
                }
            }

            [ServiceHost(ServiceConnectionType.Tcp, AllowUntrustedPeers = true)]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        NoErrors(r);
        var live = Handler(r.Host, "Live");
        var scope = live.IndexOf("using var __a = global::PartialProbe.Counters.EnterScope(\"Live\");", StringComparison.Ordinal);
        Assert.True(scope >= 0, live);
        // El using vive en el mismo metodo que espera la enumeracion completa: se libera al terminar el stream.
        Assert.True(scope < live.IndexOf("return await __context.EnumerateAsync", StringComparison.Ordinal), live);
        Assert.Contains("global::PartialProbe.Counters.Pass(__a, ", live);
    }

    [Fact]
    public void MemorySyncPath_BecomesAsync()
    {
        var input = GoldenInput("MemoryHost");
        var r = PartialHarness.Run(input.Replace("    IEnumerable<int> Range(int count);", "    [PartialProbe.MarkA, PartialProbe.MarkAwait] IEnumerable<int> Range(int count);"));
        var golden = File.ReadAllText(Path.Combine(GoldenDir(), "MemoryHost", "Probe.Host.host.g.cs.txt"));

        NoErrors(r);
        var range = Handler(r.Host, "Range");
        Assert.StartsWith("    private async ", range);
        Assert.Contains("await global::System.Threading.Tasks.Task.CompletedTask.ConfigureAwait(false);", range);
        Assert.Equal(Handler(golden, "Live"), Handler(r.Host, "Live"));
        Assert.StartsWith("    private global::SourceCrafter.LiteSpeedLink.ResponseStatus ", Handler(golden, "Range"));
    }

    [Fact]
    public void AwaitingBeforeCall_KeepsMiddlewareVariant()
    {
        var plain = PartialHarness.Run(Middleware(""));
        var marked = PartialHarness.Run(Middleware("[MarkAwait]"));

        NoErrors(marked);
        static string Invocation(string hit) => hit[hit.IndexOf("var ___result = ", StringComparison.Ordinal)..hit.IndexOf("return ", StringComparison.Ordinal)];

        var before = Handler(plain.Host, "Hit");
        var after = Handler(marked.Host, "Hit");
        Assert.StartsWith("    private global::SourceCrafter.LiteSpeedLink.ResponseStatus ", before);
        Assert.StartsWith("    private async ", after);
        Assert.Contains(".Log.Invoke(", Invocation(after));
        Assert.Equal(Invocation(before), Invocation(after));
    }

    [Fact]
    public void Stacking_AInnerBOuter()
    {
        var r = PartialHarness.Run(Plain("[MarkA, MarkB]"));

        NoErrors(r);
        var add = Handler(r.Host, "Add");
        var enter = add.IndexOf("Counters.Enter(\"Add\")", StringComparison.Ordinal);
        Assert.True(enter >= 0, add);
        Assert.True(enter < add.IndexOf("Counters.Hit(\"B\")", StringComparison.Ordinal), add);
    }

    [Fact]
    public void Replace_WithoutBase()
    {
        var r = PartialHarness.Run(Plain("[MarkReplace]"));

        NoErrors(r);
        var add = Handler(r.Host, "Add");
        Assert.Contains("new global::Probe.Impl().Add(", add);
        Assert.DoesNotContain("___scope.Impl.Add", add);
        Assert.Contains("___scope.Impl.Sub", Handler(r.Host, "Sub"));
    }

    [Fact]
    public void Replace_SelfContained_Compiles()
    {
        // TestA (interior) declara __a y envuelve la resolucion; TestB (exterior) la reemplaza sin base: __a queda sin usar.
        var r = PartialHarness.Run(Plain("[MarkA, MarkReplace]"));

        NoErrors(r);
        var add = Handler(r.Host, "Add");
        Assert.Contains("var __a = global::PartialProbe.Counters.Enter(\"Add\");", add);
        Assert.Contains("new global::Probe.Impl().Add(", add);
        Assert.DoesNotContain("Counters.Pass(", add);
    }

    [Fact]
    public void EachHostAspect_WrapsItsSegment()
    {
        // Con Logging referenciado el host emite 'using global::Microsoft.Extensions.Logging;' (parte de WriteUsings).
        var r = PartialHarness.Run(Plain("[MarkAll]", "[MarkContainer]"), null,
            "Microsoft.Extensions.Logging", "Microsoft.Extensions.Logging.Abstractions");

        NoErrors(r);
        // #nullable queda fuera del aspecto, sola en su linea: el texto del escritor empieza en la siguiente.
        Assert.StartsWith("#nullable enable annotations\n/*Usings{*/using global::", r.Host);

        foreach (var (aspect, fragment) in (ReadOnlySpan<(string, string)>)[
            ("Scope", "CreateScope()"), ("RequestRead", "__Req"), ("Invocation", ".Add("), ("Response", "Return"),
            ("Usings", "using global::"), ("Start", "public static"), ("Dispatch", "switch"), ("Members", "__MemberA")])
        {
            var segments = Regex.Matches(r.Host, @"/\*" + aspect + @"\{\*/(.*?)/\*\}" + aspect + @"\*/", RegexOptions.Singleline);
            Assert.True(segments.Any(s => s.Groups[1].Value.Contains(fragment, StringComparison.Ordinal)), aspect + ":\n" + r.Host);
        }

        Assert.DoesNotContain("/*", Handler(r.Host, "Sub"));
    }

    [Fact]
    public void BaseTwice_LowerOnce()
    {
        // TestB lee Lower antes de base; TestThrow (la capa mas interna) lee Lower y lanza, y la recuperacion vuelve a pedir
        // la capa de LSL: sin el memo de AspectChain el lector __ReqX se emitiria dos veces (CS0111).
        var r = PartialHarness.Run(Plain("[MarkB, MarkThrowRead]"));

        Assert.DoesNotContain(r.All, d => d.Id == "CS0111");
        Assert.Contains(r.All, d => d.Id == "SCLSL028" && d.GetMessage().Contains("RequestRead"));
        Assert.True(r.Errors.All(d => d.Id == "SCLSL028"), string.Join("\n", r.Errors));
        var suffix = Regex.Match(r.Host, @" __Add_(M?\d+)\(").Groups[1].Value;
        Assert.NotEmpty(suffix);
        Assert.Single(Regex.Matches(r.Host, @" __Req" + suffix + @"\(global::System\.ReadOnlySpan<byte>"));
        Assert.Single(Regex.Matches(r.Host, @"var \(a, b\) = __Req" + suffix + @"\(__context\.Body\.Span\);"));
    }

    [Fact]
    public void Throwing_GivesSCLSL028()
    {
        var r = PartialHarness.Run(Plain("[MarkThrow]"));

        Assert.True(r.HasDiagnostic("SCLSL028"), string.Join("\n", r.All));
        Assert.Contains(r.All, d => d.Id == "SCLSL028" && d.GetMessage() is var m
            && m.Contains("TestThrow") && m.Contains("BeforeCall") && m.Contains("boom"));
    }

    [Fact]
    public void Throwing_DropsWriterForContainer()
    {
        // Add lanza primero en RequestRead: ni su BeforeCall ni el de Sub (otra operacion del contenedor) vuelven a ejecutarlo.
        var r = PartialHarness.Run(Usings + """
            public interface IContract : IServiceUnit
            {
                [MarkThrowRead, MarkThrow] int Add(int a, int b);
                [MarkThrow] int Sub(int a, int b);
            }

            public sealed class Impl : IContract
            {
                public int Add(int a, int b) => a + b;
                public int Sub(int a, int b) => a - b;
            }

            [ServiceHost]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        var thrown = Assert.Single(r.All, d => d.Id == "SCLSL028");
        Assert.Contains("RequestRead", thrown.GetMessage());
        Assert.True(r.Errors.All(d => d.Id == "SCLSL028"), string.Join("\n", r.Errors));
    }

    [Fact]
    public void RequestRead_OnWire_ExcludesOut()
    {
        // El host nunca lee los out (ni el token): OnWire los excluye.
        var r = PartialHarness.Run(Usings + """
            public interface IContract : IServiceUnit
            {
                [MarkAll] bool TryGet(int key, out string value, CancellationToken token);
            }

            public sealed class Impl : IContract
            {
                public bool TryGet(int key, out string value, CancellationToken token) { value = ""; return true; }
            }

            [ServiceHost]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        NoErrors(r);
        Assert.Contains("/*wire:key*/", Handler(r.Host, "TryGet"));
    }

    [Fact]
    public void OnContainer_AddsFileDiagnosticDisposer()
    {
        var r = PartialHarness.Run(Plain("", "[MarkContainer]"));

        NoErrors(r);
        Assert.Contains(r.Sources.Values, s => s.StartsWith("// added by TestA", StringComparison.Ordinal));
        Assert.True(r.HasDiagnostic("LSLTA01"));
        Assert.Contains(r.Sources.Values, s => !s.StartsWith("// added by TestA", StringComparison.Ordinal)
            && Regex.IsMatch(s, @"void Dispose\(\)[\s\S]*__probeA"));
    }

    [Fact]
    public void Lifecycle_SyncStart_StartersStoppersAndUndo()
    {
        var r = PartialHarness.Run(Plain("", "[MarkLifecycle, Singleton<LifecycleResource>]").Replace("[ServiceHost]", "[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]"));

        NoErrors(r);
        Assert.Contains(Lines(
            "        try",
            "        {",
            "            global::PartialProbe.Lifecycle.Step(\"start\", provider, cancelToken).GetAwaiter().GetResult();",
            "",
            "            return global::SourceCrafter.LiteSpeedLink.Server.StartTcpServer(",
            "                port,",
            "                new __Handler(provider),",
            "                () =>",
            "                {",
            "                    try",
            "                    {",
            "                        global::PartialProbe.Lifecycle.Step(\"before\", provider).GetAwaiter().GetResult();",
            "                    }",
            "                    finally",
            "                    {",
            "                        provider.Dispose();",
            "                        global::PartialProbe.Lifecycle.Step(\"after\", provider).GetAwaiter().GetResult();",
            "                    }",
            "                },",
            "                null,"), r.Host);
        Assert.Contains(Lines(
            "        catch",
            "        {",
            "            global::PartialProbe.Lifecycle.Step(\"after\", provider).GetAwaiter().GetResult();",
            "            global::PartialProbe.Lifecycle.Step(\"before\", provider).GetAwaiter().GetResult();",
            "            throw;",
            "        }"), r.Host);
    }

    [Fact]
    public void Lifecycle_AsyncStart_AwaitsStartersAndUndo()
    {
        var r = PartialHarness.Run(Plain("", "[MarkLifecycle]").Replace("[ServiceHost]", "[ServiceHost(ServiceConnectionType.Quic, AllowUntrustedPeers = true)]"));

        NoErrors(r);
        Assert.Contains("            await global::PartialProbe.Lifecycle.Step(\"start\", provider, cancelToken).ConfigureAwait(false);\n", r.Host);
        Assert.Contains(Lines(
            "            await global::PartialProbe.Lifecycle.Step(\"after\", provider).ConfigureAwait(false);",
            "            await global::PartialProbe.Lifecycle.Step(\"before\", provider).ConfigureAwait(false);",
            "            throw;"), r.Host);
        // onFinalize es sincrono en todos los transportes.
        Assert.Contains("global::PartialProbe.Lifecycle.Step(\"before\", provider).GetAwaiter().GetResult();", r.Host);
    }

    static string Lines(params string[] lines) => string.Join("\n", lines);

    [Fact]
    public void Unmarked_IsIdentical()
    {
        var r = PartialHarness.Run(GoldenInput("MemoryHost"));

        NoErrors(r);
        Assert.Equal(File.ReadAllText(Path.Combine(GoldenDir(), "MemoryHost", "Probe.Host.host.g.cs.txt")), r.Host);
    }

    [Fact]
    public void NotOptedIn_NoWriterRuns()
    {
        // Parciales cargados (como en un servidor de compilacion compartido) y todo marcado, pero sin LiteSpeedLinkPartials.
        var r = PartialHarness.RunNotOptedIn(GoldenInput("Processors")
            .Replace("    string Server(", "    [PartialProbe.MarkA, PartialProbe.MarkB, PartialProbe.MarkAll, PartialProbe.MarkThrow] string Server(")
            .Replace("    string Client(", "    [PartialProbe.MarkA, PartialProbe.MarkB, PartialProbe.MarkAll, PartialProbe.MarkToken] string Client(")
            .Replace("[ServiceHost]", "[PartialProbe.MarkContainer, ServiceHost]")
            .Replace("[ServiceClient]", "[PartialProbe.MarkContainer, PartialProbe.MarkAll, ServiceClient]"));

        NoErrors(r);
        Assert.DoesNotContain(r.All, d => d.Id is "SCLSL028" or "SCLSL029" or "LSLTA01");
        Assert.DoesNotContain(r.Sources.Values, s => s.StartsWith("// added by", StringComparison.Ordinal));

        var generated = r.Sources.Where(s => s.Key.Contains(".host") || s.Key.Contains(".client")).ToDictionary(s => s.Key + ".txt", s => s.Value);
        var golden = Path.Combine(GoldenDir(), "Processors");
        Assert.Equal(Directory.EnumerateFiles(golden, "*.g.cs.txt").Select(Path.GetFileName).Order(), generated.Keys.Order());

        foreach (var (name, text) in generated)
        {
            Assert.DoesNotContain("Counters", text);
            Assert.DoesNotContain("/*", text);
            Assert.Equal(File.ReadAllText(Path.Combine(golden, name)), text);
        }
    }

    [Fact]
    public void OptIn_ListsOnlySome()
    {
        // Solo TestA (con espacios, coma y un nombre que no esta cargado): MarkB y MarkThrow no hacen nada, y el nombre que no
        // esta cargado es SCLSL029 (un parcial que falta cambia la semantica).
        var r = PartialHarness.Run(Plain("[MarkA, MarkB, MarkThrow]"), new Dictionary<string, string>
        {
            [PartialHarness.PartialsOption] = " SourceCrafter.LiteSpeedLink.Partial.TestA , SourceCrafter.LiteSpeedLink.Partial.Missing;",
        });

        var missing = Assert.Single(r.Errors);
        Assert.Equal("SCLSL029", missing.Id);
        Assert.Contains("SourceCrafter.LiteSpeedLink.Partial.Missing", missing.GetMessage());
        Assert.Contains("listed in LiteSpeedLinkPartials but not loaded", missing.GetMessage());
        Assert.DoesNotContain(r.All, d => d.Id is "SCLSL028");
        var add = Handler(r.Host, "Add");
        Assert.Contains("var __a = global::PartialProbe.Counters.Enter(\"Add\");", add);
        Assert.DoesNotContain("Counters.Hit(\"B\")", add);
    }
}
