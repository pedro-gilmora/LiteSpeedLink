using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using SourceCrafter.DependencyInjection.Generation;

namespace SourceCrafter.LiteSpeedLink.Generation;

/// <summary>
/// Cadena de escritores de un contenedor (un lado). Cada aspecto se compone de dentro afuera: el primer escritor (menor
/// <c>Priority</c>) queda justo encima del codigo de LSL y su <c>base</c> lo escribe; cada siguiente envuelve al anterior.
///
/// <para>
/// Sin ningun escritor que sobrescriba el aspecto, LSL escribe directo en su builder (sin pasar por texto): la salida es
/// identica a la de hoy. Con escritores, la capa inferior se renderiza a profundidad 0 como mucho una vez (tiene efectos:
/// miembros auxiliares, flags) y el texto final se anade con el builder de LSL, que lo sangra.
/// </para>
/// </summary>
internal sealed class AspectChain
{
    internal static readonly AspectChain Empty = new(PartialSide.Host, [], [], null!, null, "", [], []);

    private readonly PartialSide side;
    private readonly WriterBinding[] bindings;
    private readonly object[] instances;
    private readonly PartialContribution contribution;
    private readonly object?[]? containerRow;
    private readonly string containerName;
    private readonly bool[] dropped;

    /// <summary>Host: expresiones de <c>PartialOutput.AddStarter</c>, en orden de escritor.</summary>
    internal readonly IReadOnlyList<string> Starters;

    /// <summary>Host: expresiones de <c>PartialOutput.AddStopper</c> (y si van antes de los servicios), en orden de escritor.</summary>
    internal readonly IReadOnlyList<(string Awaitable, bool BeforeServices)> Stoppers;

    private AspectChain(PartialSide side, WriterBinding[] bindings, object[] instances, PartialContribution contribution, object?[]? containerRow, string containerName,
        IReadOnlyList<string> starters, IReadOnlyList<(string, bool)> stoppers)
    {
        Starters = starters;
        Stoppers = stoppers;
        this.side = side;
        this.bindings = bindings;
        this.instances = instances;
        this.contribution = contribution;
        this.containerRow = containerRow;
        this.containerName = containerName;
        dropped = new bool[bindings.Length];
    }

    /// <summary>
    /// Sin parciales activados devuelve <see cref="Empty"/> sin describir el contenedor. Si no, SCLSL029 por cada tipo que no
    /// se pudo enlazar y por cada nombre activado que no esta cargado; instancia los escritores del lado del contenedor,
    /// ejecuta su <c>OnContainer</c> y reenvia archivos, diagnosticos y liberadores a <paramref name="contribution"/>. Un
    /// escritor que falla aqui (SCLSL028) queda fuera de la cadena de este contenedor.
    /// </summary>
    internal static AspectChain Create(AnalyzerConfigOptions? options, Func<ContainerDescriptor> describe, PartialContribution contribution)
    {
        // Solo los parciales que la compilacion activa: el servidor de compilacion y el IDE comparten proceso entre
        // proyectos, y un parcial cargado como analizador de otro proyecto no debe cambiar la salida de este.
        var optedIn = OptedIn(options);

        if (optedIn.Count == 0) return Empty;

        var c = describe();
        var location = c.Symbol.Locations.FirstOrDefault();
        var loaded = LslPartialRegistry.Assemblies;

        // Un parcial activado que no se cargo cambiaria la semantica en silencio (p. ej. sin turno por clave).
        foreach (var name in optedIn.OrderBy(n => n, StringComparer.Ordinal))
            if (!loaded.Contains(name))
                contribution.ReportDiagnostic(Diagnostic.Create(ServiceHandlersGenerator.WriterNotBound, location, name, "listed in LiteSpeedLinkPartials but not loaded"));

        foreach (var (assembly, typeName, reason) in LslPartialRegistry.Failures)
            if (optedIn.Contains(assembly))
                contribution.ReportDiagnostic(Diagnostic.Create(ServiceHandlersGenerator.WriterNotBound, location, typeName, reason));

        List<WriterBinding> bindings = [];
        List<object> instances = [];
        List<string> starters = [];
        List<(string, bool)> stoppers = [];
        object?[]? row = null;

        foreach (var binding in LslPartialRegistry.Writers)
        {
            if (binding.Side != c.Side || !optedIn.Contains(binding.AssemblyName)) continue;

            object instance;

            try
            {
                instance = binding.Create();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                contribution.ReportDiagnostic(Diagnostic.Create(ServiceHandlersGenerator.WriterNotBound, location, binding.TypeName, Unwrap(e).Message));
                continue;
            }

            try
            {
                if (binding.OverridesOnContainer)
                    Forward(binding.OnContainer(instance, row ??= LslCodec.Encode(c)), contribution, starters, stoppers);

                bindings.Add(binding);
                instances.Add(instance);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                contribution.ReportDiagnostic(Diagnostic.Create(ServiceHandlersGenerator.WriterThrew, location,
                    binding.TypeName, nameof(LslWriterBase.OnContainer), c.ClassName, Unwrap(e).Message));
            }
        }

        return bindings.Count == 0
            ? Empty
            : new(c.Side, [.. bindings], [.. instances], contribution, row ?? LslCodec.Encode(c), c.ClassName, starters, stoppers);
    }

