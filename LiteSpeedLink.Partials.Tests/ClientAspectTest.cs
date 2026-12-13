using System.Text.RegularExpressions;

namespace LiteSpeedLink.Partials.Tests;

/// <summary>
/// Aspectos del cliente con los parciales de prueba cargados: TestA (<c>MarkA</c>: conexion por <c>Counters.Route</c>;
/// <c>MarkAll</c>: envuelve cada aspecto) y TestB (<c>MarkB</c>: conexion por <c>__provider.__altConnection</c>;
/// <c>MarkToken</c>: usa el token).
/// </summary>
public class ClientAspectTest
{
    const string Usings = """
        using SourceCrafter.DependencyInjection.Attributes;
        using SourceCrafter.LiteSpeedLink;
        using PartialProbe;

        namespace Probe;

        public sealed class Trim : IPipeline<string>
        {
            public (ResponseStatus, string) Process(string input) => (ResponseStatus.Success, input.Trim());
        }

        public sealed class Log : IMiddleware, IAsyncMiddleware
        {
            public TRes Invoke<TState, TRes>(TState state, Func<TState, TRes> next) => next(state);
            public ValueTask<TRes> InvokeAsync<TState, TRes>(TState state, Func<TState, CancellationToken, ValueTask<TRes>> next, CancellationToken token) => next(state, token);
        }

        """;

    static string Client(string members, string clientMarks = "", string contractMarks = "", string transport = "") => Usings + $$"""
        {{contractMarks}}
        public interface IContract : IServiceUnit
        {
        {{members}}
        }

        {{clientMarks}}
        [ServiceClient{{transport}}]
        [ServiceUnit<IContract>]
        [ServiceProvider]
        [Singleton<Trim>, Singleton<Log>]
        public sealed partial class Client;
        """;

    static string Contract(PartialHarness.Result r) => r.Sources.Single(s => s.Key.Contains(".Contract.client")).Value;

    /// <summary>Texto del miembro <paramref name="name"/> del cliente anidado (desde su firma hasta el siguiente miembro).</summary>
    static string Method(string client, string name)
    {
        var at = Regex.Match(client, @"\n {8}(public|private)[^\n]* " + name + @"\(");
        Assert.True(at.Success, "no method " + name + "\n" + client);
        var end = Regex.Match(client[(at.Index + 1)..], @"\n\n {8}(?! )|\n {4}\}");
        return client.Substring(at.Index + 1, end.Index);
    }

    static void NoErrors(PartialHarness.Result r) => Assert.True(r.Errors.Count == 0, string.Join("\n", r.Errors));

    [Fact]
    public void ConnectionChoice_Raw_Processed_Stream()
    {
        var r = PartialHarness.Run(Client("""
                [MarkA] int Add(int a, int b);
                [MarkA] string Shout([ClientProcessor<Trim>] string s);
                [MarkA] IEnumerable<int> Range(int n);
                int Sub(int a, int b);
            """));

        NoErrors(r);
        var client = Contract(r);

        foreach (var name in (string[])["Add", "AddAsync", "Shout", "ShoutAsync", "Range", "RangeAsync"])
            Assert.Contains("global::PartialProbe.Counters.Route(__connection)", Method(client, name));

        Assert.DoesNotContain("Counters", Method(client, "Sub"));
        Assert.DoesNotContain("Counters", Method(client, "SubAsync"));
    }

    [Fact]
    public void ConnectionChoice_TypedPath()
    {
        var r = PartialHarness.Run(Client("[MarkA] IEnumerable<int> Range(ref int n);"));

        // La ruta tipada ya emite IEnumerable sin argumentos de tipo (CS0305, igual sin el parcial): el escritor no anade errores.
        Assert.True(r.Errors.All(d => d.Id == "CS0305"), string.Join("\n", r.Errors));
        Assert.DoesNotContain(r.All, d => d.Id is "SCLSL028" or "SCLSL029");
        var client = Contract(r);
        Assert.Contains("return global::PartialProbe.Counters.Route(__connection).GetAsync<", Method(client, "RangeAsync"));
        Assert.Contains("global::PartialProbe.Counters.Route(__connection).Get<", Method(client, "Range"));
    }

