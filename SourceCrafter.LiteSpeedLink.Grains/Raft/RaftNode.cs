namespace SourceCrafter.LiteSpeedLink.Raft;

public enum RaftRole : byte { Follower, PreCandidate, Candidate, Leader }

/// <summary>
/// Maquina de estados Raft determinista: no lee reloj ni hilos; el tiempo llega en <c>now</c> y el azar del <see cref="System.Random"/> recibido.
/// <para>Contrato del llamador. Tras cada <see cref="Tick"/>, <see cref="Step"/>, <see cref="Propose(ReadOnlyMemory{byte}, long)"/> o <see cref="Replicate"/>, drenar en este orden:</para>
/// <list type="number">
/// <item>Si <see cref="HardStateChanged"/>, persistir (fsync) <see cref="HardState"/>. Leerlo ANTES de <see cref="TakeMessages"/>, que borra la marca.</item>
/// <item><see cref="TakeMessages"/> y enviar los mensajes.</item>
/// <item><see cref="TakeSnapshotToInstall"/> e instalarlo.</item>
/// <item><see cref="TakeCommitted"/> y aplicar los entries (los <see cref="RaftEntryKind.Noop"/> se omiten).</item>
/// <item>Opcional: <see cref="Compact"/>, siempre despues de los dos pasos anteriores.</item>
/// </list>
/// <para>
/// La aplicacion es sincrona dentro del drenaje: lo devuelto por los pasos 3 y 4 se aplica antes del siguiente Tick/Step/Propose y
/// antes de servir lecturas por lease (<see cref="AppliedIndex"/> lo da por aplicado al devolverlo).
/// </para>
/// <para>
/// No es seguro entre hilos: un solo llamador a la vez. <c>now</c> es monotono por nodo. Todos los votantes usan el mismo
/// <see cref="RaftOptions.ElectionTimeoutMinMs"/> y <see cref="RaftOptions.MaxDrift"/>. Cada arranque lleva una encarnacion unica y
/// distinta de 0, y cada nodo su propio <see cref="System.Random"/>. Hasta LocalLog (P3) nunca se construye con un snapshot
/// persistido: un reinicio pierde log y snapshot. <see cref="Log"/> es de solo lectura para el llamador.
/// </para>
/// <para>Solo grupos de 3 o mas votantes en numero impar: <c>Replicas = 1</c> usa el camino de un solo host de P1, nunca RaftNode.</para>
/// </summary>
public sealed class RaftNode
{
    // Miembros (votantes y aprendices) de la configuracion vigente; los arrays por par van por esta posicion. _self = -1 si este nodo no
    // es miembro (replica pasiva aun no anadida, o ya quitada).
    int[] _members = [];
    bool[] _voter = [];
    int _self = -1;
    int _quorum, _voterCount;

    // Configuracion vigente (P4): la del ultimo entry Config del log (comprometido o no; se revierte si se trunca), si no la de la cabecera
    // del snapshot, si no la de arranque. _configIndex = indice de ese entry (0 = del snapshot o de arranque).
    readonly RaftConfig _bootstrap;
    RaftConfig _config;
    long _configIndex, _configTerm;

    // Lider que un cambio ya comprometido dejo fuera de los votantes: se retira en su siguiente Tick.
    bool _removed;

    // Miembro que el cambio vigente quito (0 = ninguno): sigue recibiendo Append, sin voto, hasta confirmar una ronda posterior a la que
    // comprometio el cambio; asi sabe que salio y su host libera la replica. Sin esto el lider dejaria de hablarle al anadir el cambio.
    int _retiring;
    long _configCommitRound = long.MaxValue;
    readonly RaftOptions _options;
    readonly Random _random;
    readonly List<RaftMessage> _messages = new();

    // Votos de la ronda en curso por posicion de votante: 0 sin respuesta, 1 concedido, -1 rechazado.
    sbyte[] _votes = [];

    // Lider: mayor ronda que cada par confirmo en el termino actual (CheckQuorum por rondas, no por tiempo).
    long[] _ackedRound = [];

    // Lider, por posicion de votante: siguiente indice a enviar y mayor indice confirmado.
    long[] _next = [];
    long[] _match = [];

    // Lider: tras detectar que un par perdio su log, solo las respuestas de rondas >= este valor pueden subir su match.
    long[] _matchFloor = [];

    // Lider: ultima encarnacion en Recovering aislada por par (0 = ninguna); se devuelve en cada Append/Snapshot a ese par.
    long[] _fencedIncarnation = [];

    // Lider: instante del ultimo trozo de snapshot enviado a cada par (long.MinValue = ninguno en vuelo). Mientras no pase
    // HeartbeatIntervalMs ni llegue su SnapshotResponse, el par solo recibe latidos vacios.
    long[] _snapshotSentAt = [];

    // Lider: snapshot que se envia a cada par (null = ninguno) y bytes que el par ya confirmo. Con algo confirmado se termina ese
    // aunque se compacte otro: empezar de nuevo con cada compactacion podria no acabar nunca.
    RaftSnapshot?[] _snapshotSending = [];
    long[] _snapshotAcked = [];

    // Lider: final (offset + longitud) del ultimo trozo enviado a cada par; solo su respuesta exacta envia el siguiente en el acto.
    long[] _snapshotInFlightEnd = [];

    // Rondas sin confirmacion tras las que el lider se retira: ElectionTimeoutMinMs expresado en latidos. Minimo 2: con 1, la
    // ronda recien creada nunca esta confirmada y el lider se retiraria en su primer latido.
    readonly long _quorumRounds;

    // Lider: instante de envio t0 de las ultimas _quorumRounds rondas, en anillo indexado por ronda. Mientras es lider, la
    // ronda confirmada por mayoria siempre esta en el anillo (CheckQuorum); si no, no alarga el lease.
    readonly (long Round, long SentAt)[] _roundSentAt;

    // Duracion del lease desde t0 (spec 6.3): reloj del lider lento frente a votantes rapidos, menos el margen.
    readonly double _leaseSpan;

    // Solo cuentan para el lease las rondas posteriores a esta: el relleno de _ackedRound en BecomeLeader no es una confirmacion.
    long _leaseFromRound;
    long _leaseEnd = long.MinValue;

    // Lider: tras abortar una transferencia, solo las rondas posteriores a esta alargan el lease (ver TransferBypassesLease).
    long _leaseAfterTransferRound;

    // Lider: transferencia de liderazgo en curso (spec 6.8). Destino (id; 0 = ninguna) y su posicion, inicio, y ronda en que salio el
    // TimeoutNow (0 = aun no).
    int _transferTarget, _transferPeer;
    long _transferStart, _transferRound;

    // Lider, por par: su ultima respuesta llego de una encarnacion en Recovering (no puede recibir el liderazgo).
    bool[] _peerRecovering = [];

    // Seguidor: mayor ronda recibida del lider actual en este termino (0 al cambiar de termino o de papel).
    long _leaderRound;

    // Reutilizados: ordenaciones (commit y lease) y troceo de entries por envio.
    long[] _sorted = [];
    readonly List<RaftEntry> _slice = new();

    int _votedFor;
    long _electionDeadline;

    // Hasta este instante el nodo sigue a un lider vivo y no concede votos ni pre-votos (stickiness).
    long _leaderContactUntil = long.MinValue;

    long _nextHeartbeat;

    // Id de la ultima ronda de heartbeat; se devuelve en las respuestas.
    long _round;

    RaftSnapshot? _snapshotToInstall;

    // Seguidor: snapshot a medias, de un lider y termino concretos; los trozos llegan en orden (uno en vuelo).
    byte[]? _partial;
    long _partialReceived, _partialTerm, _partialIndex, _partialLastTerm, _partialSize;
    int _partialFrom;

    /// <summary>Diagnostico: bytes retenidos por un snapshot recibido a medias (0 = ninguno).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
    public long PartialSnapshotBytes => _partial?.Length ?? 0;

    // Lider: primer entry propuesto sin enviar (0 = ninguno); un latido lo envia todo y lo limpia.
    long _unsentFrom;

    // Solo para el Debug.Assert de reloj monotono.
    long _lastNow;

    /// <summary>
    /// Pool de los Append y sus respuestas (null = mensajes nuevos). Quien recibe de <see cref="TakeMessages"/> pasa a ser dueno de cada
    /// mensaje y debe devolverlo al pool cuando ya no lo toque (o soltarlo); un mensaje entregado a <see cref="Step"/> no se retiene.
    /// </summary>
    public RaftMessagePool? MessagePool { get; init; }

