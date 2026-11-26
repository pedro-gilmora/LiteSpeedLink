using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace SourceCrafter.LiteSpeedLink.Generation;

/// <summary>
/// Registro de los escritores de los parciales LSL: ensamblados cargados cuyo nombre empieza por
/// <c>SourceCrafter.LiteSpeedLink.Partial</c>. Espejo del <c>PartialGeneratorRegistry</c> de DI: sin E/S (RS1035), se
/// mira lo que el anfitrion ya cargo, en todos los contextos de carga, y se vuelve a barrer mientras cambie el conteo
/// (Roslyn carga los analizadores de forma perezosa).
///
/// <para>
/// El enlace es por nombre completo y reflexion: el contrato del parcial es su propia copia, con otros <see cref="Type"/>.
/// Un tipo que deriva de un escritor base pero no se puede construir ni enlazar queda en <see cref="Failures"/>
/// (SCLSL029 en cada contenedor), nunca se ignora en silencio.
/// </para>
///
/// <para>
/// Descubrir no es aplicar: el servidor de compilacion y el IDE comparten proceso entre proyectos, asi que aqui aparecen
/// tambien los parciales de otros proyectos. Cada escritor y cada fallo guardan su ensamblado para que
/// <c>AspectChain</c> aplique solo los que la compilacion activa (<c>LiteSpeedLinkPartials</c>).
/// </para>
/// </summary>
internal static class LslPartialRegistry
{
    internal const string PartialAssemblyPrefix = "SourceCrafter.LiteSpeedLink.Partial";

    private static readonly object gate = new();
    private static WriterBinding[] writers = [];
    private static (string Assembly, string TypeName, string Reason)[] failures = [];
    private static HashSet<string> assemblies = [];
    private static int scannedAssemblies = -1;

    /// <summary>Escritores enlazados de ambos lados, por <c>Priority</c> ascendente y nombre de tipo.</summary>
    internal static IReadOnlyList<WriterBinding> Writers
    {
        get { Scan(); return writers; }
    }

    internal static IReadOnlyList<(string Assembly, string TypeName, string Reason)> Failures
    {
        get { Scan(); return failures; }
    }

    /// <summary>Nombres simples de los ensamblados parciales cargados (con o sin escritores).</summary>
    internal static IReadOnlyCollection<string> Assemblies
    {
        get { Scan(); return assemblies; }
    }

    private static void Scan()
    {
        lock (gate)
        {
            var loaded = EnumerateCandidates().ToArray();

            if (loaded.Length == scannedAssemblies) return;

            scannedAssemblies = loaded.Length;
            (writers, failures) = Discover(loaded);
            assemblies = new(loaded.Select(a => a.GetName().Name ?? "?"), StringComparer.Ordinal);
        }
    }

    private static IEnumerable<Assembly> EnumerateCandidates()
    {
        foreach (var context in AssemblyLoadContext.All)
            foreach (var assembly in context.Assemblies)
                if (assembly.GetName().Name is { } name && name.StartsWith(PartialAssemblyPrefix, StringComparison.Ordinal))
                    yield return assembly;
    }

    private static (WriterBinding[], (string, string, string)[]) Discover(Assembly[] loaded)
    {
        List<WriterBinding> bound = [];
        List<(string, string, string)> failed = [];
        // El mismo parcial puede estar cargado varias veces (copia en sombra, un contexto por directorio): una sola vez por
        // ensamblado y tipo.
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (var assembly in loaded)
        {
            var types = LoadableTypes(assembly, out var loadFailure);
            var assemblyName = assembly.GetName().Name ?? "?";

            // Un tipo que no carga puede ser un escritor (p. ej. compilado contra un Roslyn mas nuevo): nunca se omite en silencio.
            if (loadFailure != null && seen.Add(assemblyName)) failed.Add((assemblyName, assemblyName, loadFailure));

            foreach (var type in types)
            {
                var side = Classify(type, out var failure);

                if (side is null && failure is null) continue;

                var typeName = type.FullName ?? type.Name;

                if (!seen.Add(assemblyName + "/" + typeName)) continue;

                if (failure != null)
                {
                    failed.Add((assemblyName, typeName, failure));
                    continue;
                }

                try
                {
                    bound.Add(WriterBinding.Bind(type, side!.Value));
                }
                catch (Exception e)
                {
                    failed.Add((assemblyName, typeName, (e as TargetInvocationException)?.InnerException?.Message ?? e.Message));
                }
            }
        }

        // El desempate por nombre evita que el orden de carga (que Roslyn no garantiza) se cuele en el codigo emitido.
        return ([.. bound.OrderBy(b => b.Priority).ThenBy(b => b.TypeName, StringComparer.Ordinal)], [.. failed]);
    }

