using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using SourceCrafter.LiteSpeedLink.Generation;

namespace SourceCrafter.LiteSpeedLink.Partial.Grains;

/// <summary>
/// Una unidad <c>[Grain]</c> del host: su validez se decide una vez por contrato. Una unidad invalida solo aporta
/// diagnosticos y se genera como LSL normal.
/// </summary>
internal sealed class GrainModel
{
    private const string Category = "SourceCrafter.LiteSpeedLink.Grains";
    private const string GrainAttribute = "SourceCrafter.LiteSpeedLink.GrainAttribute";
    private const string GrainKeyAttribute = "SourceCrafter.LiteSpeedLink.GrainKeyAttribute";
    private const string InterleaveAttribute = "SourceCrafter.LiteSpeedLink.InterleaveAttribute";
    private const string ServiceUnit = "SourceCrafter.LiteSpeedLink.IServiceUnit";

    private static readonly DiagnosticDescriptor KeyCount = new("LSLGR001", "Grain operation needs exactly one [GrainKey]",
        "Operation '{1}' of grain unit '{0}' must have exactly one [GrainKey] parameter.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor MixedKeys = new("LSLGR002", "Grain unit with mixed [GrainKey] types",
        "Grain unit '{0}' uses different [GrainKey] types across its operations.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor NotTransient = new("LSLGR003", "Grain unit not registered Transient",
        "Grain unit '{0}' must be registered Transient and exposed by the container ([ServiceProvider(exportTransients: true)]).", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor AsyncResolved = new("LSLGR004", "Grain unit resolved asynchronously",
        "Grain unit '{0}' is resolved asynchronously; async factories are not supported for grains yet.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor KeyOffWire = new("LSLGR005", "[GrainKey] parameter not on the wire",
        "The [GrainKey] parameter of '{1}' in '{0}' must travel on the wire (not a CancellationToken, [Service] or out parameter).",
        Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor BadTimeouts = new("LSLGR006", "Grain unit with non-positive timeouts",
        "Grain unit '{0}' has invalid timeouts: IdleTimeoutMs and TurnTimeoutMs must be positive.", Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ReferenceKey = new("LSLGR007", "[GrainKey] type without value equality",
        "The [GrainKey] type '{1}' of grain unit '{0}' must have value equality: use a value type, string, a record, or a type implementing IEquatable<T>.",
        Category, DiagnosticSeverity.Error, true);

    private GrainModel(string unitName, string field, string grainFullName, string memberCall) =>
        (UnitName, Field, GrainFullName, MemberCall) = (unitName, field, grainFullName, memberCall);

    /// <summary>El nombre de la unidad: el del contrato sin la <c>I</c> inicial (como <c>UnitDescriptor.Name</c>).</summary>
    public string UnitName { get; }

    /// <summary>
    /// Tipo de la instancia en la tabla: el contrato expuesto, que es el tipo del miembro del contenedor y el que LSL invoca
    /// (sin conversion y valido con implementaciones explicitas).
    /// </summary>
    public string GrainFullName { get; }

    /// <summary>Acceso del contenedor a la implementacion: <c>Member</c> o <c>Member()</c>.</summary>
    public string MemberCall { get; }

    public string KeyFullName { get; private set; } = "";

    public int IdleTimeoutMs { get; private set; } = 900_000;

    public int TurnTimeoutMs { get; private set; } = 30_000;

    public bool Reentrant { get; private set; }

    public List<Diagnostic> Diagnostics { get; } = [];

    public bool IsValid => Diagnostics.Count == 0;

    /// <summary>Campo de la tabla: lleva el nombre del miembro del contenedor, unico aunque dos contratos se llamen igual.</summary>
    public string Field { get; }

    /// <summary>Si <paramref name="contract"/> es una unidad de servicio de LSL.</summary>
    public static bool IsUnit(ITypeSymbol contract) => contract.AllInterfaces.Any(i => i.ToDisplayString() == ServiceUnit);

    public static bool IsKey(IParameterSymbol p) => Has(p, GrainKeyAttribute);

    public static bool IsInterleaved(IMethodSymbol m) => Has(m, InterleaveAttribute);

    /// <summary>El modelo de la unidad, o <see langword="null"/> si su implementacion no lleva <c>[Grain]</c>.</summary>
    public static GrainModel? Create(ITypeSymbol contract, in ServiceDescriptor service)
    {
        if (service.Implementation.Symbol is not { } impl
            || impl.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == GrainAttribute) is not { } grain)
            return null;

        var name = contract.Name is ['I', var second, ..] && char.IsUpper(second) ? contract.Name.Substring(1) : contract.Name;
        var field = "__grains_" + new string((service.MemberName ?? name).Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        GrainModel model = new(name, field, service.Export.FullName, service.MemberName + (service.MemberIsMethodShaped ? "()" : ""));
        var unitLocation = impl.Locations.FirstOrDefault();

        foreach (var arg in grain.NamedArguments)
        {
            switch (arg.Key)
            {
                case "IdleTimeoutMs" when arg.Value.Value is int idle: model.IdleTimeoutMs = idle; break;
                case "TurnTimeoutMs" when arg.Value.Value is int turn: model.TurnTimeoutMs = turn; break;
                case "Reentrant" when arg.Value.Value is bool reentrant: model.Reentrant = reentrant; break;
            }
        }

        if (model.IdleTimeoutMs <= 0 || model.TurnTimeoutMs <= 0)
            model.Diagnostics.Add(Diagnostic.Create(BadTimeouts, unitLocation, name));

        // Sin miembro expuesto (un transient sin exportTransients) la tabla no tiene de donde crear la instancia.
        if (service.Lifetime is not LslLifetime.Transient || service.MemberName is null)
            model.Diagnostics.Add(Diagnostic.Create(NotTransient, unitLocation, name));

        if (service.AsyncKind is not LslAsyncKind.None)
            model.Diagnostics.Add(Diagnostic.Create(AsyncResolved, unitLocation, name));

        ITypeSymbol? keyType = null;
        var mixed = false;

        foreach (var method in contract.GetMembers().OfType<IMethodSymbol>())
        {
            if (method is not { MethodKind: MethodKind.Ordinary, IsStatic: false }) continue;

            var keys = method.Parameters.Where(IsKey).ToArray();

            if (keys.Length != 1)
            {
                model.Diagnostics.Add(Diagnostic.Create(KeyCount, method.Locations.FirstOrDefault(), name, method.Name));
                continue;
            }

            var key = keys[0];

            if (!OnWire(key))
            {
                model.Diagnostics.Add(Diagnostic.Create(KeyOffWire, key.Locations.FirstOrDefault() ?? method.Locations.FirstOrDefault(), name, method.Name));
                continue;
            }

            if (keyType is null) keyType = key.Type;
            else if (!SymbolEqualityComparer.Default.Equals(keyType, key.Type)) mixed = true;
        }

        if (mixed) model.Diagnostics.Add(Diagnostic.Create(MixedKeys, unitLocation, name));
        else if (keyType is not null && !HasValueEquality(keyType))
            model.Diagnostics.Add(Diagnostic.Create(ReferenceKey, unitLocation, name, keyType.ToDisplayString()));

        if (keyType is not null) model.KeyFullName = keyType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        return model;
    }

    /// <summary>
    /// La tabla busca por <c>Equals</c>/<c>GetHashCode</c>: con igualdad por referencia cada llamada traeria una clave nueva y crearia
    /// otra activacion.
    /// </summary>
    private static bool HasValueEquality(ITypeSymbol type) =>
        type.IsValueType
        || type.SpecialType is SpecialType.System_String
        || type.IsRecord
        || type is { TypeKind: TypeKind.Class } && type.AllInterfaces.Any(i =>
            i.OriginalDefinition.ToDisplayString() == "System.IEquatable<T>"
            && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));

    /// <summary>La misma regla que el host aplica para leer un parametro de la peticion.</summary>
    private static bool OnWire(IParameterSymbol p) =>
        p.RefKind is not RefKind.Out
        && p.Type.ToDisplayString() != "System.Threading.CancellationToken"
        && !(p.Type is INamedTypeSymbol { IsGenericType: true } logger && logger.ConstructedFrom.ToDisplayString() == "Microsoft.Extensions.Logging.ILogger<TCategoryName>")
        && !p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is
            "SourceCrafter.DependencyInjection.Attributes.SingletonAttribute"
            or "SourceCrafter.DependencyInjection.Attributes.ScopedAttribute"
            or "SourceCrafter.DependencyInjection.Attributes.TransientAttribute");

    private static bool Has(ISymbol symbol, string attribute) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);
}
