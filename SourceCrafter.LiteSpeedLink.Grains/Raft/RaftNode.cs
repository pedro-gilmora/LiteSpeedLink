namespace SourceCrafter.LiteSpeedLink.Raft;

public enum RaftRole : byte { Follower, PreCandidate, Candidate, Leader }

/// <summary>
/// Maquina de estados Raft determinista: no lee reloj ni hilos; el tiempo llega en <c>now</c> y el azar del <see cref="System.Random"/> recibido.
/// El llamador debe persistir <see cref="HardState"/> (si <see cref="HardStateChanged"/>) antes de enviar los mensajes del mismo drenaje.
/// </summary>
public sealed class RaftNode
{
    readonly int[] _voters;
    readonly int _self;
    readonly int _quorum;
    readonly RaftOptions _options;
    readonly Random _random;
    readonly List<RaftMessage> _messages = new();

    // Votos de la ronda en curso por posicion de votante: 0 sin respuesta, 1 concedido, -1 rechazado.
    readonly sbyte[] _votes;

    // Lider: instante de la ultima respuesta de cada par en el termino actual (CheckQuorum).
    readonly long[] _lastAck;

    int _votedFor;
    long _electionDeadline;

    // Hasta este instante el nodo sigue a un lider vivo y no concede votos ni pre-votos (stickiness).
    long _leaderContactUntil = long.MinValue;

    long _nextHeartbeat;

    // Id de la ultima ronda de heartbeat; se devuelve en las respuestas.
    long _round;

    RaftSnapshot? _snapshotToInstall;

    /// <param name="random">
    /// Uno propio por nodo, con semilla distinta (p. ej. la semilla de la simulacion combinada con el id): semillas iguales
    /// producen timeouts identicos y votos divididos sin fin.
    /// </param>
    public RaftNode(int id, IReadOnlyList<int> voters, RaftOptions options, Random random, HardState persisted, RaftLog log, long now)
    {
        ArgumentNullException.ThrowIfNull(voters);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfLessThan(id, 1);
        if (options.ElectionTimeoutMinMs <= 0 || options.ElectionTimeoutMaxMs < options.ElectionTimeoutMinMs)
        {
            throw new ArgumentException("Invalid election timeout range.", nameof(options));
        }

        _voters = new int[voters.Count];
        _self = -1;
        for (int i = 0; i < _voters.Length; i++)
        {
            _voters[i] = voters[i];
            if (voters[i] == id)
            {
                _self = i;
            }
        }

        if (_self < 0)
        {
            throw new ArgumentException("Voters must include the node id.", nameof(voters));
        }

        Id = id;
        _quorum = _voters.Length / 2 + 1;
        _options = options;
        _random = random;
        _votes = new sbyte[_voters.Length];
        _lastAck = new long[_voters.Length];
        Log = log;
        Term = persisted.CurrentTerm;
        _votedFor = persisted.VotedFor;
        CommitIndex = AppliedIndex = log.Snapshot?.LastIndex ?? 0;

        // Estado duro persistido pero log vacio y sin snapshot: los datos en memoria se perdieron al reiniciar.
        Recovering = log.LastIndex == 0 && log.Snapshot is null && persisted.CurrentTerm > 0;

        // Stickiness de reinicio: un nodo con termino persistido pudo seguir a un lider vivo justo antes de caer.
        if (persisted.CurrentTerm > 0)
        {
            _leaderContactUntil = now + options.ElectionTimeoutMinMs;
        }

        ResetElectionDeadline(now);
    }

    public int Id { get; }
    public RaftRole Role { get; private set; }
    public long Term { get; private set; }

    // 0 = desconocido.
    public int Leader { get; private set; }

    // Aprendiz tras perder memoria: no hace campana ni concede votos hasta ponerse al dia.
    public bool Recovering { get; private set; }

    public HardState HardState => new(Term, _votedFor);
    public bool HardStateChanged { get; private set; }
    public RaftLog Log { get; }
    public long CommitIndex { get; private set; }
    public long AppliedIndex { get; private set; }

    public void Tick(long now)
    {
        if (Role == RaftRole.Leader)
        {
            if (!HasQuorumContact(now))
            {
                BecomeFollower(Term, 0, now);
                return;
            }

            if (now >= _nextHeartbeat)
            {
                BroadcastHeartbeat(now);
            }

            return;
        }

        if (now < _electionDeadline)
        {
            return;
        }

        if (Recovering)
        {
            ResetElectionDeadline(now);
            return;
        }

        BecomePreCandidate(now);
    }

