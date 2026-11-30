using System.Linq;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.TestA;

/// <summary>
/// Prioridad 0 (la mas interna). Sobre <c>MarkA</c>: antes de la llamada entra en <c>Counters</c> (en streams, un
/// <c>using</c> que cubre la enumeracion) y la resolucion pasa por <c>Counters.Pass(__a, ...)</c>. Sobre <c>MarkAwait</c>:
/// antes de la llamada espera. Sobre <c>MarkAll</c> (operacion) y <c>MarkContainer</c> (contenedor): cada aspecto restante
/// envuelve su capa inferior en <c>/*Aspecto{*/ ... /*}Aspecto*/</c>; <c>WriteMembers</c> anade ademas <c>__MemberA</c>.
/// <c>OnContainer</c> solo actua en contenedores con <c>MarkContainer</c>.
/// </summary>
public sealed class TestAWriter : LslHostWriter
{
    private static readonly DiagnosticDescriptor Seen = new("LSLTA01", "TestA saw a container", "TestA saw '{0}'", "Test", DiagnosticSeverity.Info, true);

    public override int Priority => 0;

    internal static bool Has(ISymbol symbol, string mark) => symbol.GetAttributes().Any(a => a.AttributeClass?.Name == mark);

    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        base.WriteBeforeCall(op, w);

        if (Has(op.Method, "MarkA"))
        {
            if (op.Shape is OperationShape.Stream)
                w.Using("__a", "global::PartialProbe.Counters.EnterScope(\"" + op.MethodName + "\")", false);
            else
                w.Line("var __a = global::PartialProbe.Counters.Enter(\"" + op.MethodName + "\");");
        }

        // Task.Yield() no tiene ConfigureAwait: se espera una tarea ya completada (igual de valida para volver async el handler).
        if (Has(op.Method, "MarkAwait"))
            w.Line(w.Await("global::System.Threading.Tasks.Task.CompletedTask") + ";");

        // La unidad es scoped: Resolve la alcanza por el ambito de la peticion.
        if (Has(op.Method, "MarkSelf"))
            w.Line("_ = " + w.Resolve(op.Unit.Service!.Value) + ";");
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        // Self es el contenedor ("" o "__host."), nunca el ambito.
        if (Has(op.Method, "MarkSelf")) w.Append("/*self:" + w.Member("__x") + "*/");

        if (!Has(op.Method, "MarkA"))
        {
            base.WriteResolution(op, w);
            return;
        }

