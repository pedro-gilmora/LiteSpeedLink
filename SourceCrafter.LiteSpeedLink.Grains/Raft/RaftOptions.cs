namespace SourceCrafter.LiteSpeedLink.Raft;

public sealed class RaftOptions
{
    public int ElectionTimeoutMinMs { get; init; } = 1000;

    // El timeout se sortea uniforme en [min, max) en cada reinicio.
    public int ElectionTimeoutMaxMs { get; init; } = 2000;
    public int HeartbeatIntervalMs { get; init; } = 200;
    public double MaxDrift { get; init; } = 0.01;
    public int LeaseMarginMs { get; init; } = 50;
    public int MaxEntriesPerAppend { get; init; } = 256;

    // Propose se niega mientras Log.LastIndex - CommitIndex alcance este limite (contrapresion ante un lider sin mayoria).
    public int MaxUncommittedEntries { get; init; } = 4096;
}