    public void Step(RaftMessage message, long now)
    {
        int from = IndexOf(message.From);
        if (from < 0 || from == _self || message.To != Id)
        {
            return;
        }

        if (message.Term > Term)
        {
            switch (message.Type)
            {
                case RaftMessageType.PreVote or RaftMessageType.Vote when InLease(now):
                    // Con un lider vivo se ignoran sin subir el termino ni responder.
                    return;
                case RaftMessageType.PreVote:
                    // Un PreVote no sube el termino del receptor.
                    break;
                case RaftMessageType.PreVoteResponse when !message.Reject:
                    // Un pre-voto concedido lleva el termino propuesto (term + 1), no un termino observado.
                    break;
                default:
                    bool fromLeader = message.Type is RaftMessageType.Append or RaftMessageType.Snapshot;
                    BecomeFollower(message.Term, fromLeader ? message.From : 0, now);
                    break;
            }
        }
        else if (message.Term < Term)
        {
            switch (message.Type)
            {
                case RaftMessageType.Append or RaftMessageType.Snapshot:
                    // El lider obsoleto descubre el termino nuevo y se retira.
                    Send(new RaftMessage
                    {
                        Type = message.Type == RaftMessageType.Append ? RaftMessageType.AppendResponse : RaftMessageType.SnapshotResponse,
                        To = message.From,
                        Term = Term,
                        Reject = true,
                        Round = message.Round,
                    });
                    break;
                case RaftMessageType.PreVote:
                    Send(new RaftMessage { Type = RaftMessageType.PreVoteResponse, To = message.From, Term = Term, Reject = true });
                    break;
            }

            return;
        }

        switch (message.Type)
        {
            case RaftMessageType.PreVote:
                HandleVoteRequest(message, now, preVote: true);
                break;
            case RaftMessageType.Vote:
                HandleVoteRequest(message, now, preVote: false);
                break;
            case RaftMessageType.PreVoteResponse:
                if (Role == RaftRole.PreCandidate && message.Term == (message.Reject ? Term : Term + 1))
                {
                    HandleVoteResponse(from, message.Reject, now);
                }

                break;
            case RaftMessageType.VoteResponse:
                if (Role == RaftRole.Candidate)
                {
                    HandleVoteResponse(from, message.Reject, now);
                }

                break;
            case RaftMessageType.Append:
                ContactLeader(message.From, now);
                HandleAppend(message);
                break;
            case RaftMessageType.Snapshot:
                ContactLeader(message.From, now);
                break;
            case RaftMessageType.AppendResponse or RaftMessageType.SnapshotResponse:
                if (Role == RaftRole.Leader)
                {
                    _lastAck[from] = now;
                }

                break;
        }
    }

    public bool Propose(ReadOnlyMemory<byte> data, long now)
    {
        if (Role != RaftRole.Leader)
        {
            return false;
        }

        Log.AppendLeader(new RaftEntry(Term, 0, RaftEntryKind.Normal, data));
        return true;
    }

    public void TakeMessages(List<RaftMessage> into)
    {
        into.AddRange(_messages);
        _messages.Clear();
        HardStateChanged = false;
    }

    public void TakeCommitted(List<RaftEntry> into)
    {
        if (CommitIndex <= AppliedIndex)
        {
            return;
        }

        int before = into.Count;
        Log.Slice(AppliedIndex + 1, (int)(CommitIndex - AppliedIndex), into);
        AppliedIndex += into.Count - before;
    }

    public RaftSnapshot? TakeSnapshotToInstall()
    {
        var snapshot = _snapshotToInstall;
        _snapshotToInstall = null;
        return snapshot;
    }

    void HandleVoteRequest(RaftMessage message, long now, bool preVote)
    {
        bool upToDate = message.LogTerm > Log.LastTerm || (message.LogTerm == Log.LastTerm && message.Index >= Log.LastIndex);
        bool free = _votedFor == message.From || (_votedFor == 0 && Leader == 0) || (preVote && message.Term > Term);
        bool grant = upToDate && free && !Recovering && !InLease(now);

        if (grant && !preVote)
        {
            if (_votedFor != message.From)
            {
                _votedFor = message.From;
                HardStateChanged = true;
            }

            ResetElectionDeadline(now);
        }

        Send(new RaftMessage
        {
            Type = preVote ? RaftMessageType.PreVoteResponse : RaftMessageType.VoteResponse,
            To = message.From,
            Term = grant && preVote ? message.Term : Term,
            Reject = !grant,
        });
    }

