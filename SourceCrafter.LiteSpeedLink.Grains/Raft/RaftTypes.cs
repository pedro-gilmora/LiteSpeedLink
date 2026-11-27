namespace SourceCrafter.LiteSpeedLink.Raft;

public enum RaftEntryKind : byte { Normal, Noop }

public readonly record struct RaftEntry(long Term, long Index, RaftEntryKind Kind, ReadOnlyMemory<byte> Data);

// VotedFor = 0 significa ninguno: los ids de nodo siempre son >= 1.
public readonly record struct HardState(long CurrentTerm, int VotedFor);

public sealed record RaftSnapshot(long LastIndex, long LastTerm, ReadOnlyMemory<byte> Data);

public enum RaftMessageType : byte
{
    PreVote,
    PreVoteResponse,
    Vote,
    VoteResponse,
    Append,
    AppendResponse,
    Snapshot,
    SnapshotResponse,
    // Reservado para P3 (transferencia de liderazgo); no implementado aun.
    TimeoutNow,
}

public sealed record RaftMessage
{
    public RaftMessageType Type { get; set; }
    public int From { get; set; }
    public int To { get; set; }
    public long Term { get; set; }

    // Append: termino y indice previos. Votos: termino y indice del ultimo entry del candidato.
    public long LogTerm { get; set; }
    public long Index { get; set; }

    RaftEntry[] _entries = Array.Empty<RaftEntry>();
    public RaftEntry[] Entries { get => _entries; set => _entries = value ?? Array.Empty<RaftEntry>(); }
    public long Commit { get; set; }

    public bool Reject { get; set; }
    // En un conflicto, el ultimo indice del seguidor.
    public long RejectHint { get; set; }

    // Id de la ronda de heartbeat; se devuelve en las respuestas.
    public long Round { get; set; }

    // Respuestas: encarnacion del seguidor mientras esta en Recovering (0 si no lo esta).
    // Append/Snapshot: la encarnacion que el lider ya aislo para ese par; el aprendiz solo sale de Recovering si es la suya.
    public long Incarnation { get; set; }

    public RaftSnapshot? Snapshot { get; set; }
}