    /// <summary>
    /// El lado si <paramref name="type"/> es un escritor enlazable; <see langword="null"/> si no lo es, con
    /// <paramref name="failure"/> puesto si deriva de un escritor base pero no se puede enlazar (SCLSL029).
    /// </summary>
    internal static PartialSide? Classify(Type type, out string? failure)
    {
        failure = null;

        if (type is not { IsClass: true, IsAbstract: false } || WriterSide(type) is not { } side) return null;

        if (type is { IsPublic: false, IsNestedPublic: false })
        {
            failure = "it isn't public";
            return null;
        }

        return side;
    }

    private static PartialSide? WriterSide(Type type)
    {
        for (var t = type.BaseType; t != null; t = t.BaseType)
        {
            if (t.FullName == typeof(LslHostWriter).FullName) return PartialSide.Host;
            if (t.FullName == typeof(LslClientWriter).FullName) return PartialSide.Client;
        }

        return null;
    }

    /// <summary>Los tipos que cargan; <paramref name="failure"/> con el motivo si alguno (o el ensamblado) no carga.</summary>
    internal static Type[] LoadableTypes(Assembly assembly, out string? failure)
    {
        failure = null;

        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            failure = "some of its types failed to load: " + (e.LoaderExceptions.FirstOrDefault(x => x != null)?.Message ?? e.Message);
            return [.. e.Types.OfType<Type>()];
        }
        catch (Exception e)
        {
            failure = "its types failed to load: " + e.Message;
            return [];
        }
    }
}

/// <summary>
/// Un tipo escritor enlazado: sus entradas de frontera (<c>__Write</c>, <c>__OnContainer</c> de su copia de
/// <see cref="LslWriterBase"/>) como delegados sobre tipos BCL, y los aspectos que sobrescribe.
/// </summary>
internal sealed class WriterBinding
{
    private readonly Func<object> create;
    private readonly bool[] overrides;
    private readonly Func<object, int, object?[], object?[], Func<string>, List<string>, string> write;
    private readonly Func<object, object?[], object?[][]> onContainer;

    private WriterBinding(string assemblyName, string typeName, PartialSide side, int priority, Func<object> create, bool[] overrides, bool overridesOnContainer,
        Func<object, int, object?[], object?[], Func<string>, List<string>, string> write, Func<object, object?[], object?[][]> onContainer)
    {
        AssemblyName = assemblyName;
        TypeName = typeName;
        Side = side;
        Priority = priority;
        this.create = create;
        this.overrides = overrides;
        OverridesOnContainer = overridesOnContainer;
        this.write = write;
        this.onContainer = onContainer;
    }

    /// <summary>Nombre simple del ensamblado del parcial: lo que la compilacion lista en <c>LiteSpeedLinkPartials</c>.</summary>
    internal string AssemblyName { get; }

    internal string TypeName { get; }

    internal PartialSide Side { get; }

    internal int Priority { get; }

    internal bool OverridesOnContainer { get; }

    internal bool Overrides(int aspect) => aspect >= 0 && aspect < overrides.Length && overrides[aspect];

    /// <summary>Una instancia por contenedor y pasada: el escritor puede guardar estado sin bloqueos.</summary>
    internal object Create() => create();

    internal string Write(object w, int aspect, object?[] d, object?[] ctx, Func<string> lower, List<string> captures) =>
        write(w, aspect, d, ctx, lower, captures);