    private static readonly char[] OptInSeparators = [';', ','];

    /// <summary>Nombres simples de ensamblado listados en la propiedad MSBuild <c>LiteSpeedLinkPartials</c>.</summary>
    private static HashSet<string> OptedIn(AnalyzerConfigOptions? options) =>
        options != null && options.TryGetValue("build_property.LiteSpeedLinkPartials", out var value)
            ? new(value.Split(OptInSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal)
            : [];

    private static void Forward(object?[][] rows, PartialContribution contribution, List<string> starters, List<(string, bool)> stoppers)
    {
        foreach (var r in rows)
        {
            switch (r)
            {
                case ["file", string name, string code]: contribution.AddSource(name, code); break;
                case ["diagnostic", Diagnostic d]: contribution.ReportDiagnostic(d); break;
                case ["disposer", string member, string kind]: contribution.AddDisposer(member, (PartialDisposability)byte.Parse(kind)); break;
                case ["starter", string awaitable]: starters.Add(awaitable); break;
                case ["stopper", string awaitable, string before]: stoppers.Add((awaitable, before == "1")); break;
            }
        }
    }

    /// <summary>Algun escritor (que no haya lanzado antes en este contenedor) sobrescribe <paramref name="aspect"/>.</summary>
    internal bool Intercepts(int aspect)
    {
        for (var i = 0; i < bindings.Length; i++)
            if (!dropped[i] && bindings[i].Overrides(aspect)) return true;

        return false;
    }

    /// <summary>
    /// Escribe <paramref name="aspect"/> en <paramref name="target"/>: directo con <paramref name="lower"/> si nadie lo
    /// sobrescribe; si no, compone los escritores (interior a exterior) y anade el texto del exterior. Un escritor que lanza
    /// da SCLSL028, su capa se salta (se usa el texto de la inferior) y queda fuera del resto del contenedor. Devuelve las
    /// capturas pedidas (union, en orden).
    /// </summary>
    /// <param name="descriptor">Fila del objetivo (<see cref="LslCodec"/>): operacion, unidad, o <c>null</c> en los aspectos de contenedor.</param>
    internal IReadOnlyList<string> Write(int aspect, CodeBuilder target, object?[] descriptor, in EmissionContext ctx, Action<CodeBuilder> lower, Location? location)
    {
        if (!Intercepts(aspect))
        {
            lower(target);
            return [];
        }

        string? lowerText = null;
        Func<string> current = () => lowerText ??= Render(lower);
        List<string> captures = [];
        object?[] row = [containerRow, descriptor];
        var context = LslCodec.Encode(ctx);

        for (var i = 0; i < bindings.Length; i++)
        {
            if (dropped[i] || !bindings[i].Overrides(aspect)) continue;

            var (index, binding, instance, below) = (i, bindings[i], instances[i], current);
            string? text = null;

            current = () =>
            {
                if (text != null) return text;

                try
                {
                    text = binding.Write(instance, aspect, row, context, below, captures);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    contribution.ReportDiagnostic(Diagnostic.Create(ServiceHandlersGenerator.WriterThrew, location,
                        binding.TypeName, AspectName(aspect), TargetName(aspect, descriptor), Unwrap(e).Message));
                    // Su estado puede haber quedado a medias: no vuelve a escribir en este contenedor.
                    dropped[index] = true;
                    text = below();
                }

                return text;
            };
        }

        target.Append(current());
        return captures;
    }

    private static string Render(Action<CodeBuilder> lower)
    {
        CodeBuilder code = new();
        lower(code);
        return code.ToString();
    }

    private string AspectName(int aspect) => side is PartialSide.Host ? ((HostAspect)aspect).ToString() : ((ClientAspect)aspect).ToString();

    /// <summary>Operacion (<c>Unidad.Metodo</c>), unidad o contenedor, segun la fila del objetivo.</summary>
    private string TargetName(int aspect, object?[]? descriptor) => descriptor switch
    {
        [object?[] unit, _, string method, ..] when unit is [_, string unitName, ..] => unitName + "." + method,
        [_, string unitName, ..] when side is PartialSide.Client && aspect == (int)ClientAspect.UnitAccessor => unitName,
        _ => containerName
    };

    private static Exception Unwrap(Exception e) => e is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : e;
}