        w.Append("global::PartialProbe.Counters.Pass(" + w.Local("__a") + ", " + w.Lower + ")");
    }

    internal static void Wrap(ISymbol symbol, string mark, string aspect, CodeWriter w)
    {
        if (Has(symbol, mark))
            w.Append("/*" + aspect + "{*/").Append(w.Lower).Append("/*}" + aspect + "*/");
        else
            w.Append(w.Lower);
    }

    public override void WriteScope(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Scope", w);

    public override void WriteRequestRead(in OperationDescriptor op, CodeWriter w)
    {
        Wrap(op.Method, "MarkAll", "RequestRead", w);

        // Fija la regla OnWire del host: lee todo salvo el token, los resueltos por DI, el logger y los out.
        if (Has(op.Method, "MarkAll"))
            w.Append("/*wire:" + string.Join(",", op.Parameters.Where(p => p.OnWire).Select(p => p.Name)) + "*/");
    }

    public override void WriteInvocation(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Invocation", w);

    public override void WriteResponse(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Response", w);

    public override void WriteUsings(in ContainerDescriptor c, CodeWriter w) => Wrap(c.Symbol, "MarkContainer", "Usings", w);

    public override void WriteStart(in ContainerDescriptor c, CodeWriter w) => Wrap(c.Symbol, "MarkContainer", "Start", w);

    public override void WriteDispatch(in ContainerDescriptor c, CodeWriter w) => Wrap(c.Symbol, "MarkContainer", "Dispatch", w);

    public override void WriteMembers(in ContainerDescriptor c, CodeWriter w)
    {
        if (Has(c.Symbol, "MarkContainer"))
            w.Append("/*Members{*/").Append(w.Lower).Append("internal static int __MemberA() => 1;").Append("/*}Members*/");
        else
            w.Append(w.Lower);
    }

    public override void OnContainer(in ContainerDescriptor container, PartialOutput output)
    {
        // Ciclo de vida: Lifecycle registra el orden (start; al parar before, la liberacion del contenedor y after).
        if (Has(container.Symbol, "MarkLifecycle"))
        {
            output.AddStarter("global::PartialProbe.Lifecycle.Step(\"start\", provider, cancelToken)");
            output.AddStopper("global::PartialProbe.Lifecycle.Step(\"before\", provider)", true);
            output.AddStopper("global::PartialProbe.Lifecycle.Step(\"after\", provider)", false);
        }

        if (!Has(container.Symbol, "MarkContainer")) return;

        output.AddSource("PartialProbe.TestA", "// added by TestA\n"
            + (container.Namespace is { } ns ? "namespace " + ns + ";\n" : "")
            + "partial class " + container.ClassName + "\n{\n    private readonly global::PartialProbe.Disposable __probeA = new();\n}\n");
        output.ReportDiagnostic(Diagnostic.Create(Seen, container.Symbol.Locations.FirstOrDefault(), container.ClassName));
        output.AddDisposer("__probeA", false);
    }
}

/// <summary>
/// Cliente, prioridad 0. Sobre <c>MarkA</c> la conexion pasa por <c>Counters.Route(...)</c>; sobre <c>MarkCallAwait</c> la forma
/// de la llamada espera antes; sobre <c>MarkAll</c> (operacion, contrato o contenedor) cada aspecto restante envuelve su capa
/// inferior en <c>/*Aspecto{*/ ... /*}Aspecto*/</c>.
/// </summary>
public sealed class TestAClientWriter : LslClientWriter
{
    public override int Priority => 0;

    public override void WriteConnectionChoice(in OperationDescriptor op, CodeWriter w)
    {
        if (TestAWriter.Has(op.Method, "MarkA"))
            w.Append("global::PartialProbe.Counters.Route(" + w.Lower + ")");
        else if (TestAWriter.Has(op.Method, "MarkAwait"))
            w.Append("(" + w.Await("global::System.Threading.Tasks.Task.FromResult(" + w.Lower + ")") + ")");
        else
            base.WriteConnectionChoice(op, w);
    }

    public override void WriteConnection(in ContainerDescriptor c, CodeWriter w) => TestAWriter.Wrap(c.Symbol, "MarkAll", "Connection", w);

    public override void WriteUnitAccessor(in UnitDescriptor unit, CodeWriter w) => TestAWriter.Wrap(unit.Contract.Symbol!, "MarkAll", "UnitAccessor", w);

    public override void WriteCallShape(in OperationDescriptor op, CodeWriter w)
    {
        // Espera antes de la llamada: basta para volver async un metodo que LSL emitiria directo.
        if (TestAWriter.Has(op.Method, "MarkCallAwait"))
            w.Line(w.Await("global::System.Threading.Tasks.Task.CompletedTask") + ";").Append(w.Lower);
        else
            TestAWriter.Wrap(op.Method, "MarkAll", "CallShape", w);
    }

    public override void WriteRequestWriter(in OperationDescriptor op, CodeWriter w)
    {
        TestAWriter.Wrap(op.Method, "MarkAll", "RequestWriter", w);

        // Fija la regla OnWire del cliente: viaja todo salvo el token y los out.
        if (TestAWriter.Has(op.Method, "MarkAll"))
            w.Append("/*wire:" + string.Join(",", op.Parameters.Where(p => p.OnWire).Select(p => p.Name)) + "*/");
    }

    public override void WriteResponseReader(in OperationDescriptor op, CodeWriter w) => TestAWriter.Wrap(op.Method, "MarkAll", "ResponseReader", w);
}