    void HandleVoteResponse(int from, bool reject, long now)
    {
        if (_votes[from] != 0)
        {
            return;
        }

        _votes[from] = reject ? (sbyte)-1 : (sbyte)1;
        int granted = 0, rejected = 0;
        foreach (sbyte vote in _votes)
        {
            if (vote > 0)
            {
                granted++;
            }
            else if (vote < 0)
            {
                rejected++;
            }
        }

        if (granted >= _quorum)
        {
            if (Role == RaftRole.PreCandidate)
            {
                BecomeCandidate(now);
            }
            else
            {
                BecomeLeader(now);
            }
        }
        else if (rejected > _voters.Length - _quorum)
        {
            BecomeFollower(Term, 0, now);
        }
    }

    void ContactLeader(int leader, long now)
    {
        if (Role == RaftRole.Leader)
        {
            throw new InvalidOperationException($"Two leaders in term {Term}: node {Id} and node {leader}.");
        }

        if (Role != RaftRole.Follower)
        {
            BecomeFollower(Term, leader, now);
        }

        Leader = leader;
        _leaderContactUntil = now + _options.ElectionTimeoutMinMs;
        ResetElectionDeadline(now);
    }

    void HandleAppend(RaftMessage message)
    {
        long match = Log.Append(message.Index, message.LogTerm, message.Entries);
        Send(new RaftMessage
        {
            Type = RaftMessageType.AppendResponse,
            To = message.From,
            Term = Term,
            Reject = match < 0,
            RejectHint = Log.LastIndex,
            Index = match < 0 ? 0 : match,
            Round = message.Round,
        });
    }

    void BecomeFollower(long term, int leader, long now)
    {
        if (term != Term)
        {
            Term = term;
            _votedFor = 0;
            HardStateChanged = true;
        }

        Role = RaftRole.Follower;
        Leader = leader;
        ResetElectionDeadline(now);
    }

    void BecomePreCandidate(long now)
    {
        Role = RaftRole.PreCandidate;
        Leader = 0;
        ResetElectionDeadline(now);
        StartVoteRound();
        if (_quorum == 1)
        {
            BecomeCandidate(now);
            return;
        }

        SendVoteRequests(RaftMessageType.PreVote, Term + 1);
    }

    void BecomeCandidate(long now)
    {
        Term++;
        _votedFor = Id;
        HardStateChanged = true;
        Role = RaftRole.Candidate;
        Leader = 0;
        ResetElectionDeadline(now);
        StartVoteRound();
        if (_quorum == 1)
        {
            BecomeLeader(now);
            return;
        }

        SendVoteRequests(RaftMessageType.Vote, Term);
    }

    void BecomeLeader(long now)
    {
        Role = RaftRole.Leader;
        Leader = Id;
        _leaderContactUntil = long.MinValue;
        Array.Fill(_lastAck, now);
        Log.AppendLeader(new RaftEntry(Term, 0, RaftEntryKind.Noop, default));
        BroadcastHeartbeat(now);
    }

    void StartVoteRound()
    {
        Array.Clear(_votes);
        _votes[_self] = 1;
    }

    void SendVoteRequests(RaftMessageType type, long term)
    {
        for (int i = 0; i < _voters.Length; i++)
        {
            if (i != _self)
            {
                Send(new RaftMessage { Type = type, To = _voters[i], Term = term, LogTerm = Log.LastTerm, Index = Log.LastIndex });
            }
        }
    }

    void BroadcastHeartbeat(long now)
    {
        _round++;
        _nextHeartbeat = now + _options.HeartbeatIntervalMs;
        for (int i = 0; i < _voters.Length; i++)
        {
            if (i != _self)
            {
                SendAppend(i);
            }
        }
    }

    // Latido: Append sin entries con prev (0, 0), que siempre coincide.
    void SendAppend(int peer) =>
        Send(new RaftMessage { Type = RaftMessageType.Append, To = _voters[peer], Term = Term, Round = _round });

    // CheckQuorum: el lider (que cuenta como uno) debe haber oido a una mayoria dentro de ElectionTimeoutMinMs.
    bool HasQuorumContact(long now)
    {
        int heard = 1;
        for (int i = 0; i < _voters.Length; i++)
        {
            if (i != _self && now - _lastAck[i] < _options.ElectionTimeoutMinMs)
            {
                heard++;
            }
        }

        return heard >= _quorum;
    }

    bool InLease(long now) => Role == RaftRole.Leader || now < _leaderContactUntil;

    void ResetElectionDeadline(long now) =>
        _electionDeadline = now + _random.Next(_options.ElectionTimeoutMinMs, _options.ElectionTimeoutMaxMs);

    int IndexOf(int id)
    {
        for (int i = 0; i < _voters.Length; i++)
        {
            if (_voters[i] == id)
            {
                return i;
            }
        }

        return -1;
    }

    void Send(RaftMessage message)
    {
        message.From = Id;
        _messages.Add(message);
    }
}
