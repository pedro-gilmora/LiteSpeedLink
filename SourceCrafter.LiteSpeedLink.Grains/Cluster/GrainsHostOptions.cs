namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainsHostOptions
{
    // Periodo del timer que hace Flush + Tick de cada replica viva.
    public int TickIntervalMs { get; init; } = 10;
}
