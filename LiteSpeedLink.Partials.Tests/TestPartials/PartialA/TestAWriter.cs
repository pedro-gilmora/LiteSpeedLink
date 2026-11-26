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

    private static bool Has(ISymbol symbol, string mark) => symbol.GetAttributes().Any(a => a.AttributeClass?.Name == mark);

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
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        if (!Has(op.Method, "MarkA"))
        {
            base.WriteResolution(op, w);
            return;
        }

        w.Append("global::PartialProbe.Counters.Pass(" + w.Local("__a") + ", " + w.Lower + ")");
    }

    private static void Wrap(ISymbol symbol, string mark, string aspect, CodeWriter w)
    {
        if (Has(symbol, mark))
            w.Append("/*" + aspect + "{*/").Append(w.Lower).Append("/*}" + aspect + "*/");
        else
            w.Append(w.Lower);
    }

    public override void WriteScope(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Scope", w);

    public override void WriteRequestRead(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "RequestRead", w);

    public override void WriteInvocation(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Invocation", w);

    public override void WriteResponse(in OperationDescriptor op, CodeWriter w) => Wrap(op.Method, "MarkAll", "Response", w);

    // La cabecera empieza con #nullable: una directiva tiene que ir sola al principio de su linea.
    public override void WriteUsings(in ContainerDescriptor c, CodeWriter w)
    {
        if (Has(c.Symbol, "MarkContainer"))
            w.Line("/*Usings{*/").Line(w.Lower).Line("/*}Usings*/");
        else
            w.Append(w.Lower);
    }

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
        if (!Has(container.Symbol, "MarkContainer")) return;

        output.AddSource("PartialProbe.TestA", "// added by TestA\n"
            + (container.Namespace is { } ns ? "namespace " + ns + ";\n" : "")
            + "partial class " + container.ClassName + "\n{\n    private readonly global::PartialProbe.Disposable __probeA = new();\n}\n");
        output.ReportDiagnostic(Diagnostic.Create(Seen, container.Symbol.Locations.FirstOrDefault(), container.ClassName));
        output.AddDisposer("__probeA", false);
    }
}
