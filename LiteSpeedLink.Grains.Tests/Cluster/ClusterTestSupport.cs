using System.Globalization;

namespace LiteSpeedLink.Grains.Tests;

// Escala de plazos para CI lento: GRAINS_TEST_TIME_SCALE (1.0 por defecto; > 0) multiplica solo las cotas superiores de los tests
// de Cluster: plazos de Eventually (incluida la cota de 1.8 s para salir del lider aislado en IsolatedLeaderStopsAnswering), de
// VerifyAsync, de InvokeOnLeaderAsync y de espera de respuestas. No toca los tiempos de Raft ni la ventana del lease, que el test
// verifica como propiedad.
public static class ClusterTime
{
    public static double Scale { get; } =
        double.TryParse(Environment.GetEnvironmentVariable("GRAINS_TEST_TIME_SCALE"), NumberStyles.Float, CultureInfo.InvariantCulture, out double scale) && scale > 0
            ? scale
            : 1.0;

    public static int Ms(int ms) => (int)Math.Ceiling(ms * Scale);

    public static TimeSpan Of(TimeSpan span) => span * Scale;
}

// Tests de cluster con hilos y temporizadores reales: una sola coleccion, sin paralelizar.
[CollectionDefinition("Cluster", DisableParallelization = true)]
public sealed class ClusterCollection;

// Directorio propio por test dentro de la carpeta de salida (no en %TEMP%). Al borrarlo quita la carpeta padre si queda vacia.
public sealed class TestDirectory : IDisposable
{
    static readonly string Parent = Path.Combine(AppContext.BaseDirectory, "raft-state-tests");
    // Crear y borrar van bajo el mismo cerrojo: dos tests no pueden quitar la carpeta padre entre medias.
    static readonly object Gate = new();

    public TestDirectory()
    {
        lock (Gate)
        {
            Root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }
    }

    public string Root { get; }

    public string File => Path.Combine(Root, "raft.state");

    public void Dispose()
    {
        lock (Gate)
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            if (Directory.Exists(Parent) && !Directory.EnumerateFileSystemEntries(Parent).Any()) Directory.Delete(Parent);
        }
    }
}
