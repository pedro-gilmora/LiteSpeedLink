namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainUnitOptions
{
    public int Partitions { get; init; } = 1024;

    // Votantes por particion: impar y >= 3 (RaftNode); Replicas = 1 es el camino de un solo host de P1.
    public int Replicas { get; init; } = 3;
}
