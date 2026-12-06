namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed class GrainUnitOptions
{
    public int Partitions { get; init; } = 1024;

    // Votantes por particion: impar y >= 3 (y <= hosts de la topologia). Replicas = 1 no existe en este runtime: un solo host es el
    // camino de P1 (GrainTable), sin Raft.
    public int Replicas { get; init; } = 3;

    // P4c: votantes como mucho (impar, >= Replicas, <= MaxHosts; 0 = Replicas). Con mas hosts disponibles, el lider de cada particion
    // crece hasta aqui; Replicas es el minimo y la configuracion de arranque.
    public int MaxReplicas { get; init; }

    internal int VoterCeiling => MaxReplicas == 0 ? Replicas : MaxReplicas;

    public GrainDurability Durability { get; init; }

    // Del generador: Log (spec 6.1) graba las llamadas y no el estado; el host da el reaplicador con su tabla de operaciones.
    public GrainReplication Replication { get; init; }

    // Del generador: el grain deriva de Grain<TState, TEvent> (spec 6.9). Solo entonces cada llamada lleva su lista de eventos.
    public bool PublishesEvents { get; init; }
}
