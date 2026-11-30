using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiteSpeedLink.Partials.Tests;

/// <summary>
/// Copia de <c>GeneratorHarness</c> (LiteSpeedLink.Tests) que ademas carga los parciales LSL de prueba que declara el proyecto
/// (<c>AssemblyMetadata</c> <c>LslPartial:&lt;ensamblado&gt;</c>) y, si el proyecto embebe <c>PartialProbe.cs</c>, anade esa fuente
/// (marcadores y contadores) a cada compilacion. Los generadores de LSL los descubren entre los ensamblados cargados cuyo nombre
/// empieza por <c>SourceCrafter.LiteSpeedLink.Partial</c> y aplican los listados en <c>build_property.LiteSpeedLinkPartials</c>.
/// </summary>
static class PartialHarness
{
    internal sealed record Result(IReadOnlyDictionary<string, string> Sources, IReadOnlyList<Diagnostic> GeneratorDiagnostics, IReadOnlyList<Diagnostic> CompilationDiagnostics)
    {
        internal IEnumerable<Diagnostic> All => GeneratorDiagnostics.Concat(CompilationDiagnostics);

        internal IReadOnlyList<Diagnostic> Errors => [.. All.Where(d => d.Severity == DiagnosticSeverity.Error)];

        internal bool HasDiagnostic(string id) => All.Any(d => d.Id == id);

        /// <summary>El host generado (<c>*.host.g.cs</c>); falla si no hay exactamente uno.</summary>
        internal string Host => Sources.Single(s => s.Key.Contains(".host")).Value;
    }

    internal static string Meta(string key) =>
        typeof(PartialHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value!;

    const string PartialKey = "LslPartial:";

    /// <summary>Parciales de prueba que declara el proyecto: nombre del ensamblado y ruta de su dll.</summary>
    static readonly (string Name, string Dll)[] Partials = [.. typeof(PartialHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(a => a.Key.StartsWith(PartialKey, StringComparison.Ordinal))
        .Select(a => (a.Key[PartialKey.Length..], a.Value!))];

    /// <summary>Fuente <c>PartialProbe</c>; <see langword="null"/> si el proyecto no la embebe.</summary>
    internal static readonly string? ProbeSource = ReadProbe();

    static string? ReadProbe()
    {
        using var stream = typeof(PartialHarness).Assembly.GetManifestResourceStream("PartialProbe.cs");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static readonly Lazy<IIncrementalGenerator> Generator = new(() =>
    {
        Assembly.LoadFrom(Meta("LslServerPartial"));
        Assembly.LoadFrom(Meta("LslClientPartial"));

        foreach (var (_, dll) in Partials) Assembly.LoadFrom(dll);

        var type = Assembly.LoadFrom(Meta("DiGenerator")).GetTypes()
            .First(t => typeof(IIncrementalGenerator).IsAssignableFrom(t) && !t.IsAbstract);

        return (IIncrementalGenerator)Activator.CreateInstance(type)!;
    });

    static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
    {
        List<MetadataReference> refs = [];

        foreach (var dll in Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll"))
        {
            // El directorio compartido mezcla ensamblados nativos sin metadatos.
            try { refs.Add(MetadataReference.CreateFromFile(dll)); } catch (Exception) { }
        }

        foreach (var name in (string[])["LiteSpeedLink.Abstractions", "SourceCrafter.LiteSpeedLink.Core", "SourceCrafter.LiteSpeedLink.Server", "SourceCrafter.LiteSpeedLink.Client",
            "SourceCrafter.LiteSpeedLink.Hosting", "Microsoft.Extensions.Hosting.Abstractions", "Microsoft.Extensions.DependencyInjection.Abstractions",
            "SourceCrafter.DependencyInjection.Metadata", "MemoryPack.Core", "SourceCrafter.DependencyInjection.MsConfiguration.Metadata",
            "Microsoft.Extensions.Configuration", "Microsoft.Extensions.Configuration.Abstractions", "Microsoft.Extensions.Configuration.Binder",
            "Microsoft.Extensions.Configuration.Json", "Microsoft.Extensions.Configuration.FileExtensions", "Microsoft.Extensions.Primitives"])
        {
            // Desde .NET 11 las Abstractions, Options y Primitives van en el marco compartido (ya referenciado arriba), no en la salida.
            string path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            if (File.Exists(path)) refs.Add(MetadataReference.CreateFromFile(path));
        }

        return refs;
    });

    static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Preview)
        .WithFeatures([new KeyValuePair<string, string>("InterceptorsNamespaces", "Probe")]);

    const string GlobalUsings = "global using System; global using System.Threading; global using System.Threading.Tasks; global using System.Collections.Generic;";

    internal const string PartialsOption = "build_property.LiteSpeedLinkPartials";

    static readonly string AllPartials = string.Join(';', Partials.Select(p => p.Name));

    /// <summary>Con todos los parciales del proyecto activados (<see cref="PartialsOption"/>), salvo que <paramref name="globalOptions"/> lo fije.</summary>
    /// <param name="references">Ensamblados extra (por nombre, desde la carpeta de salida) solo para esta compilacion.</param>
    internal static Result Run(string source, IReadOnlyDictionary<string, string>? globalOptions = null, params string[] references)
    {
        Dictionary<string, string> options = globalOptions is null ? new() : new(globalOptions);
        options.TryAdd(PartialsOption, AllPartials);

        return Compile(source, options, references);
    }

    /// <summary>Sin <see cref="PartialsOption"/>: los parciales estan cargados pero ninguno se activa.</summary>
    internal static Result RunNotOptedIn(string source) => Compile(source, null, []);

    static Result Compile(string source, IReadOnlyDictionary<string, string>? globalOptions, string[] references)
    {
        List<SyntaxTree> trees =
        [
            CSharpSyntaxTree.ParseText(source, ParseOptions, "Probe.cs"),
            CSharpSyntaxTree.ParseText(GlobalUsings, ParseOptions, "Usings.cs"),
        ];

        if (ProbeSource is not null) trees.Add(CSharpSyntaxTree.ParseText(ProbeSource, ParseOptions, "PartialProbe.cs"));

        var compilation = CSharpCompilation.Create(
            "Probe",
            trees,
            [.. References.Value, .. references.Select(name => Path.Combine(AppContext.BaseDirectory, name + ".dll")).Where(File.Exists)
                .Select(path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));

        var driver = CSharpGeneratorDriver.Create([Generator.Value.AsSourceGenerator()], parseOptions: ParseOptions,
                optionsProvider: globalOptions is null ? null : new Options(globalOptions))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var run = driver.GetRunResult();

        return new(
            run.GeneratedTrees.ToDictionary(t => Path.GetFileName(t.FilePath), t => t.GetText().ToString()),
            [.. run.Diagnostics],
            [.. output.GetDiagnostics().Where(d => d.Id != "CS0009")]);
    }

    /// <summary>Equivale a las lineas <c>build_property.*</c> del editorconfig global de MSBuild.</summary>
    sealed class Options(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        sealed class Set(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }

        static readonly Set Empty = new(new Dictionary<string, string>());

        public override AnalyzerConfigOptions GlobalOptions { get; } = new Set(values);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Empty;
    }
}
