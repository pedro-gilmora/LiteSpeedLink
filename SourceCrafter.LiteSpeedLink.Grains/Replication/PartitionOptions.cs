namespace SourceCrafter.LiteSpeedLink.Replication;

public sealed class PartitionOptions
{
    public int GapWaitMs { get; init; } = 1000;

    // Tiempo de entrada que un registro de dedup sobrevive sin tocarse; expira por marcas de tiempo del log, no por reloj local.
    public int DedupRetentionMs { get; init; } = 600_000;

    public int SnapshotEveryEntries { get; init; } = 1024;

    // Compacta con entradas o bytes aplicados suficientes, y solo si los bytes aplicados desde el ultimo snapshot igualan su tamano:
    // el coste de snapshot queda amortizado O(1) por byte del log.
    public int SnapshotMinBytes { get; init; } = 1_048_576;
}
