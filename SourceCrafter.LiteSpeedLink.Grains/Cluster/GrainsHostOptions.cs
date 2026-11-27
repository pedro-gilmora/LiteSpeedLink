namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainsHostOptions
{
    // Periodo del timer que hace Flush + Tick de cada replica viva.
    public int TickIntervalMs { get; init; } = 10;

    // Semilla de los timeouts de eleccion: cada replica usa una derivada estable de (semilla, host, unidad, particion), reproducible
    // entre procesos. null = new Random() por replica.
    public int? RandomSeed { get; init; }
}
