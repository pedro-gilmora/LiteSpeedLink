namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainUnitOptions
{
    public int Partitions { get; init; } = 1024;

    // Votantes por particion: impar y >= 3 (y <= hosts de la topologia). Replicas = 1 no existe en este runtime: un solo host es el
    // camino de P1 (GrainTable), sin Raft.
    public int Replicas { get; init; } = 3;

    public GrainDurability Durability { get; init; }

    // Del generador: el grain deriva de Grain<TState, TEvent> (spec 6.9). Solo entonces cada llamada lleva su lista de eventos.
    public bool PublishesEvents { get; init; }
}
