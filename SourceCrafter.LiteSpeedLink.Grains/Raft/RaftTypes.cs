namespace SourceCrafter.LiteSpeedLink.Raft;

// Config (P4): datos = RaftConfig completa; vigente desde que se anade al log (comprometida o no).
public enum RaftEntryKind : byte { Normal, Noop, Config }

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
    // Transferencia de liderazgo (spec 6.8): el lider pide al destino, ya al dia, que haga campana sin esperar a su timeout.
    TimeoutNow,
}

// Clase y no record: sin igualdad por valor ni copias con `with` en el camino caliente.
public sealed class RaftMessage
{
    public RaftMessageType Type { get; set; }
    public int From { get; set; }
    public int To { get; set; }
    public long Term { get; set; }

    // Append: termino del prev. Votos: termino del ultimo entry del candidato. Rechazo de Append: termino del seguidor en RejectHint
    // (0 si no lo conoce).
    public long LogTerm { get; set; }

    // Peticiones: Append, el indice prev; Snapshot, su LastIndex; votos, el ultimo indice del candidato.
    // Respuestas: el match si se acepta; el prev rechazado si se rechaza; -1 en las respuestas a un termino obsoleto.
    public long Index { get; set; }

    RaftEntry[] _entries = Array.Empty<RaftEntry>();
    public RaftEntry[] Entries { get => _entries; set => _entries = value ?? Array.Empty<RaftEntry>(); }
    public long Commit { get; set; }

    public bool Reject { get; set; }

    // Append del lider enviado dentro de su lease (ningun otro lider pudo comprometer nada aun): solo esos refrescan la frescura de las
    // lecturas con antiguedad acotada en el seguidor. En el cable comparte el byte de Reject (bit 1): sin bytes extra.
    public bool Leased { get; set; }
    // Solo en rechazos de Append: el mayor indice del seguidor <= el prev rechazado cuyo termino no supera el del prev del lider
    // (findConflictByTerm de etcd; 0 en el resto).
    public long RejectHint { get; set; }

    // Id de la ronda de heartbeat; se devuelve en las respuestas. 0 en las respuestas a un termino obsoleto.
    public long Round { get; set; }

    // Respuestas: encarnacion del seguidor mientras esta en Recovering.
    // Append/Snapshot: la encarnacion que el lider ya aislo para ese par (eco); el aprendiz solo sale de Recovering si es la suya.
    // 0 en el resto.
    public long Incarnation { get; set; }

    public RaftSnapshot? Snapshot { get; set; }

    // Snapshot: posicion del trozo (Snapshot.Data) dentro del snapshot y tamano total. SnapshotResponse: bytes que el seguidor ya tiene
    // de ese snapshot y su tamano total (completo e instalado cuando son iguales). 0 en el resto.
    public long Offset { get; set; }
    public long Size { get; set; }

    // TimeoutNow y los Vote de la campana que provoca: el lider que ordeno la transferencia (0 = ninguna; 0 en el resto). En ambos, Round lleva la
    // ronda del lider en que salio el TimeoutNow.
    public long TransferFrom { get; set; }

    // Array de Entries propio de un mensaje del pool: el siguiente uso con la misma longitud lo reutiliza (lo vacia Reset).
    RaftEntry[]? _owned;

    // Entries de count elementos propio de este mensaje (asignado si la longitud cambia), para rellenar antes de enviar o al leer.
    internal RaftEntry[] OwnEntries(int count)
    {
        if (count == 0)
        {
            _entries = Array.Empty<RaftEntry>();
            return _entries;
        }

        if (_owned is null || _owned.Length != count)
        {
            _owned = new RaftEntry[count];
        }

        return _entries = _owned;
    }

    // Al volver al pool: ningun campo del uso anterior sobrevive y los datos de los entries no quedan retenidos.
    internal void Reset()
    {
        Type = default;
        From = To = 0;
        Term = LogTerm = Index = Commit = RejectHint = Round = Incarnation = Offset = Size = TransferFrom = 0;
        Reject = Leased = false;
        Snapshot = null;
        _entries = Array.Empty<RaftEntry>();
        if (_owned is not null)
        {
            Array.Clear(_owned);
        }

        if (_block is not null)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(_block);
            _block = null;
        }
    }

    // Datos de los entries leidos del cable, de ArrayPool: solo los usa Step (el log los copia a sus bloques), y vuelven al pool en Reset.
    // Un mensaje que no vuelve al pool deja el array al GC.
    byte[]? _block;

    internal byte[] RentBlock(int size)
    {
        if (_block is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_block);
        return _block = System.Buffers.ArrayPool<byte>.Shared.Rent(size);
    }
}

/// <summary>
/// Mensajes reutilizados en un host: los Append y sus respuestas salen del pool (<see cref="RaftNode.MessagePool"/>), el pump los
/// devuelve tras serializarlos y la replica devuelve los recibidos tras <see cref="RaftNode.Step"/>. Un mensaje tiene un solo dueno:
/// tras <see cref="Return"/> nadie lo vuelve a tocar. Thread-safe.
/// </summary>
public sealed class RaftMessagePool
{
    // Tope de mensajes retenidos: los que sobran van al GC.
    public const int MaxRetained = 4096;

    readonly System.Collections.Concurrent.ConcurrentQueue<RaftMessage> _free = new();
    int _count;

    public RaftMessage Rent()
    {
        if (_free.TryDequeue(out RaftMessage? message))
        {
            Interlocked.Decrement(ref _count);
            return message;
        }

        return new RaftMessage();
    }

    public void Return(RaftMessage message)
    {
        message.Reset();
        if (Interlocked.Increment(ref _count) > MaxRetained)
        {
            Interlocked.Decrement(ref _count);
            return;
        }

        _free.Enqueue(message);
    }
}
