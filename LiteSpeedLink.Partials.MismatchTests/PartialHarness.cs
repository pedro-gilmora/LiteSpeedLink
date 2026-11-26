using System.Diagnostics.CodeAnalysis;
using System.Reflection;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiteSpeedLink.Partials.MismatchTests;

/// <summary>
/// Arnes en memoria (copia reducida de <c>LiteSpeedLink.Partials.Tests\PartialHarness.cs</c>) que carga solo el parcial de
/// discrepancia de contrato. Pasa <c>build_property.LiteSpeedLinkPartials</c> para que el registro lo aplique.
/// </summary>
static class PartialHarness
{
    internal sealed record Result(IReadOnlyList<Diagnostic> GeneratorDiagnostics, IReadOnlyList<Diagnostic> CompilationDiagnostics)
    {
        internal IEnumerable<Diagnostic> All => GeneratorDiagnostics.Concat(CompilationDiagnostics);
    }

    internal static string Meta(string key) =>
        typeof(PartialHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value!;

    static readonly Lazy<IIncrementalGenerator> Generator = new(() =>
    {
        Assembly.LoadFrom(Meta("LslServerPartial"));
        Assembly.LoadFrom(Meta("LslClientPartial"));
        Assembly.LoadFrom(Meta("TestPartialMismatch"));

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
            refs.Add(MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, name + ".dll")));

        return refs;
    });

    static readonly CSharpParseOptions ParseOptions = new CSharpParseOptions(LanguageVersion.Preview);

    const string GlobalUsings = "global using System; global using System.Threading; global using System.Threading.Tasks; global using System.Collections.Generic;";

    const string PartialsOption = "build_property.LiteSpeedLinkPartials";

    internal const string Mismatch = "SourceCrafter.LiteSpeedLink.Partial.TestMismatch";

    internal static Result Run(string source)
    {
        var compilation = CSharpCompilation.Create(
            "Mismatch",
            [
                CSharpSyntaxTree.ParseText(source, ParseOptions, "Mismatch.cs"),
                CSharpSyntaxTree.ParseText(GlobalUsings, ParseOptions, "Usings.cs"),
            ],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true));

        var options = new Options(new Dictionary<string, string> { [PartialsOption] = Mismatch });

        var driver = CSharpGeneratorDriver.Create([Generator.Value.AsSourceGenerator()], parseOptions: ParseOptions, optionsProvider: options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        var run = driver.GetRunResult();

        return new(run.Diagnostics, [.. output.GetDiagnostics().Where(d => d.Id != "CS0009")]);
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