    /// <summary>
    /// El host envia los Append de lider antes del fsync de su log (LocalLogSync; Raft 10.2.1): el lider se cuenta para la mayoria solo
    /// hasta lo que <see cref="LogDurable"/> le confirma. Sin esto (por defecto) el log propio es durable antes de cualquier envio y el
    /// lider se cuenta hasta su ultimo indice.
    /// </summary>
    public bool DeferredSelfDurability { get; init; }

    long _selfDurable;

    long SelfMatch => DeferredSelfDurability ? Math.Min(Log.LastIndex, _selfDurable) : Log.LastIndex;

    /// <summary>
    /// El host confirma que el entry (<paramref name="index"/>, <paramref name="term"/>) y lo anterior estan en disco. Por log matching
    /// el par identifica el entry: un aviso de un entry ya sustituido (otro termino en ese indice) se ignora. Puede comprometer.
    /// </summary>
    public void LogDurable(long index, long term)
    {
        if (index > _selfDurable && Log.TryTerm(index, out long held) && held == term)
        {
            _selfDurable = index;
            if (Role == RaftRole.Leader)
            {
                MaybeCommit();
            }
        }
    }

    RaftMessage NewMessage() => MessagePool?.Rent() ?? new RaftMessage();

    /// <param name="random">
    /// Uno propio por nodo, con semilla distinta (p. ej. la semilla de la simulacion combinada con el id): semillas iguales
    /// producen timeouts identicos y votos divididos sin fin.
    /// </param>
    /// <param name="incarnation">
    /// Identifica este arranque del nodo; distinto de 0 y distinto en cada reinicio (el llamador lo garantiza, p. ej. un
    /// contador persistido): asi el lider distingue respuestas de la encarnacion anterior. No se sortea de
    /// <paramref name="random"/> porque su semilla suele repetirse por id y repetiria la encarnacion.
    /// </param>
    /// <param name="options">
    /// Todos los votantes deben usar el mismo ElectionTimeoutMinMs y MaxDrift: el lease de un lider se apoya en la stickiness de
    /// los demas.
    /// </param>
    /// <param name="now">Reloj monotono del nodo; Tick/Step/Propose nunca reciben un valor menor.</param>
    /// <param name="learner">
    /// Arranca en Recovering aunque su termino sea 0 (P4): un host sin estado en un cluster ya cambiado puede ser uno que perdio el disco y
    /// voto antes; no vota hasta ponerse al dia con un lider.
    /// </param>
    public RaftNode(int id, IReadOnlyList<int> voters, RaftOptions options, Random random, HardState persisted, RaftLog log, long now, long incarnation,
        bool learner = false)
    {
        ArgumentNullException.ThrowIfNull(voters);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfLessThan(id, 1);
        ArgumentOutOfRangeException.ThrowIfZero(incarnation);
        if (options.ElectionTimeoutMinMs <= 0 || options.ElectionTimeoutMaxMs < options.ElectionTimeoutMinMs)
        {
            throw new ArgumentException("Invalid election timeout range.", nameof(options));
        }

        if (options.MaxDrift is < 0 or >= 1 || options.LeaseMarginMs < 0)
        {
            throw new ArgumentException("Invalid lease drift or margin.", nameof(options));
        }

        if (options.HeartbeatIntervalMs <= 0 || options.HeartbeatIntervalMs >= options.ElectionTimeoutMinMs)
        {
            throw new ArgumentException("HeartbeatIntervalMs must be positive and lower than ElectionTimeoutMinMs.", nameof(options));
        }

        if (options.MaxEntriesPerAppend <= 0)
        {
            throw new ArgumentException("MaxEntriesPerAppend must be positive.", nameof(options));
        }

        if (options.MaxAppendBytes <= 0)
        {
            throw new ArgumentException("MaxAppendBytes must be positive.", nameof(options));
        }

        if (options.MaxUncommittedEntries <= 0)
        {
            throw new ArgumentException("MaxUncommittedEntries must be positive.", nameof(options));
        }

        _leaseSpan = options.ElectionTimeoutMinMs * (1 - options.MaxDrift) / (1 + options.MaxDrift) - options.LeaseMarginMs;
        if (_leaseSpan <= 0)
        {
            throw new ArgumentException(
                "The lease span ElectionTimeoutMinMs * (1 - MaxDrift) / (1 + MaxDrift) - LeaseMarginMs must be positive.", nameof(options));
        }

        if (voters.Count < 3 || voters.Count % 2 == 0)
        {
            throw new ArgumentException(
                "A Raft group needs an odd number of voters, at least 3 (Replicas = 1 uses the single-host path, not RaftNode).", nameof(voters));
        }

        try
        {
            _config = _bootstrap = new RaftConfig(0, voters);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException("Voter ids must be >= 1 and unique.", nameof(voters), e);
        }

        Id = id;
        Incarnation = incarnation;
        _options = options;
        _random = random;
        _quorumRounds = Math.Max(2, options.ElectionTimeoutMinMs / options.HeartbeatIntervalMs);
        _roundSentAt = new (long, long)[_quorumRounds];
        _lastNow = now;
        Log = log;
        RescanConfig();
        Term = persisted.CurrentTerm;
        _votedFor = persisted.VotedFor;
        CommitIndex = AppliedIndex = log.Snapshot?.LastIndex ?? 0;

        // Estado duro persistido pero log vacio y sin snapshot: los datos en memoria se perdieron al reiniciar (Durability = Memory).
        // Un log con diario al construir viene de un disco que el almacen da por completo (LocalLog, ver PartitionReplica): es
        // autoritativo aunque este vacio y el nodo vota. Un aprendiz LocalLog recibe el diario despues de construirse. Con Memory nunca hay snapshot aqui.
        Recovering = learner || (log.Journal is null && log.LastIndex == 0 && log.Snapshot is null && persisted.CurrentTerm > 0);

        // Stickiness de reinicio: un nodo con termino persistido pudo seguir a un lider vivo justo antes de caer.
        if (persisted.CurrentTerm > 0)
        {
            _leaderContactUntil = now + options.ElectionTimeoutMinMs;
        }

        ResetElectionDeadline(now);
    }

    public int Id { get; }
    public long Incarnation { get; }
    public RaftOptions Options => _options;
    public RaftRole Role { get; private set; }
    public long Term { get; private set; }

    // 0 = desconocido.
    public int Leader { get; private set; }

    // Aprendiz tras perder memoria: no hace campana ni concede votos hasta ponerse al dia.
    public bool Recovering { get; private set; }

    public HardState HardState => new(Term, _votedFor);

    // Se borra en TakeMessages: leer y persistir HardState antes de drenar los mensajes.
    public bool HardStateChanged { get; private set; }

    // Solo lectura para el llamador: lo modifican Step, Propose y Compact.
    public RaftLog Log { get; }
    public long CommitIndex { get; private set; }

    /// <summary>
    /// Ultimo indice entregado al llamador (por <see cref="TakeCommitted"/> o como snapshot por <see cref="TakeSnapshotToInstall"/>).
    /// Se da por aplicado al entregarlo: el llamador lo aplica antes del siguiente Tick/Step/Propose y de servir lecturas por lease.
    /// </summary>
    public long AppliedIndex { get; private set; }

    /// <summary>
    /// Fin del lease (exclusivo, truncado a ms): t0 de la ultima ronda confirmada por mayoria + la duracion de la spec 6.3.
    /// <see cref="long.MinValue"/> sin lease; se borra al dejar de ser lider.
    /// </summary>
    public long LeaseEnd => _leaseEnd;

    /// <summary>
    /// Solo el lider, y solo antes de <see cref="LeaseEnd"/>: protege respuestas publicadas en <paramref name="now"/>. Una lectura
    /// necesita ademas term(CommitIndex) == Term y AppliedIndex >= CommitIndex: ver <see cref="CanServeLeaseRead"/>.
    /// </summary>
    public bool HasLease(long now) => Role == RaftRole.Leader && now < _leaseEnd;

    /// <summary>
    /// Lectura por lease: lease valido, commit del termino actual (no-op comprometido) y todo lo comprometido aplicado. Supone que lo
    /// entregado por <see cref="TakeSnapshotToInstall"/> y <see cref="TakeCommitted"/> ya esta aplicado (ver <see cref="AppliedIndex"/>).
    /// </summary>
    public bool CanServeLeaseRead(long now) =>
        HasLease(now) && Log.TryTerm(CommitIndex, out long term) && term == Term && AppliedIndex >= CommitIndex;

