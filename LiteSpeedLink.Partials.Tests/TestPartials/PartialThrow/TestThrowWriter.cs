using System;
using System.Linq;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.TestThrow;

/// <summary>Sobre <c>MarkThrow</c>, el aspecto previo a la llamada lanza: el generador debe dar SCLSL028.</summary>
public sealed class TestThrowWriter : LslHostWriter
{
    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        if (op.Method.GetAttributes().Any(a => a.AttributeClass?.Name == "MarkThrow"))
            throw new InvalidOperationException("boom");

        base.WriteBeforeCall(op, w);
    }
}
