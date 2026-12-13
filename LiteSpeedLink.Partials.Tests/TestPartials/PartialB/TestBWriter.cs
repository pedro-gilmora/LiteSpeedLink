using System.Linq;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.TestB;

/// <summary>
/// Prioridad 1 (envuelve a TestA). Sobre <c>MarkB</c>: anade <c>Counters.Hit("B")</c> tras la capa inferior y lee
/// <c>Lower</c> antes de llamar a <c>base</c> en la lectura de la peticion (memo). Sobre <c>MarkReplace</c>: reemplaza la
/// resolucion sin llamar a <c>base</c>.
/// </summary>
public sealed class TestBWriter : LslHostWriter
{
    public override int Priority => 1;

    private static bool Has(ISymbol symbol, string mark) => symbol.GetAttributes().Any(a => a.AttributeClass?.Name == mark);

    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        base.WriteBeforeCall(op, w);

        if (Has(op.Method, "MarkB")) w.Line("global::PartialProbe.Counters.Hit(\"B\");");
    }

    public override void WriteRequestRead(in OperationDescriptor op, CodeWriter w)
    {
        if (Has(op.Method, "MarkB")) _ = w.Lower;

        base.WriteRequestRead(op, w);
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        if (Has(op.Method, "MarkReplace"))
            w.Append("new " + op.Unit.Service!.Value.Implementation.FullName + "()");
        else
            base.WriteResolution(op, w);
    }
}

/// <summary>
/// Cliente, prioridad 1. Sobre <c>MarkB</c> reemplaza la conexion por el miembro <c>__altConnection</c> del contenedor (que
/// anade su <c>OnContainer</c>); sobre <c>MarkToken</c> anade el token como comentario (en la variante sync lanza: SCLSL028).
/// </summary>
public sealed class TestBClientWriter : LslClientWriter
{
    public override int Priority => 1;

    private static bool Has(ISymbol symbol, string mark) => symbol.GetAttributes().Any(a => a.AttributeClass?.Name == mark);

    public override void WriteConnectionChoice(in OperationDescriptor op, CodeWriter w)
    {
        if (Has(op.Method, "MarkB"))
        {
            w.Append(w.Member("__altConnection"));
            return;
        }

        base.WriteConnectionChoice(op, w);

        if (Has(op.Method, "MarkToken")) w.Append(" /*" + w.Token + "*/");
    }

    public override void OnContainer(in ContainerDescriptor container, PartialOutput output) =>
        output.AddSource("PartialProbe.TestB." + container.ClassName, "// added by TestB\n"
            + (container.Namespace is { Length: > 0 } ns ? "namespace " + ns + ";\n" : "")
            + "partial class " + container.ClassName + "\n{\n    internal " + container.ConnectionTypeFullName + " __altConnection => __connection;\n}\n");
}