    // Ultima vez (reloj propio) en que lo aplicado aqui era lo comprometido por el lider: un Append aceptado del lider tras el que el
    // commit local alcanzo el del lider, o una lectura por lease. long.MinValue = nunca.
    long _syncedAt = long.MinValue;
    long _syncTerm, _syncRound;

    /// <summary>
    /// Lectura con antiguedad acotada (spec 6.12, <c>[ReadOnly(MaxStalenessMs)]</c>): todo lo comprometido aplicado, fuera de Recovering,
    /// y lo aplicado era lo comprometido del lider hace como mucho <paramref name="maxStalenessMs"/> de reloj propio (mas el retardo de ida
    /// del mensaje que lo dijo). Un lider con lectura por lease sirve siempre. No depende del lider actual: sigue disponible en una eleccion.
    /// </summary>
    public bool CanServeStaleRead(long now, int maxStalenessMs)
    {
        if (Recovering || AppliedIndex < CommitIndex)
        {
            return false;
        }

        if (CanServeLeaseRead(now))
        {
            _syncedAt = now;
            return true;
        }

        return _syncedAt != long.MinValue && now - _syncedAt <= maxStalenessMs;
    }

    // Lider: mayor indice que el votante confirma tener (el propio LastIndex para si mismo).
    public long MatchIndexOf(int id)
    {
        int i = IndexOf(id);
        if (i < 0)
        {
            throw new ArgumentException("Unknown voter.", nameof(id));
        }

        return i == _self ? Log.LastIndex : _match[i];
    }

    /// <summary>
    /// Primer instante en que <see cref="Tick"/> tiene trabajo: el siguiente latido del lider o el plazo de eleccion del resto. Un Tick
    /// anterior no cambia nada; un Step o un Propose pueden moverlo (hay que volver a leerlo tras cada drenaje).
    /// </summary>
    public long NextDeadline => Role == RaftRole.Leader ? _nextHeartbeat : _electionDeadline;

    /// <summary>
    /// El llamador supo que la conexion con el lider <paramref name="leader"/> se cayo (aviso del transporte). Un seguidor de ese lider
    /// adelanta su plazo de eleccion a max(fin de su stickiness, <paramref name="now"/>) + <paramref name="rank"/> x HeartbeatIntervalMs / 2,
    /// si es anterior al que tenia. <paramref name="rank"/> es su orden entre los votantes que quedan (0 = el primero): el primero hace
    /// campana justo al acabar la stickiness y los demas se escalonan, sin votos partidos.
    /// <para>
    /// Solo cambia cuando, no que: la stickiness, CheckQuorum y el lease (spec 6.3) quedan igual. El lease de un lider se apoya en que ningun
    /// votante que confirmo su ronda conceda votos ni haga campana antes de su propio fin de stickiness (contacto + ElectionTimeoutMinMs);
    /// el plazo normal ya cumple eso (contacto + [min, max)) y este nunca cae antes de ese fin. Un aviso viejo o falso (el lider sigue vivo)
    /// lo deshace el siguiente latido (cada contacto reinicia el plazo), y si no llega, la campana es la que habria igual tras el timeout.
    /// Se ignora si este nodo no es seguidor de <paramref name="leader"/> o esta en Recovering.
    /// </para>
    /// </summary>
    public void LeaderUnreachable(int leader, long now, int rank)
    {
        AssertMonotonic(now);
        ArgumentOutOfRangeException.ThrowIfNegative(rank);
        if (Role != RaftRole.Follower || leader == 0 || Leader != leader || Recovering)
        {
            return;
        }

        long deadline = Math.Max(_leaderContactUntil, now) + (long)rank * (_options.HeartbeatIntervalMs / 2);
        if (deadline < _electionDeadline)
        {
            _electionDeadline = deadline;
        }
    }


    /// <summary>Lider: destino de la transferencia de liderazgo en curso (0 = ninguna).</summary>
    public int TransferTarget => _transferTarget;

    /// <summary>Lider: la ultima respuesta del votante <paramref name="id"/> llego de una encarnacion en Recovering (no puede recibir el liderazgo).</summary>
    public bool PeerRecovering(int id)
    {
        int i = IndexOf(id);
        return i >= 0 && i != _self && _peerRecovering[i];
    }

    /// <summary>
    /// Lider: el votante <paramref name="id"/> confirmo una de las dos ultimas rondas de latido (esta vivo y al habla). Un par caido o recien
    /// reiniciado conserva su ultimo match, que en una particion quieta empata con el de uno vivo: sin esto podia ser destino de un handoff.
    /// </summary>
    public bool PeerActive(int id)
    {
        int i = IndexOf(id);
        return i >= 0 && i != _self && Role == RaftRole.Leader && _ackedRound[i] >= _round - 2;
    }

    /// <summary>
    /// Transferencia de liderazgo (spec 6.8). Solo el lider y sin otra en curso; <paramref name="target"/> es otro votante que no esta en
    /// Recovering (0 = el de mayor match). Devuelve false sin hacer nada si no se puede.
    /// <para>
    /// Suelta el lease en el acto y no lo alarga mientras dure: los votos de la campana del destino saltan la stickiness de quien sigue a
    /// este lider. Mientras dura, <see cref="Propose(ReadOnlyMemory{byte}, long, bool)"/> se niega. Con el destino al dia (match = ultimo
    /// indice) le envia un TimeoutNow, una vez. Si en ElectionTimeoutMinMs no se ha retirado, aborta y sigue de lider; el lease vuelve
    /// solo con rondas posteriores a la ventana de la transferencia.
    /// </para>
    /// </summary>
    public bool TransferLeadership(int target, long now)
    {
        AssertMonotonic(now);
        if (Role != RaftRole.Leader || _transferTarget != 0)
        {
            return false;
        }

        int peer = target == 0 ? MostCaughtUpPeer() : IndexOf(target);
        if (peer < 0 || peer == _self || !_voter[peer] || _peerRecovering[peer] || _ackedRound[peer] < _round - 2)
        {
            return false;
        }

        _transferTarget = _members[peer];
        _transferPeer = peer;
        _transferStart = now;
        _transferRound = 0;
        _leaseEnd = long.MinValue;

        // Si el destino va atrasado y Replicate no le envia nada, un Append en el acto en vez de esperar al latido.
        bool behind = _match[peer] < Log.LastIndex && _next[peer] != _unsentFrom;
        Replicate(now);
        if (behind)
        {
            SendAppend(peer, now);
        }

        MaybeSendTimeoutNow();
        return true;
    }

    // Par con mayor match que no esta en Recovering y confirmo una ronda reciente (-1 = ninguno).
    int MostCaughtUpPeer()
    {
        int best = -1;
        for (int i = 0; i < _members.Length; i++)
        {
            if (i != _self && _voter[i] && !_peerRecovering[i] && _ackedRound[i] >= _round - 2 && (best < 0 || _match[i] > _match[best]))
            {
                best = i;
            }
        }

        return best;
    }

    void MaybeSendTimeoutNow()
    {
        int peer = _transferPeer;
        if (_transferTarget == 0 || _transferRound != 0 || _match[peer] != Log.LastIndex || _peerRecovering[peer])
        {
            return;
        }

        _transferRound = _round;
        Send(new RaftMessage { Type = RaftMessageType.TimeoutNow, To = _transferTarget, Term = Term, TransferFrom = Id, Round = _round });
    }

    // Sigue de lider tras una transferencia que no termino: el destino murio o el TimeoutNow se perdio.
    void AbortTransfer()
    {
        _leaseAfterTransferRound = Math.Max(_leaseAfterTransferRound, Math.Max(_round, _transferRound + _quorumRounds));
        _transferTarget = 0;
    }

