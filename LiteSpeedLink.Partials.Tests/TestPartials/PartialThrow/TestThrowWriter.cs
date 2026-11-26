using System;
using System.Linq;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.TestThrow;

/// <summary>
/// Sobre <c>MarkThrow</c>, el aspecto previo a la llamada lanza; sobre <c>MarkThrowRead</c>, la lectura de la peticion lanza
/// tras leer <c>Lower</c>: el generador debe dar SCLSL028 y dejar el escritor fuera del resto del contenedor. Prioridad -1
/// (la mas interna): su capa inferior es la de LSL, asi que la recuperacion tras el fallo vuelve a pedir el texto de LSL y
/// solo el memo evita renderizarlo (y emitir su lector) dos veces.
/// </summary>
public sealed class TestThrowWriter : LslHostWriter
{
    public override int Priority => -1;

    private static bool Has(OperationDescriptor op, string mark) => op.Method.GetAttributes().Any(a => a.AttributeClass?.Name == mark);

    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        if (Has(op, "MarkThrow"))
            throw new InvalidOperationException("boom");

        base.WriteBeforeCall(op, w);
    }

    public override void WriteRequestRead(in OperationDescriptor op, CodeWriter w)
    {
        if (Has(op, "MarkThrowRead"))
        {
            _ = w.Lower;
            throw new InvalidOperationException("boom after lower");
        }

        base.WriteRequestRead(op, w);
    }
}
