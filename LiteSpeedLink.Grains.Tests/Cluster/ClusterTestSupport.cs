namespace LiteSpeedLink.Grains.Tests;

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