    // Voto de la campana de una transferencia (Vote con TransferFrom) que salta la stickiness de este nodo. Solo si la ordeno el lider al
    // que sigue, en el termino siguiente al suyo:
    // - el propio lider, solo con la transferencia en curso (sin lease);
    // - un seguidor, solo si no ha visto rondas de ese lider posteriores a la ronda del TimeoutNow + _quorumRounds. Al abortar, el lider
    //   solo recupera lease con rondas posteriores a esa (_leaseAfterTransferRound), asi que una mayoria que se lo da ya no salta la
    //   stickiness por un voto atrasado. Un lider posterior no es el que se sigue, o es de otro termino: nunca se salta su stickiness.
    bool TransferBypassesLease(RaftMessage message) =>
        message.Type == RaftMessageType.Vote && message.TransferFrom != 0 && message.TransferFrom == Leader && message.Term == Term + 1
        && (Role == RaftRole.Leader ? _transferTarget != 0 : _leaderRound <= message.Round + _quorumRounds);

    public void Tick(long now)
    {
        AssertMonotonic(now);
        if (Role == RaftRole.Leader)
        {
            if (_removed)
            {
                BecomeFollower(Term, 0, now);
                return;
            }

            if (_transferTarget != 0 && now - _transferStart >= _options.ElectionTimeoutMinMs)
            {
                AbortTransfer();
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

        if (Recovering || !SelfVoter)
        {
            ResetElectionDeadline(now);
            return;
        }

        BecomePreCandidate(now);
    }

    public void Step(RaftMessage message, long now)
    {
        AssertMonotonic(now);
        // Las peticiones de un no miembro se atienden (Raft estandar: un lider o candidato de una configuracion que este nodo aun no
        // conoce); sus respuestas no cuentan (from < 0).
        int from = IndexOf(message.From);
        if (message.From == Id || message.To != Id)
        {
            return;
        }

        bool transfer = false;
        if (message.Term > Term)
        {
            // Se decide antes de cambiar de termino, que olvida al lider seguido.
            transfer = TransferBypassesLease(message);
            switch (message.Type)
            {
                case RaftMessageType.PreVote or RaftMessageType.Vote when InLease(now) && !transfer:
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
                    // El lider obsoleto descubre el termino nuevo y se retira. Sin ronda ni prev: la ronda es de otra encarnacion
                    // o termino y, con el termino actual, contaria como confirmacion para un lider nuevo de este termino.
                    Send(new RaftMessage
                    {
                        Type = message.Type == RaftMessageType.Append ? RaftMessageType.AppendResponse : RaftMessageType.SnapshotResponse,
                        To = message.From,
                        Term = Term,
                        Reject = true,
                        Round = 0,
                        Index = -1,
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
                HandleVoteRequest(message, now, preVote: true, transfer: false);
                break;
            case RaftMessageType.Vote:
                HandleVoteRequest(message, now, preVote: false, transfer);
                break;
            case RaftMessageType.TimeoutNow:
                // Solo lo envia el lider de su termino, que aqui ya es el nuestro (uno mayor se adopto arriba, olvidando al lider): sin lider
                // conocido es de el. Pasa en un votante recien reiniciado con su log (LocalLog) antes del primer Append de esta encarnacion.
                // No atrasado: campana en el acto.
                if (Role == RaftRole.Follower && SelfVoter && (message.From == Leader || Leader == 0) && !Recovering && _leaderRound <= message.Round + _quorumRounds)
                {
                    BecomeCandidate(now, message.From, message.Round);
                }

                break;
            case RaftMessageType.PreVoteResponse:
                if (Role == RaftRole.PreCandidate && from >= 0 && _voter[from] && message.Term == (message.Reject ? Term : Term + 1))
                {
                    HandleVoteResponse(from, message.Reject, now);
                }

                break;
            case RaftMessageType.VoteResponse:
                if (Role == RaftRole.Candidate && from >= 0 && _voter[from])
                {
                    HandleVoteResponse(from, message.Reject, now);
                }

                break;
            case RaftMessageType.Append:
                ContactLeader(message.From, now);
                _leaderRound = Math.Max(_leaderRound, message.Round);
                HandleAppend(message);
                // Refresca la frescura de las lecturas acotadas solo si el commit del lider es todo lo comprometido en el cluster:
                // - enviado dentro de su lease (ningun otro lider pudo comprometer nada; un lider depuesto que aun envia no lo tiene);
                // - su commit es de su termino (un lider nuevo arrastra el commit viejo hasta comprometer su no-op);
                // - una ronda posterior a la ultima que refresco (un Append duplicado o retrasado lleva un commit viejo; _leaderRound no
                //   sirve, vuelve a 0 al pasar a seguidor dentro del mismo termino).
                if (!Recovering && message.Leased && (Term != _syncTerm || message.Round > _syncRound) && CommitIndex >= message.Commit
                    && Log.TryTerm(message.Commit, out long commitTerm) && commitTerm == Term)
                {
                    _syncedAt = now;
                    _syncTerm = Term;
                    _syncRound = message.Round;
                }

                break;
            case RaftMessageType.Snapshot:
                ContactLeader(message.From, now);
                _leaderRound = Math.Max(_leaderRound, message.Round);
                HandleSnapshot(message);
                break;
            case RaftMessageType.AppendResponse or RaftMessageType.SnapshotResponse:
                // Toda respuesta real de este liderazgo lleva una ronda enviada tras la eleccion (> relleno) y no posterior a la actual.
                if (Role == RaftRole.Leader && from >= 0 && message.Round > _leaseFromRound && message.Round <= _round)
                {
                    if (message.Round > _ackedRound[from])
                    {
                        _ackedRound[from] = message.Round;
                        ExtendLease();
                    }

                    HandleAppendResponse(from, message, now);
                }

                break;
        }
    }

    /// <summary>
    /// Solo el lider. Devuelve false (sin proponer) si no es lider, si transfiere el liderazgo o si ya hay
    /// <see cref="RaftOptions.MaxUncommittedEntries"/> entries sin comprometer.
    /// </summary>
    public bool Propose(ReadOnlyMemory<byte> data, long now) => Propose(data, now, send: true);

    /// <summary>
    /// Como <see cref="Propose(ReadOnlyMemory{byte}, long)"/>; con <paramref name="send"/> false solo anexa y el envio queda para
    /// <see cref="Replicate"/>, de modo que un lote de entries sale en un solo Append por par.
    /// </summary>
    public bool Propose(ReadOnlyMemory<byte> data, long now, bool send)
    {
        AssertMonotonic(now);
        if (Role != RaftRole.Leader || _transferTarget != 0 || Log.LastIndex - CommitIndex >= _options.MaxUncommittedEntries)
        {
            return false;
        }

        Log.AppendLeader(new RaftEntry(Term, 0, RaftEntryKind.Normal, data));
        MaybeCommit();
        if (_unsentFrom == 0)
        {
            _unsentFrom = Log.LastIndex;
        }

        if (send)
        {
            Replicate(now);
        }

        return true;
    }

    /// <summary>Envia lo propuesto con send false a cada par sin nada en vuelo (su next es el primer entry sin enviar).</summary>
    public void Replicate(long now)
    {
        AssertMonotonic(now);
        long from = _unsentFrom;
        _unsentFrom = 0;
        if (from == 0 || Role != RaftRole.Leader)
        {
            return;
        }

        // El resto de pares recibe los entries al confirmar el envio anterior.
        RaftEntry[]? shared = null;
        long sharedNext = 0;
        for (int i = 0; i < _members.Length; i++)
        {
            if (i != _self && _next[i] == from)
            {
                SendAppend(i, now, ref shared, ref sharedNext);
            }
        }
    }

    /// <summary>
    /// Compacta el log hasta <paramref name="index"/> (ya aplicado) con el estado serializado del llamador. Solo despues de
    /// <see cref="TakeSnapshotToInstall"/> y <see cref="TakeCommitted"/> del mismo drenaje.
    /// </summary>
    /// <param name="snapshotData">Empieza por <see cref="SnapshotHeader"/> de <paramref name="index"/> (la configuracion vigente ahi).</param>
    public void Compact(long index, ReadOnlyMemory<byte> snapshotData)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, AppliedIndex);
        if (index < Log.FirstIndex)
        {
            return;
        }

        ReadOnlySpan<byte> header = snapshotData.Span;
        if (!RaftConfig.Read(ref header).SameAs(ConfigAt(index)))
        {
            throw new ArgumentException($"The snapshot header does not hold the configuration at index {index}.", nameof(snapshotData));
        }

        Log.TryTerm(index, out long term);
        Log.Compact(new RaftSnapshot(index, term, snapshotData));
    }

    /// <summary>
    /// Cabecera con la que empieza todo snapshot de <see cref="Compact"/>: la configuracion vigente en <paramref name="index"/>, que el
    /// snapshot sustituye junto con los entries. <see cref="TakeSnapshotToInstall"/> la quita; en <see cref="Log"/> sigue
    /// (<see cref="RaftConfig.SnapshotBody"/>).
    /// </summary>
    public void WriteSnapshotHeader(System.Buffers.IBufferWriter<byte> writer, long index) => ConfigAt(index).Write(writer);

    /// <inheritdoc cref="WriteSnapshotHeader"/>
    public byte[] SnapshotHeader(long index) => ConfigAt(index).Encode();

    /// <summary>Configuracion vigente: la del ultimo entry Config del log, comprometido o no (P4).</summary>
    public RaftConfig Config => _config;

    /// <summary>Indice del entry Config vigente (0 = la del snapshot o la de arranque). Comprometida si no supera <see cref="CommitIndex"/>.</summary>
    public long ConfigIndex => _configIndex;

    /// <summary>Este nodo es miembro (votante o aprendiz) de la configuracion vigente.</summary>
    public bool IsMember => _self >= 0;

    /// <summary>Este nodo es votante en la configuracion vigente: solo entonces hace campana.</summary>
    public bool IsVoter => SelfVoter;

    bool SelfVoter => _self >= 0 && _voter[_self];

    /// <summary>
    /// Cambio de membresia de un servidor (P4; tesis de Ongaro, 4.1): <paramref name="next"/> difiere de <see cref="Config"/> en un
    /// aprendiz anadido, un aprendiz promovido o un miembro quitado (<see cref="RaftConfig.IsSingleChangeTo"/>). Rige en cuanto se anade al
    /// log. Un aprendiz solo se promueve al dia, activo y fuera de Recovering. Solo el lider, sin transferencia en curso, con la configuracion anterior ya comprometida y un entry de su termino comprometido
    /// (sin eso, dos lideres sucesivos podrian comprometer cambios que juntan mayorias disjuntas). Devuelve false sin hacer nada si no.
    /// Un lider que se quita a si mismo sigue liderando sin contarse hasta comprometer el cambio, y luego se retira.
    /// </summary>
    public bool ProposeConfig(RaftConfig next, long now)
    {
        ArgumentNullException.ThrowIfNull(next);
        AssertMonotonic(now);
        if (Role != RaftRole.Leader || _transferTarget != 0 || _configIndex > CommitIndex || !Log.TryTerm(CommitIndex, out long term)
            || term != Term || Log.LastIndex - CommitIndex >= _options.MaxUncommittedEntries || !_config.IsSingleChangeTo(next))
        {
            return false;
        }

        // Solo se promueve un aprendiz al dia (match >= commit), que respondio una ronda reciente y no esta en Recovering: un votante que
        // aun no puede votar cuenta en la mayoria y, con otros asi, deja la particion sin lider que lo ponga al dia.
        int promoted = next.Voters.FirstOrDefault(id => !_config.IsVoter(id));
        if (promoted != 0 && IndexOf(promoted) is int peer
            && (_peerRecovering[peer] || _match[peer] < CommitIndex || _ackedRound[peer] < _round - 2))
        {
            return false;
        }

        Log.AppendLeader(new RaftEntry(Term, 0, RaftEntryKind.Config, next.Encode()));
        UseConfig(next, Log.LastIndex, Term, _config);
        MaybeCommit();
        if (_unsentFrom == 0)
        {
            _unsentFrom = Log.LastIndex;
        }

        // Los miembros nuevos aun no tienen nada en vuelo: el latido completo los alcanza a todos.
        BroadcastHeartbeat(now);
        return true;
    }

    // Configuracion vigente en index (<= LastIndex): la del ultimo entry Config hasta ahi, si no la del snapshot, si no la de arranque.
    RaftConfig ConfigAt(long index)
    {
        if (_configIndex <= index)
        {
            return _config;
        }

        for (long i = index; i >= Log.FirstIndex; i--)
        {
            if (Log.TryEntry(i, out RaftEntry entry) && entry.Kind == RaftEntryKind.Config)
            {
                return RaftConfig.Decode(entry.Data.Span);
            }
        }

        return SnapshotConfig() ?? _bootstrap;
    }

    RaftConfig? SnapshotConfig()
    {
        if (Log.Snapshot is not { } snapshot)
        {
            return null;
        }

        ReadOnlySpan<byte> header = snapshot.Data.Span;
        return RaftConfig.Read(ref header);
    }

    // Tras anadir o truncar entries: si el entry Config vigente ya no esta (truncado) o llego otro, se busca de nuevo.
    void RefreshConfig(ReadOnlySpan<RaftEntry> appended)
    {
        bool stale = _configIndex > 0 && !(Log.TryTerm(_configIndex, out long term) && term == _configTerm);
        foreach (RaftEntry entry in appended)
        {
            stale |= entry.Kind == RaftEntryKind.Config;
        }

        if (stale)
        {
            RescanConfig(_config);
        }
    }

    // ponytail: recorre el log hacia atras hasta el ultimo Config; solo tras un Config nuevo o un truncado (raros), acotado por el log
    // retenido entre snapshots.
    // previous: la configuracion de la que viene un paso hacia delante (su miembro quitado pasa a retirarse); null tras un snapshot o al
    // construir, donde no se sabe.
    void RescanConfig(RaftConfig? previous = null)
    {
        for (long i = Log.LastIndex; i >= Log.FirstIndex; i--)
        {
            if (Log.TryEntry(i, out RaftEntry entry) && entry.Kind == RaftEntryKind.Config)
            {
                UseConfig(RaftConfig.Decode(entry.Data.Span), i, entry.Term, previous);
                return;
            }
        }

        UseConfig(SnapshotConfig() ?? _bootstrap, 0, 0);
    }

    void UseConfig(RaftConfig config, long index, long term, RaftConfig? previous = null)
    {
        _configIndex = index;
        _configTerm = term;
        _configCommitRound = long.MaxValue;
        _retiring = 0;
        if (previous is not null && index > 0)
        {
            foreach (int id in previous.Voters.Concat(previous.Learners))
            {
                if (id != Id && !config.IsMember(id))
                {
                    _retiring = id;
                }
            }
        }

        _config = config;
        SetMembers(config);
    }

    // Arrays por par para los miembros de config (y el que se retira); un par que sigue conserva su estado (match, rondas, snapshot en vuelo).
    void SetMembers(RaftConfig config)
    {
        int voters = config.Voters.Count, count = voters + config.Learners.Count + (_retiring != 0 ? 1 : 0);
        var members = new int[count];
        var voter = new bool[count];
        for (int i = 0; i < count; i++)
        {
            members[i] = i < voters ? config.Voters[i] : i - voters < config.Learners.Count ? config.Learners[i - voters] : _retiring;
            voter[i] = i < voters;
        }

        int[] old = _members;
        _votes = Remap(_votes, old, members, (sbyte)0);
        _ackedRound = Remap(_ackedRound, old, members, 0L);
        _next = Remap(_next, old, members, Log.LastIndex + 1);
        _match = Remap(_match, old, members, 0L);
        _matchFloor = Remap(_matchFloor, old, members, 0L);
        _fencedIncarnation = Remap(_fencedIncarnation, old, members, 0L);
        _snapshotSentAt = Remap(_snapshotSentAt, old, members, long.MinValue);
        _snapshotSending = Remap(_snapshotSending, old, members, null);
        _snapshotAcked = Remap(_snapshotAcked, old, members, 0L);
        _snapshotInFlightEnd = Remap(_snapshotInFlightEnd, old, members, 0L);
        _peerRecovering = Remap(_peerRecovering, old, members, false);
        _sorted = new long[count];
        _members = members;
        _voter = voter;
        _voterCount = voters;
        _quorum = voters / 2 + 1;
        _self = Array.IndexOf(members, Id);
        if (_transferTarget != 0)
        {
            _transferPeer = Array.IndexOf(members, _transferTarget);
            if (_transferPeer < 0 || !voter[_transferPeer])
            {
                AbortTransfer();
            }
        }
    }

    static T[] Remap<T>(T[] values, int[] oldIds, int[] newIds, T fill)
    {
        var result = new T[newIds.Length];
        for (int i = 0; i < newIds.Length; i++)
        {
            int at = Array.IndexOf(oldIds, newIds[i]);
            result[i] = at >= 0 && at < values.Length ? values[at] : fill;
        }

        return result;
    }

    public void TakeMessages(List<RaftMessage> into)
    {
        into.AddRange(_messages);
        _messages.Clear();
        HardStateChanged = false;
    }

    /// <summary>
    /// Entrega los entries comprometidos aun no entregados y avanza <see cref="AppliedIndex"/> hasta ellos: el llamador los aplica
    /// (omitiendo los <see cref="RaftEntryKind.Noop"/>) dentro de este drenaje.
    /// </summary>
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

    // Debe drenarse e instalarse antes de TakeCommitted: los entries comprometidos siguientes parten del snapshot, y
    // AppliedIndex ya lo cuenta como aplicado.
    // Sin la cabecera de configuracion: solo los datos del llamador.
    public RaftSnapshot? TakeSnapshotToInstall()
    {
        var snapshot = _snapshotToInstall;
        _snapshotToInstall = null;
        return snapshot is null ? null : snapshot with { Data = RaftConfig.SnapshotBody(snapshot.Data) };
    }

    void HandleVoteRequest(RaftMessage message, long now, bool preVote, bool transfer)
    {
        bool upToDate = message.LogTerm > Log.LastTerm || (message.LogTerm == Log.LastTerm && message.Index >= Log.LastIndex);
        bool free = _votedFor == message.From || (_votedFor == 0 && Leader == 0) || (preVote && message.Term > Term);
        bool grant = upToDate && free && !Recovering && (transfer || !InLease(now));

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
        for (int i = 0; i < _votes.Length; i++)
        {
            sbyte vote = _voter[i] ? _votes[i] : (sbyte)0;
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
        else if (rejected > _voterCount - _quorum)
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
        // La marca se decide antes de salir de Recovering: la respuesta que cierra la recuperacion sigue marcada.
        long incarnation = Recovering ? Incarnation : 0;
        long match = Log.Append(message.Index, message.LogTerm, message.Entries);
        if (match >= 0)
        {
            RefreshConfig(message.Entries);
            // Solo se compromete lo verificado contra el lider (match), nunca un sufijo no verificado.
            CommitIndex = Math.Max(CommitIndex, Math.Min(message.Commit, match));
            EndRecovery(message);

            // Un snapshot a medias que el log ya cubre no se terminara: su buffer se suelta.
            if (_partial is not null && CommitIndex >= _partialIndex)
            {
                _partial = null;
            }
        }

        RaftMessage response = NewMessage();
        response.Type = RaftMessageType.AppendResponse;
        response.To = message.From;
        response.Term = Term;
        response.Reject = match < 0;
        if (match < 0)
        {
            // Pista: el ultimo indice que pudo coincidir con el lider (findConflictByTerm) y su termino aqui. El lider salta todo un
            // termino en conflicto por ronda en vez de un entry.
            long hint = Log.FindConflictByTerm(message.Index, message.LogTerm);
            response.RejectHint = hint;
            response.LogTerm = Log.TryTerm(hint, out long hintTerm) ? hintTerm : 0;
        }

        // En un rechazo, el prev rechazado: el lider descarta los rechazos obsoletos o duplicados.
        response.Index = match < 0 ? message.Index : match;
        response.Round = message.Round;
        response.Incarnation = incarnation;
        Send(response);
    }

    void HandleSnapshot(RaftMessage message)
    {
        if (message.Snapshot is not { } chunk)
        {
            return;
        }

        long incarnation = Recovering ? Incarnation : 0;
        long held = message.Size;

        // Lo ya comprometido coincide con el lider; solo un snapshot posterior sustituye estado.
        if (chunk.LastIndex > CommitIndex)
        {
            held = TakeChunk(message, chunk, out RaftSnapshot? snapshot);
            if (held < 0)
            {
                return;
            }

            if (snapshot is not null)
            {
                // Cabecera invalida: se rechaza antes de tocar el log (InvalidDataException).
                ReadOnlySpan<byte> header = snapshot.Data.Span;
                RaftConfig.Read(ref header);
                Log.Restore(snapshot);
                RescanConfig();
                _snapshotToInstall = snapshot;
                CommitIndex = AppliedIndex = snapshot.LastIndex;
            }
        }
        else
        {
            _partial = null;
        }

        EndRecovery(message);
        Send(new RaftMessage
        {
            Type = RaftMessageType.SnapshotResponse,
            To = message.From,
            Term = Term,
            Index = chunk.LastIndex,
            Round = message.Round,
            Incarnation = incarnation,
            Offset = held,
            Size = message.Size,
        });
    }

    // Junta los trozos en orden y devuelve los bytes que tiene de ese snapshot (Size = completo, en snapshot; -1 = trozo invalido,
    // descartado sin responder). Un trozo repetido o fuera de orden no cambia nada: la respuesta dice desde donde seguir.
    long TakeChunk(RaftMessage message, RaftSnapshot chunk, out RaftSnapshot? snapshot)
    {
        snapshot = null;
        long size = message.Size, offset = message.Offset;
        int length = chunk.Data.Length;
        if (size < 0 || size > Array.MaxLength || offset < 0 || offset > size - length || (length == 0 && offset < size))
        {
            return -1;
        }

        if (offset == 0 && length == size)
        {
            _partial = null;
            snapshot = chunk;
            return size;
        }

        bool same = _partial is not null && _partialFrom == message.From && _partialTerm == message.Term
            && _partialIndex == chunk.LastIndex && _partialLastTerm == chunk.LastTerm && _partialSize == size;
        if (same && offset < _partialReceived)
        {
            return _partialReceived;
        }

        if (offset == 0)
        {
            // El total (Size) lo declara el par: no se reserva por adelantado (un trozo de pocos bytes que declarara ~2 GB los reservaria, y una
            // trama con un trozo asi por particion los multiplicaria). El buffer crece con lo recibido, doblando hasta el total.
            _partial = new byte[length];
            (_partialFrom, _partialTerm, _partialIndex, _partialLastTerm, _partialReceived, _partialSize) =
                (message.From, message.Term, chunk.LastIndex, chunk.LastTerm, 0, size);
            same = true;
        }

        if (!same || offset != _partialReceived)
        {
            return same ? _partialReceived : 0;
        }

        long needed = _partialReceived + length;
        if (needed > _partial!.Length) Array.Resize(ref _partial, (int)Math.Min(size, Math.Max(needed, 2L * _partial.Length)));
        chunk.Data.Span.CopyTo(_partial.AsSpan((int)offset));
        _partialReceived = needed;
        if (_partialReceived == size)
        {
            // Crece como mucho hasta size, asi que aqui mide exactamente size.
            snapshot = new RaftSnapshot(chunk.LastIndex, chunk.LastTerm, _partial);
            _partial = null;
        }

        return _partialReceived;
    }

    // El aprendiz termina al alcanzar el commit del lider actual, siempre que ese commit sea de su termino (asi incluye todo lo
    // comprometido antes de la eleccion) y que el lider ya haya aislado esta encarnacion (eco): desde entonces sus acks
    // anteriores al reinicio no cuentan.
    void EndRecovery(RaftMessage message)
    {
        if (Recovering && message.Incarnation == Incarnation && CommitIndex >= message.Commit
            && Log.TryTerm(message.Commit, out long term) && term == Term)
        {
            Recovering = false;
        }
    }

    void HandleAppendResponse(int peer, RaftMessage message, long now)
    {
        // Respuesta de un aprendiz: la primera de cada encarnacion anula su match, porque los acks de antes del reinicio pueden
        // seguir en vuelo. Solo una ronda posterior vuelve a subirlo.
        if (message.Incarnation != 0 && message.Incarnation != _fencedIncarnation[peer])
        {
            _fencedIncarnation[peer] = message.Incarnation;
            FenceMatch(peer);

            // El snapshot en vuelo iba a la encarnacion anterior: la nueva puede recibir uno ya, desde el principio.
            _snapshotSentAt[peer] = long.MinValue;
            _snapshotSending[peer] = null;
            _snapshotAcked[peer] = 0;
        }

        _peerRecovering[peer] = message.Incarnation != 0;

        // El destino de la transferencia volvio como aprendiz (reinicio): nunca aceptara el TimeoutNow; se aborta ya, sin esperar la ventana.
        if (_transferTarget != 0 && peer == _transferPeer && _peerRecovering[peer])
        {
            AbortTransfer();
        }

        // Un trozo ya respondio; el envio solo queda libre en el acto si es la respuesta al trozo en vuelo (o fin del snapshot), mas
        // abajo. Una respuesta repetida o atrasada no lo libera: si no, cada copia en vuelo arrastraria su propia cadena de trozos.
        if (message.Reject)
        {
            // Solo cuenta el rechazo del prev que se enviaria ahora; uno obsoleto o duplicado se ignora. Incluye el rechazo de
            // los latidos con snapshot en vuelo: su prev es la base del snapshot, nunca next - 1.
            if (message.Index != _next[peer] - 1)
            {
                return;
            }

            // Con el termino del seguidor en su pista, el lider busca en su propio log el ultimo indice que puede coincidir con el
            // (findConflictByTerm); asi un lider depuesto con un sufijo largo de otro termino se pone al dia en una o dos rondas.
            long hint = message.RejectHint;
            if (message.LogTerm > 0)
            {
                hint = Log.FindConflictByTerm(hint, message.LogTerm);
            }

            _next[peer] = Math.Max(1, Math.Min(_next[peer] - 1, hint + 1));

            // Respaldo: el par tiene menos de lo que confirmo, asi que perdio su log.
            if (message.RejectHint < _match[peer])
            {
                FenceMatch(peer);
            }

            SendAppend(peer, now);
            return;
        }

        if (message.Type == RaftMessageType.SnapshotResponse)
        {
            // Snapshot a medias: el par dice cuantos bytes tiene (0 si perdio lo anterior). Solo la respuesta al trozo en vuelo (justo
            // su final) envia el siguiente ya; cualquier otra deja lo que tiene el par para la repeticion del latido. Una de otro
            // snapshot (obsoleto) se ignora.
            if (message.Offset < message.Size)
            {
                if (_snapshotSending[peer] is { } sending && sending.LastIndex == message.Index && sending.Data.Length == message.Size
                    && message.Offset >= 0)
                {
                    // Solo avanza (una respuesta atrasada no lo baja), salvo a 0: el par perdio lo anterior y se empieza de nuevo.
                    if (message.Offset == 0 || message.Offset > _snapshotAcked[peer])
                    {
                        _snapshotAcked[peer] = message.Offset;
                    }

                    if (message.Offset == _snapshotInFlightEnd[peer])
                    {
                        _snapshotSentAt[peer] = long.MinValue;
                        SendAppend(peer, now);
                    }
                }

                return;
            }

            _snapshotSentAt[peer] = long.MinValue;

            // Instalado (o ya cubierto). Uno anterior al que se envia no tira el avance de este.
            if (_snapshotSending[peer] is not { } current || current.LastIndex <= message.Index)
            {
                _snapshotSending[peer] = null;
                _snapshotAcked[peer] = 0;
            }
        }

        // Una respuesta obsoleta nunca baja match ni next; una anterior al suelo solo avanza next.
        if (message.Index > _match[peer] && message.Round >= _matchFloor[peer])
        {
            _match[peer] = message.Index;
            MaybeCommit();
        }

        if (message.Index >= _next[peer])
        {
            _next[peer] = message.Index + 1;

            // Ya al dia respecto a la compactacion (p. ej. snapshot instalado con la respuesta perdida): una compactacion
            // posterior puede enviarle otro snapshot sin esperar la ventana.
            if (_next[peer] >= Log.FirstIndex)
            {
                _snapshotSentAt[peer] = long.MinValue;
                _snapshotSending[peer] = null;
                _snapshotAcked[peer] = 0;
            }

            if (_next[peer] <= Log.LastIndex)
            {
                SendAppend(peer, now);
            }
        }

        if (peer == _transferPeer)
        {
            MaybeSendTimeoutNow();
        }

        // El que se retira ya tiene el cambio y supo que esta comprometido (todo Append de una ronda posterior a la del commit lo lleva): deja
        // de recibir. Si se retiro antes con un Append de la misma ronda, no responde mas y lo corta el tope de rondas de BroadcastHeartbeat.
        if (_members[peer] == _retiring && message.Index >= _configIndex && message.Round > _configCommitRound)
        {
            _retiring = 0;
            SetMembers(_config);
        }
    }

    // Solo una respuesta a una ronda posterior, enviada ya a la nueva encarnacion, vuelve a subir el match del par.
    void FenceMatch(int peer)
    {
        _match[peer] = 0;
        _matchFloor[peer] = _round + 1;
    }

    // Avanza al mayor N que una mayoria (el lider incluido) tiene y cuyo termino es el actual.
    // Un par en Recovering cuenta desde que su match alcanza el commit que tenia el lider al contactarlo; como solo se evalua
    // N > CommitIndex, cualquier match >= N ya lo cumple y no hace falta estado aparte.
    // Solo cuentan los votantes; un lider que se quito a si mismo no se cuenta, y al comprometerse el cambio se retira (en su Tick).
    void MaybeCommit()
    {
        int count = 0;
        for (int i = 0; i < _members.Length; i++)
        {
            if (_voter[i])
            {
                _sorted[count++] = i == _self ? SelfMatch : _match[i];
            }
        }

        Array.Sort(_sorted, 0, count);
        long n = _sorted[count - _quorum];
        if (n > CommitIndex && Log.TryTerm(n, out long term) && term == Term)
        {
            CommitIndex = n;
        }

        _removed = Role == RaftRole.Leader && !SelfVoter && _configIndex <= CommitIndex;
        if (Role == RaftRole.Leader && _configCommitRound == long.MaxValue && _configIndex <= CommitIndex)
        {
            _configCommitRound = _round;
        }
    }

    void BecomeFollower(long term, int leader, long now)
    {
        if (term != Term)
        {
            Term = term;
            _votedFor = 0;
            HardStateChanged = true;
            // Un snapshot a medias es de un lider y termino: con otro termino no se completara.
            _partial = null;
        }

        Role = RaftRole.Follower;
        Leader = leader;
        _removed = false;
        _leaderRound = 0;
        _leaseEnd = long.MinValue;
        _transferTarget = 0;
        ResetElectionDeadline(now);
    }

    void BecomePreCandidate(long now)
    {
        Role = RaftRole.PreCandidate;
        Leader = 0;
        ResetElectionDeadline(now);
        StartVoteRound();
        SendVoteRequests(RaftMessageType.PreVote, Term + 1);
    }

    // transferFrom: lider que ordeno la transferencia (TimeoutNow, 0 = eleccion normal) y round, la ronda de su TimeoutNow; viajan en los Vote.
    void BecomeCandidate(long now, long transferFrom = 0, long round = 0)
    {
        Term++;
        _partial = null;
        _votedFor = Id;
        HardStateChanged = true;
        Role = RaftRole.Candidate;
        Leader = 0;
        ResetElectionDeadline(now);
        _leaderRound = 0;
        StartVoteRound();
        SendVoteRequests(RaftMessageType.Vote, Term, transferFrom, round);
    }

    void BecomeLeader(long now)
    {
        Role = RaftRole.Leader;
        Leader = Id;
        _leaderContactUntil = long.MinValue;
        _leaseFromRound = _round;
        _leaseEnd = long.MinValue;
        _transferTarget = 0;
        _leaseAfterTransferRound = 0;
        Array.Clear(_peerRecovering);
        Array.Fill(_ackedRound, _round);
        Array.Fill(_next, Log.LastIndex + 1);
        Array.Clear(_match);
        Array.Clear(_matchFloor);
        Array.Clear(_fencedIncarnation);
        Array.Fill(_snapshotSentAt, long.MinValue);
        Array.Clear(_snapshotSending);
        Array.Clear(_snapshotAcked);
        // Todo lo que tenia al hacerse candidato es durable: sus Vote salieron tras el fsync de lo staged antes (barrera del host), y un
        // candidato no anade entries. Solo lo que anade como lider espera a LogDurable.
        _selfDurable = Log.LastIndex;
        Log.AppendLeader(new RaftEntry(Term, 0, RaftEntryKind.Noop, default));
        MaybeCommit();
        BroadcastHeartbeat(now);
    }

    void StartVoteRound()
    {
        Array.Clear(_votes);
        _votes[_self] = 1;
    }

    void SendVoteRequests(RaftMessageType type, long term, long transferFrom = 0, long round = 0)
    {
        for (int i = 0; i < _members.Length; i++)
        {
            if (i != _self && _voter[i])
            {
                Send(new RaftMessage
                {
                    Type = type, To = _members[i], Term = term, LogTerm = Log.LastTerm, Index = Log.LastIndex, TransferFrom = transferFrom, Round = round,
                });
            }
        }
    }

    void BroadcastHeartbeat(long now)
    {
        _round++;
        _unsentFrom = 0;

        // CheckQuorum por rondas: un lider pausado no emite rondas, asi que la pausa no lo depone; un tick grueso solo lo retrasa.
        if (!HasQuorumContact())
        {
            BecomeFollower(Term, 0, now);
            return;
        }

        // Un quitado que no responde (caido, o ya retirado) no recibe para siempre: pasadas 2 x _quorumRounds rondas (~2 ElectionTimeoutMinMs)
        // tras el commit de su salida se le deja. Su host descarta mensajes de la particion mas tiempo que eso (GrainUnit): no lo recrean.
        if (_retiring != 0 && _configCommitRound != long.MaxValue && _round - _configCommitRound > 2 * _quorumRounds)
        {
            _retiring = 0;
            SetMembers(_config);
        }

        // Todo envio de esta ronda (latido, Propose o reenvio tras una respuesta) sale en t0 o despues: confirmarla prueba
        // contacto posterior a t0.
        _roundSentAt[_round % _roundSentAt.Length] = (_round, now);
        _nextHeartbeat = now + _options.HeartbeatIntervalMs;
        RaftEntry[]? shared = null;
        long sharedNext = 0;
        for (int i = 0; i < _members.Length; i++)
        {
            if (i != _self)
            {
                SendAppend(i, now, ref shared, ref sharedNext);
            }
        }
    }

    // Append desde next del par (vacio si esta al dia, asi el latido reenvia lo perdido); Snapshot si next ya esta compactado, en
    // trozos de MaxAppendBytes, uno en vuelo: el siguiente sale al confirmarse el anterior, y uno sin respuesta se repite desde lo
    // confirmado en el primer latido que llegue tras HeartbeatIntervalMs (un trozo no pesa mas que un Append, que tambien se repite).
    // Commit lleva el CommitIndex completo: el seguidor solo compromete min(Commit, match) y el aprendiz lo usa para salir de Recovering.
    void SendAppend(int peer, long now)
    {
        RaftEntry[]? shared = null;
        long sharedNext = 0;
        SendAppend(peer, now, ref shared, ref sharedNext);
    }

    // shared/sharedNext: tramo ya cortado en esta vuelta (Replicate, latido) para reutilizarlo en el siguiente par con el mismo next.
    void SendAppend(int peer, long now, ref RaftEntry[]? shared, ref long sharedNext)
    {
        long next = _next[peer];
        int max = _options.MaxEntriesPerAppend;
        if (next < Log.FirstIndex)
        {
            long sentAt = _snapshotSentAt[peer];
            if (sentAt == long.MinValue || now - sentAt >= _options.HeartbeatIntervalMs)
            {
                // Sin nada confirmado se toma el snapshot mas reciente; con algo confirmado se sigue con el mismo hasta acabar.
                if (_snapshotSending[peer] is null || _snapshotAcked[peer] == 0)
                {
                    _snapshotSending[peer] = Log.Snapshot;
                    _snapshotAcked[peer] = 0;
                }

                RaftSnapshot snapshot = _snapshotSending[peer]!;
                int offset = (int)_snapshotAcked[peer];
                int length = Math.Min(_options.MaxAppendBytes, snapshot.Data.Length - offset);
                _snapshotSentAt[peer] = now;
                _snapshotInFlightEnd[peer] = offset + length;
                Send(new RaftMessage
                {
                    Type = RaftMessageType.Snapshot,
                    To = _members[peer],
                    Term = Term,
                    Snapshot = length == snapshot.Data.Length ? snapshot : new RaftSnapshot(snapshot.LastIndex, snapshot.LastTerm, snapshot.Data.Slice(offset, length)),
                    Offset = offset,
                    Size = snapshot.Data.Length,
                    Commit = CommitIndex,
                    Round = _round,
                    Incarnation = _fencedIncarnation[peer],
                });

                // El primer trozo, o el siguiente tras un ack, va solo. Uno repetido por falta de respuesta lleva ademas el latido vacio:
                // si el par ya lo instalo y solo se perdio su respuesta, ese latido lo descubre (si no, el trozo se repetiria siempre).
                if (sentAt == long.MinValue)
                {
                    return;
                }
            }

            // Snapshot en vuelo: latido vacio con la ronda, para que el ack del par cuente en CheckQuorum y en el lease. Su prev
            // es la base del snapshot (!= next - 1): un rechazo se ignora sin tocar next/match ni reenviar; un exito prueba que
            // el par ya tiene la base y avanza next sin esperar al snapshot.
            next = Log.FirstIndex;
            max = 0;
        }

        Log.TryTerm(next - 1, out long prevTerm);
        RaftMessage append = NewMessage();
        // Pares al dia piden el mismo tramo en la misma vuelta: un solo array para todos (nadie modifica Entries). Con pool cada mensaje
        // lleva su propio array (vuelve al pool con su mensaje), copiado del tramo ya cortado.
        if (shared is not null && sharedNext == next && max == _options.MaxEntriesPerAppend)
        {
            if (MessagePool is null)
            {
                append.Entries = shared;
            }
            else
            {
                shared.CopyTo(append.OwnEntries(shared.Length), 0);
            }
        }
        else
        {
            _slice.Clear();
            Log.Slice(next, max, _slice, _options.MaxAppendBytes);
            RaftEntry[] entries;
            if (MessagePool is null)
            {
                entries = _slice.Count == 0 ? Array.Empty<RaftEntry>() : _slice.ToArray();
                append.Entries = entries;
            }
            else
            {
                entries = append.OwnEntries(_slice.Count);
                _slice.CopyTo(entries);
            }

            if (max == _options.MaxEntriesPerAppend)
            {
                shared = entries;
                sharedNext = next;
            }
        }

        append.Type = RaftMessageType.Append;
        append.To = _members[peer];
        append.Term = Term;
        append.LogTerm = prevTerm;
        append.Index = next - 1;
        append.Commit = CommitIndex;
        append.Round = _round;
        append.Incarnation = _fencedIncarnation[peer];
        append.Leased = HasLease(now);
        Send(append);
    }

    // CheckQuorum: el lider (que cuenta como uno) necesita una mayoria que haya confirmado alguna de las ultimas rondas, las
    // enviadas dentro de ElectionTimeoutMinMs antes de la ronda nueva.
    bool HasQuorumContact()
    {
        int heard = SelfVoter ? 1 : 0;
        for (int i = 0; i < _members.Length; i++)
        {
            if (i != _self && _voter[i] && _ackedRound[i] > _round - _quorumRounds)
            {
                heard++;
            }
        }

        return heard >= _quorum;
    }

    // Lease desde el t0 de la mayor ronda confirmada por mayoria (el lider cuenta con la actual), nunca desde la llegada de la
    // respuesta. Cuentan tambien los acks de pares en Recovering: el contacto les fija la stickiness y ademas no votan.
    void ExtendLease()
    {
        // Transfiriendo, el lease ya se solto (spec 6.8): los votos de la campana del destino saltan la stickiness.
        if (_transferTarget != 0)
        {
            return;
        }

        int count = 0;
        for (int i = 0; i < _members.Length; i++)
        {
            if (_voter[i])
            {
                _sorted[count++] = i == _self ? _round : _ackedRound[i];
            }
        }

        Array.Sort(_sorted, 0, count);
        long round = _sorted[count - _quorum];
        var sent = _roundSentAt[round % _roundSentAt.Length];
        if (round > _leaseFromRound && round > _leaseAfterTransferRound && sent.Round == round)
        {
            _leaseEnd = Math.Max(_leaseEnd, (long)Math.Floor(sent.SentAt + _leaseSpan));
        }
    }

    bool InLease(long now) => Role == RaftRole.Leader || now < _leaderContactUntil;

    // El lease y los plazos suponen un reloj monotono por nodo.
    [System.Diagnostics.Conditional("DEBUG")]
    void AssertMonotonic(long now)
    {
        System.Diagnostics.Debug.Assert(now >= _lastNow, "RaftNode clock went backwards.");
        _lastNow = now;
    }

    void ResetElectionDeadline(long now) =>
        _electionDeadline = now + _random.Next(_options.ElectionTimeoutMinMs, _options.ElectionTimeoutMaxMs);

    int IndexOf(int id)
    {
        for (int i = 0; i < _members.Length; i++)
        {
            if (_members[i] == id)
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


