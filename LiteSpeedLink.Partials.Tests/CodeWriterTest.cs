using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SourceCrafter.LiteSpeedLink.Generation;

namespace LiteSpeedLink.Partials.Tests;

public class CodeWriterTest
{
    static readonly TypeDescriptor CalcType = new("global::App.ICalc", null, TypeKind.Interface, false, false, false);

    static ContainerDescriptor Container(PartialSide side = PartialSide.Host, ImmutableArray<ServiceDescriptor> services = default) =>
        new(side, "App", "Host", "global::App.Host", null!, null!, null!, LslTransport.Tcp, false, 0, 0,
            side is PartialSide.Client ? "global::App.Conn" : null, services.IsDefault ? [] : services);

    static CodeWriter Writer(string self = "", bool inLambda = false, bool canAwait = true, string? token = "__token",
        string? connection = null, PartialSide side = PartialSide.Host, Func<string>? lower = null, string? scope = null) =>
        new(Container(side), new EmissionContext(self, inLambda, canAwait, canAwait, token, connection, scope), lower ?? (() => ""));

    static ServiceDescriptor Service(string member, bool methodShaped, LslAsyncKind async = LslAsyncKind.None, LslLifetime lifetime = LslLifetime.Scoped) =>
        new(CalcType, CalcType with { FullName = "global::App.Calc", Kind = TypeKind.Class }, "", lifetime, async, member, methodShaped);

    [Fact]
    public void Await_CanAwait() => Assert.Equal("await x().ConfigureAwait(false)", Writer().Await("x()"));

    [Fact]
    public void Await_Sync() => Assert.Equal("x().GetAwaiter().GetResult()", Writer(canAwait: false).Await("x()"));

    [Fact]
    public void Using_Async_CanAwait() => Assert.Equal("await using var __t = e;", Writer().Using("__t", "e").Text);

    [Fact]
    public void Using_Disposable() => Assert.Equal("using var __t = e;", Writer(canAwait: false).Using("__t", "e", false).Text);

    [Fact]
    public void Using_Async_CannotAwait() => Assert.Throws<InvalidOperationException>(() => Writer(canAwait: false).Using("__t", "e"));

    [Fact]
    public void Member_Host_InLambda()
    {
        var w = Writer("__host.", inLambda: true);

        Assert.Equal("__host.__x", w.Member("__x"));
        Assert.Equal(["__host"], w.Captures);
    }

    [Fact]
    public void Member_Client_InLambda()
    {
        var w = Writer("__provider.", inLambda: true, side: PartialSide.Client, connection: "__connection");

        Assert.Equal("__provider.__x", w.Member("__x"));
        Assert.Equal(["__provider"], w.Captures);
    }

    [Fact]
    public void Member_OutsideLambda_NoCapture()
    {
        var w = Writer();

        Assert.Equal("__x", w.Member("__x"));
        Assert.Empty(w.Captures);
    }

    [Fact]
    public void Local_InLambda()
    {
        var w = Writer("__host.", inLambda: true);

        Assert.Equal("__turn", w.Local("__turn"));
        Assert.Equal(["__turn"], w.Captures);
    }

    [Fact]
    public void Local_OutsideLambda()
    {
        var w = Writer();

        Assert.Equal("__turn", w.Local("__turn"));
        Assert.Empty(w.Captures);
    }

    [Fact]
    public void Resolve_Property() => Assert.Equal("Calc", Writer().Resolve(Service("Calc", false)));

    [Fact]
    public void Resolve_MethodShaped() => Assert.Equal("GetCalc()", Writer().Resolve(Service("GetCalc", true)));

    [Fact]
    public void Resolve_Async_CanAwait() =>
        Assert.Equal("(await GetCalc().ConfigureAwait(false))", Writer().Resolve(Service("GetCalc", true, LslAsyncKind.ValueTask)));

    [Fact]
    public void Resolve_Async_Sync() =>
        Assert.Equal("GetCalc().GetAwaiter().GetResult()", Writer(canAwait: false).Resolve(Service("GetCalc", true, LslAsyncKind.Task)));

    [Fact]
    public void Resolve_WithSelf()
    {
        var w = Writer("__host.", inLambda: true);

        Assert.Equal("(await __host.GetCalc().ConfigureAwait(false))", w.Resolve(Service("GetCalc", true, LslAsyncKind.ValueTask)));
        Assert.Equal(["__host"], w.Captures);
    }

    [Fact]
    public void Resolve_Scoped_UsesScope_InLambda()
    {
        var w = Writer("__host.", inLambda: true, scope: "___scope.");

        Assert.Equal("___scope.Calc", w.Resolve(Service("Calc", false)));
        Assert.Equal(["___scope"], w.Captures);
        Assert.Equal("__host.Log", w.Resolve(Service("Log", false, lifetime: LslLifetime.Singleton)));
        Assert.Equal(["___scope", "__host"], w.Captures);
    }

    [Fact]
    public void Resolve_Scoped_OutsideLambda() =>
        Assert.Equal("___scope.Calc", Writer(scope: "___scope.").Resolve(Service("Calc", false)));

    [Fact]
    public void Token_Available() => Assert.Equal("@__token", Writer(token: "@__token", side: PartialSide.Client, connection: "__connection").Token);

    [Fact]
    public void Token_None() => Assert.Throws<InvalidOperationException>(() => Writer(token: null).Token);