    [Fact]
    public void ConnectionChoice_Member_KeepsProvider_InLambdas()
    {
        // Con middleware y processors: __provider viaja en el estado de la lambda static (captura pedida por Member).
        var r = PartialHarness.Run(Client("""
                [MarkB, ClientMiddleware<Log>] int Hit(int n);
                [MarkB, ClientMiddleware<Log>] void Ping();
                [MarkB, ClientMiddleware<Log>] string Shout([ClientProcessor<Trim>] string s);
                int Plain(int n);
            """));

        NoErrors(r);
        var client = Contract(r);

        foreach (var name in (string[])["Hit", "HitAsync", "Shout", "ShoutAsync"])
        {
            var method = Method(client, name);
            Assert.Matches(@"Invoke(Async)?\(\([^)]*\b__provider\b[^)]*\),", method);
            Assert.Contains("=> __s.__provider.__altConnection.GetRaw", method);
        }

        // Unico elemento del estado: la lambda lo recibe directamente como __s.
        Assert.Contains("__s.__altConnection.GetRaw(", Method(client, "Ping"));
        Assert.DoesNotContain("__altConnection", Method(client, "Plain"));

        // Sin middleware ni processors solo la conexion elegida usa __provider: el constructor lo conserva.
        var plain = PartialHarness.Run(Client("""
                [MarkB] int Add(int a, int b);
                int Sub(int a, int b);
            """));

        NoErrors(plain);
        var plainClient = Contract(plain);
        Assert.Contains("Connection __connection, Client __provider) : global::Probe.IContract", plainClient);
        Assert.Contains("new(__connection, this)", plainClient);
        // TestA liga CallShape: el metodo async ya no es directo, espera la llamada.
        Assert.Contains("__provider.__altConnection.GetRawAsync(", Method(plainClient, "AddAsync"));
        Assert.Contains("return __provider.__altConnection.GetRaw(", Method(plainClient, "Add"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("(ServiceConnectionType.Udp)")]
    [InlineData("(ServiceConnectionType.Tcp)")]
    [InlineData("(ServiceConnectionType.Quic)")]
    [InlineData("(ServiceConnectionType.Local)")]
    public void AltConnection_MatchesConnectionField(string transport)
    {
        // __altConnection (TestB.OnContainer) se declara con ConnectionTypeFullName: debe ser el tipo real de __connection.
        var r = PartialHarness.Run(Client("[MarkB] int Add(int a, int b);", transport: transport));

        NoErrors(r);
        Assert.Contains("__provider.__altConnection", Contract(r));
    }

    [Fact]
    public void Token_InSyncVariant_GivesSCLSL028()
    {
        var r = PartialHarness.Run(Client("[MarkToken] int Add(int a, int b);"));

        Assert.Contains(r.All, d => d.Id == "SCLSL028" && d.GetMessage() is var m
            && m.Contains("TestB") && m.Contains("ConnectionChoice") && m.Contains("Contract.Add"));
        Assert.True(r.Errors.All(d => d.Id == "SCLSL028"), string.Join("\n", r.Errors));
        var client = Contract(r);
        Assert.Contains("__connection /*@__token*/.GetRawAsync(", Method(client, "AddAsync"));
        Assert.Contains("return __connection.GetRaw(", Method(client, "Add"));
    }

    [Fact]
    public void AwaitingConnectionChoice_DirectMethodBecomesAsync()
    {
        var r = PartialHarness.Run(Client("[MarkAwait] int Add(int a, int b);"));

        NoErrors(r);
        var client = Contract(r);
        var add = Method(client, "AddAsync");
        Assert.Contains("public async global::System.Threading.Tasks.ValueTask<int> AddAsync(", add);
        Assert.Contains("(await global::System.Threading.Tasks.Task.FromResult(__connection).ConfigureAwait(false)).GetRawAsync(", add);
        Assert.Contains("(global::System.Threading.Tasks.Task.FromResult(__connection).GetAwaiter().GetResult()).GetRaw(", Method(client, "Add"));
    }

    [Fact]
    public void AwaitingCallShape_DirectMethodBecomesAsync()
    {
        var r = PartialHarness.Run(Client("[MarkCallAwait] int Add(int a, int b);"));

        NoErrors(r);
        var client = Contract(r);
        var add = Method(client, "AddAsync");
        Assert.Contains("public async global::System.Threading.Tasks.ValueTask<int> AddAsync(", add);
        Assert.Contains("await global::System.Threading.Tasks.Task.CompletedTask.ConfigureAwait(false);", add);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", add);
        var sync = Method(client, "Add");
        Assert.Contains("global::System.Threading.Tasks.Task.CompletedTask.GetAwaiter().GetResult();", sync);
        Assert.DoesNotContain("await ", sync);
    }

    [Fact]
    public void OnWire_ExcludesTokenAndOut()
    {
        var r = PartialHarness.Run(Client("[MarkAll] int Mix(int a, ref int b, out int c, CancellationToken ct);"));

        NoErrors(r);
        Assert.Contains("/*}RequestWriter*//*wire:a,b*/", Contract(r));
    }

    [Fact]
    public void EachClientAspect_WrapsItsSegment()
    {
        var r = PartialHarness.Run(Client("""
                [MarkAll] int Add(int a, int b);
                int Sub(int a, int b);
            """, "[MarkAll]", "[MarkAll]"));

        NoErrors(r);
        var all = string.Join("\n", r.Sources.Where(s => s.Key.Contains(".client")).Select(s => s.Value));

        foreach (var (aspect, fragment) in ((string, string)[])[
            ("Connection", "__connection ="),
            ("UnitAccessor", "__servicesLock"),
            ("CallShape", "GetRawAsync("),
            ("RequestWriter", "__Req0"),
            ("ResponseReader", "__Res0")])
        {
            var segments = Regex.Matches(all, @"/\*" + aspect + @"\{\*/(.*?)/\*\}" + aspect + @"\*/", RegexOptions.Singleline);
            Assert.True(segments.Any(s => s.Groups[1].Value.Contains(fragment, StringComparison.Ordinal)), aspect + ":\n" + all);
        }

        var client = Contract(r);
        Assert.DoesNotContain("/*", Method(client, "Sub"));
        Assert.DoesNotContain("/*", Method(client, "SubAsync"));
    }
}
