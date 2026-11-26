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