    [Fact]
    public void Connection_OnClient() =>
        Assert.Equal("__connection.Dedicated", Writer(side: PartialSide.Client, connection: "__connection.Dedicated").Connection);

    [Fact]
    public void Connection_OnHost() => Assert.Throws<InvalidOperationException>(() => Writer().Connection);

    [Fact]
    public void Lower_IsEvaluatedOnce()
    {
        var calls = 0;
        var w = Writer(lower: () => { calls++; return "lower();"; });

        Assert.Equal("lower();", w.Lower);
        Assert.Equal("lower();", w.Lower);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Text_RendersAtDepthZero() =>
        Assert.Equal("a();\nb();\n\nc", Writer().Line("a();").Line("b();").Blank().Append("c").Text);

    [Fact]
    public void Codec_RoundTrips()
    {
        var compilation = CSharpCompilation.Create("codec");
        TypeDescriptor type = new("global::App.Calc?", null, TypeKind.Class, true, false, true);
        ServiceDescriptor service = new(CalcType, type, "k", LslLifetime.Transient, LslAsyncKind.Task, "GetCalc", true);
        ServiceDescriptor noMember = service with { MemberName = null, Key = "" };
        ContainerDescriptor container = new(PartialSide.Client, null, "Cli", "global::Cli", null!, compilation, null!, LslTransport.Quic,
            true, 2, 3, "global::Conn", [service, noMember]);
        UnitDescriptor unit = new(CalcType, "Calc", service, "Calc", "CalcClient");
        UnitDescriptor bare = new(CalcType, "Calc", null, null, null);
        ParameterDescriptor parameter = new("value", type, RefKind.Ref, true);
        OperationDescriptor operation = new(unit, -42L, "Add", null!, [parameter, parameter with { OnWire = false }], type, OperationShape.Stream, true);
        EmissionContext context = new("__provider.", true, false, true, null, "__connection", "___scope.");

        Assert.Equal(type, LslCodec.DecodeTypeDescriptor(LslCodec.Encode(type)));
        Assert.Equal(service, LslCodec.DecodeServiceDescriptor(LslCodec.Encode(service)));
        Assert.Equal(noMember, LslCodec.DecodeServiceDescriptor(LslCodec.Encode(noMember)));
        Assert.Equal(unit, LslCodec.DecodeUnitDescriptor(LslCodec.Encode(unit)));
        Assert.Equal(bare, LslCodec.DecodeUnitDescriptor(LslCodec.Encode(bare)));
        Assert.Equal(parameter, LslCodec.DecodeParameterDescriptor(LslCodec.Encode(parameter)));
        Assert.Equal(context, LslCodec.DecodeEmissionContext(LslCodec.Encode(context)));

        // ImmutableArray es IEquatable por referencia: las colecciones se comparan elemento a elemento.
        var decodedContainer = LslCodec.DecodeContainerDescriptor(LslCodec.Encode(container));
        Assert.Equal<ServiceDescriptor>(container.Services, decodedContainer.Services);
        Assert.Equal(container, decodedContainer with { Services = container.Services });
        Assert.Same(compilation, decodedContainer.Compilation);

        var decodedOperation = LslCodec.DecodeOperationDescriptor(LslCodec.Encode(operation));
        Assert.Equal<ParameterDescriptor>(operation.Parameters, decodedOperation.Parameters);
        Assert.Equal(operation, decodedOperation with { Parameters = operation.Parameters });
    }

    sealed class TestHostWriter : LslHostWriter
    {
        public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
        {
            base.WriteBeforeCall(op, w);
            w.Line(w.Local("__turn") + "." + op.MethodName + "();");
        }

        public override void OnContainer(in ContainerDescriptor container, PartialOutput output)
        {
            output.AddSource("Extra", "class " + container.ClassName + "Extra {}");
            output.AddDisposer("__grains", true);
            output.AddDisposer("__sync", false);
        }
    }

    [Fact]
    public void Write_DispatchesAspectAndReturnsCaptures()
    {
        OperationDescriptor op = new(new(CalcType, "Calc", null, null, null), 1, "Add", null!, [], CalcType, OperationShape.Unary, true);
        object?[] descriptor = [LslCodec.Encode(Container()), LslCodec.Encode(op)];
        List<string> captures = [];

        var text = LslWriterBase.__Write(new TestHostWriter(), (int)HostAspect.BeforeCall, descriptor,
            LslCodec.Encode(new EmissionContext("__host.", true, true, true, "__token", null, null)), () => "lower();", captures);

        Assert.Equal("lower();\n__turn.Add();", text);
        Assert.Equal(["__turn"], captures);
        // Un aspecto no sobrescrito devuelve la capa inferior tal cual.
        Assert.Equal("res", LslWriterBase.__Write(new TestHostWriter(), (int)HostAspect.Response, descriptor,
            LslCodec.Encode(new EmissionContext("", false, true, true, "__token", null, null)), () => "res", captures));
    }

    [Fact]
    public void OnContainer_ReturnsRows()
    {
        var rows = LslWriterBase.__OnContainer(new TestHostWriter(), LslCodec.Encode(Container()));

        Assert.Equal(3, rows.Length);
        Assert.Equal(["file", "Extra", "class HostExtra {}"], rows[0]);
        Assert.Equal(["disposer", "__grains", "2"], rows[1]);
        Assert.Equal(["disposer", "__sync", "1"], rows[2]);
    }
}
