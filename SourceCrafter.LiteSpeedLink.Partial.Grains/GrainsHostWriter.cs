using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// Unidades <c>[Grain]</c>: un <c>GrainTable</c> por unidad en el contenedor; cada operacion entra en el turno de su clave antes
/// de la llamada (fuera del middleware y del reintento) y se resuelve con la instancia de esa clave. El resto queda intacto.
/// </summary>
public sealed class GrainsHostWriter : LslHostWriter
{
    // Una instancia por contenedor y pasada: la cache no necesita bloqueos.
    private readonly Dictionary<ITypeSymbol, GrainModel?> models = new(SymbolEqualityComparer.Default);

    public override int Priority => 0;

    public override void WriteMembers(in ContainerDescriptor c, CodeWriter w)
    {
        base.WriteMembers(c, w);

        foreach (var model in Models(c))
            if (model.IsValid)
                w.Line("private readonly global::SourceCrafter.LiteSpeedLink.GrainTable<" + model.KeyFullName + ", " + model.GrainFullName + "> "
                    + model.Field + " = new(" + model.IdleTimeoutMs + ", " + model.TurnTimeoutMs + ");");
    }

    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        base.WriteBeforeCall(op, w);

        if (Valid(op) is not { } model) return;

        var key = op.Method.Parameters.First(GrainModel.IsKey).Name;
        var exclusive = !(model.Reentrant || GrainModel.IsInterleaved(op.Method));
        var host = w.Member("") is { Length: > 0 } self ? self.TrimEnd('.') : "this";

        w.Using("__grain", w.Await(w.Member(model.Field) + ".EnterAsync(" + w.Local(key) + ", " + host + ", static __h => __h." + model.MemberCall
            + ", " + (exclusive ? "true" : "false") + ", " + w.Token + ")"), false);
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        if (Valid(op) is null)
            base.WriteResolution(op, w);
        else
            w.Append(w.Local("__grain") + ".Grain");
    }

    public override void OnContainer(in ContainerDescriptor container, PartialOutput output)
    {
        foreach (var model in Models(container))
        {
            foreach (var d in model.Diagnostics) output.ReportDiagnostic(d);

            if (model.IsValid) output.AddDisposer(model.Field, true);
        }
    }

    private GrainModel? Valid(in OperationDescriptor op) =>
        op.Unit is { Contract.Symbol: { } contract, Service: { } service } && Model(contract, service) is { IsValid: true } model ? model : null;

    private GrainModel? Model(ITypeSymbol contract, in ServiceDescriptor service)
    {
        if (!models.TryGetValue(contract, out var model)) models[contract] = model = GrainModel.Create(contract, service);

        return model;
    }

    /// <summary>Los modelos de las unidades <c>[Grain]</c> del contenedor, uno por contrato.</summary>
    private IEnumerable<GrainModel> Models(ContainerDescriptor c)
    {
        HashSet<ITypeSymbol> seen = new(SymbolEqualityComparer.Default);

        foreach (var service in c.Services)
            if (service.Export.Symbol is { } contract && GrainModel.IsUnit(contract) && seen.Add(contract) && Model(contract, service) is { } model)
                yield return model;
    }
}
