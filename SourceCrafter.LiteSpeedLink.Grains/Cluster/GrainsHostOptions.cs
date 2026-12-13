namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainsHostOptions
{
    // Periodo del timer que despierta (Flush + Tick) las replicas cuyo plazo vencio: resolucion de latidos, elecciones y aparcados.
    public int TickIntervalMs { get; init; } = 10;

    // Semilla de los timeouts de eleccion: cada replica usa una derivada estable de (semilla, host, unidad, particion), reproducible
    // entre procesos. null = new Random() por replica.
    public int? RandomSeed { get; init; }

    // Handoff planificado (HandOffAsync): particiones movidas a la vez; la siguiente tanda espera a que acabe la anterior.
    public int HandoffBatch { get; init; } = 64;
}
