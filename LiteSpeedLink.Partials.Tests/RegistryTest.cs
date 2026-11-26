using System.Runtime.Loader;
using System.Text.RegularExpressions;

namespace LiteSpeedLink.Partials.Tests;

/// <summary>Descubrimiento de escritores: el mismo parcial cargado dos veces (copia en sombra de Roslyn) corre una sola vez.</summary>
public class RegistryTest
{
    [Fact]
    public void LoadedTwice_RunsOnce()
    {
        // El arnes carga TestA en el contexto por defecto; aqui se carga una copia en otro contexto, como haria Roslyn.
        _ = PartialHarness.Run("");
        var original = PartialHarness.Meta("TestPartialA");
        var dir = Path.Combine(AppContext.BaseDirectory, "TestPartialACopy");
        Directory.CreateDirectory(dir);
        var copy = Path.Combine(dir, Path.GetFileName(original));
        File.Copy(original, copy, overwrite: true);
        var loaded = new AssemblyLoadContext("TestPartialACopy").LoadFromAssemblyPath(copy);

        Assert.True(AssemblyLoadContext.All.SelectMany(c => c.Assemblies).Count(a => a.GetName().Name == loaded.GetName().Name) >= 2);

        var r = PartialHarness.Run("""
            using SourceCrafter.DependencyInjection.Attributes;
            using SourceCrafter.LiteSpeedLink;
            using PartialProbe;

            namespace Probe;

            public interface IContract : IServiceUnit
            {
                [MarkA] int Add(int a, int b);
            }

            public sealed class Impl : IContract
            {
                public int Add(int a, int b) => a + b;
            }

            [ServiceHost]
            [ServiceProvider]
            [Scoped<IContract, Impl>]
            public partial class Host;
            """);

        Assert.True(r.Errors.Count == 0, string.Join("\n", r.Errors));
        Assert.Single(Regex.Matches(r.Host, @"Counters\.Enter\("));
    }
}