    internal object?[][] OnContainer(object w, object?[] c) => onContainer(w, c);

    /// <summary>Enlaza <paramref name="type"/> o lanza con el motivo (SCLSL029).</summary>
    internal static WriterBinding Bind(Type type, PartialSide side)
    {
        var baseName = typeof(LslWriterBase).FullName;
        var writerBase = type.BaseType;

        while (writerBase != null && writerBase.FullName != baseName) writerBase = writerBase.BaseType;

        if (writerBase is null) throw new InvalidOperationException("it doesn't derive from " + baseName);

        var version = writerBase.GetField(nameof(LslWriterBase.ContractVersion), BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue();

        if (version is not int v || v != LslWriterBase.ContractVersion)
            throw new InvalidOperationException("it was built against LSL partial ContractVersion " + (version ?? "?") + ", expected " + LslWriterBase.ContractVersion);

        var ctor = type.GetConstructor(Type.EmptyTypes) ?? throw new InvalidOperationException("it has no public parameterless constructor");

        var write = (Func<object, int, object?[], object?[], Func<string>, List<string>, string>)Entry(writerBase, nameof(LslWriterBase.__Write),
            typeof(Func<object, int, object?[], object?[], Func<string>, List<string>, string>));
        var onContainer = (Func<object, object?[], object?[][]>)Entry(writerBase, nameof(LslWriterBase.__OnContainer), typeof(Func<object, object?[], object?[][]>));

        var sideBase = side is PartialSide.Host ? typeof(LslHostWriter).FullName : typeof(LslClientWriter).FullName;
        var aspects = side is PartialSide.Host ? Enum.GetNames(typeof(HostAspect)) : Enum.GetNames(typeof(ClientAspect));
        var overrides = new bool[aspects.Length];

        for (var i = 0; i < aspects.Length; i++)
            overrides[i] = Overrides(type, "Write" + aspects[i], sideBase);

        var overridesOnContainer = type.GetMethod(nameof(LslWriterBase.OnContainer), BindingFlags.Public | BindingFlags.Instance)?.DeclaringType?.FullName != baseName;

        object Create() => ctor.Invoke(null);

        var priority = type.GetProperty(nameof(LslWriterBase.Priority), BindingFlags.Public | BindingFlags.Instance)?.GetValue(Create()) as int? ?? 0;

        return new(type.Assembly.GetName().Name ?? "?", type.FullName ?? type.Name, side, priority, Create, overrides, overridesOnContainer, write, onContainer);
    }

    private const string CodeWriterName = "SourceCrafter.LiteSpeedLink.Generation.CodeWriter";

    /// <summary>
    /// Si <paramref name="type"/> sobrescribe el aspecto <paramref name="name"/>: su definicion mas derivada redefine el
    /// virtual de <paramref name="sideBase"/>. Un metodo <c>new</c> lo oculta sin sobrescribirlo (el generador llama al
    /// virtual y nunca correria): lanza (SCLSL029).
    /// </summary>
    private static bool Overrides(Type type, string name, string? sideBase)
    {
        MethodInfo? found = null;

        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (m.Name == name && m.GetParameters() is [_, { ParameterType.FullName: CodeWriterName }]
                && (found is null || m.DeclaringType!.IsSubclassOf(found.DeclaringType!)))
                found = m;

        if (found is null) throw new InvalidOperationException("it has no " + name + " aspect");

        if (found.DeclaringType?.FullName == sideBase) return false;

        var baseDefinition = found.GetBaseDefinition();

        return baseDefinition != found && baseDefinition.DeclaringType?.FullName == sideBase
            ? true
            : throw new InvalidOperationException("hides " + name + " with new instead of override");
    }

    private static Delegate Entry(Type writerBase, string name, Type delegateType) =>
        writerBase.GetMethod(name, BindingFlags.Public | BindingFlags.Static)?.CreateDelegate(delegateType)
            ?? throw new InvalidOperationException("its contract has no " + name + " entry");
}
