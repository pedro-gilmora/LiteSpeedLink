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

// Clase y no record: sin igualdad por valor ni copias con `with` en el camino caliente.
public sealed class RaftMessage
{
    public RaftMessageType Type { get; set; }
    public int From { get; set; }
    public int To { get; set; }
    public long Term { get; set; }

    // Append: termino del prev. Votos: termino del ultimo entry del candidato.
    public long LogTerm { get; set; }

    // Peticiones: Append, el indice prev; Snapshot, su LastIndex; votos, el ultimo indice del candidato.
    // Respuestas: el match si se acepta; el prev rechazado si se rechaza; -1 en las respuestas a un termino obsoleto.
    public long Index { get; set; }

    RaftEntry[] _entries = Array.Empty<RaftEntry>();
    public RaftEntry[] Entries { get => _entries; set => _entries = value ?? Array.Empty<RaftEntry>(); }
    public long Commit { get; set; }

    public bool Reject { get; set; }
    // Solo en rechazos de Append: el ultimo indice del seguidor (0 en el resto).
    public long RejectHint { get; set; }

    // Id de la ronda de heartbeat; se devuelve en las respuestas. 0 en las respuestas a un termino obsoleto.
    public long Round { get; set; }

    // Respuestas: encarnacion del seguidor mientras esta en Recovering.
    // Append/Snapshot: la encarnacion que el lider ya aislo para ese par (eco); el aprendiz solo sale de Recovering si es la suya.
    // 0 en el resto.
    public long Incarnation { get; set; }

    public RaftSnapshot? Snapshot { get; set; }
}
