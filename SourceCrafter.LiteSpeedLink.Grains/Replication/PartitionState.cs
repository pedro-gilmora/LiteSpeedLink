using System.Buffers;
using System.Runtime.InteropServices;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Estado comprometido de una particion: estado por clave y dedup por (cliente, clave). Lo aplican lider y seguidores en orden de log.
// No es thread-safe.
public sealed class PartitionState<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    // 2: DroppedThrough por registro (tope de resultados guardados). 3: ademas las ventanas de eventos (spec 6.9); sin eventos se sigue
    // escribiendo 2, con los mismos bytes.
    const byte FormatTag = 2;
    const byte FormatWithEvents = 3;

    readonly long _retentionMs;
    readonly long _sweepIntervalMs;
    readonly int _maxOutcomes;
    readonly int _eventWindow;
    readonly Dictionary<TKey, ReadOnlyMemory<byte>> _states = new();
    readonly Dictionary<(ulong ClientId, TKey Key), DedupRecord> _dedup = new();
    readonly Dictionary<TKey, EventWindow> _events = new();

    // Unidades Log (spec 6.1): llamadas aplicadas aun sin reaplicar, por clave; se materializan al pedir el estado o antes de un snapshot.
    readonly Dictionary<TKey, List<LoggedCall>> _pending = new();

    // Listas ya materializadas, para la siguiente ronda: una clave caliente no vuelve a crecer su lista tras cada snapshot.
    // ponytail: tope fijo de listas y de capacidad; si hay muchas claves calientes por particion, las demas se reasignan.
    readonly Stack<List<LoggedCall>> _spare = new();
    const int MaxSpareLists = 64, MaxSpareCapacity = 4096;

    /// <summary>Reaplicador de las llamadas de una unidad Log (su tabla de operaciones compilada). Sin el, un entry Log no se puede leer.</summary>
    public LogReplayer<TKey>? Replayer { get; set; }

    // Tiempo de entrada del ultimo barrido de expiracion; el siguiente toca cuando el log avanza otro intervalo.
    long _lastSweep;

    public PartitionState(PartitionOptions options)
    {
        _retentionMs = options.DedupRetentionMs;
        _sweepIntervalMs = options.DedupRetentionMs / 4;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxStoredOutcomes, 1);
        _maxOutcomes = options.MaxStoredOutcomes;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.EventWindow, 1);
        _eventWindow = options.EventWindow;
    }

    public int KeyCount => _pending.Count == 0 ? _states.Count : _states.Count + _pending.Keys.Count(k => !_states.ContainsKey(k));

    public int DedupCount => _dedup.Count;

    // Marca de tiempo maxima de las entradas aplicadas; el lider la usa para rebasar sus sellos.
    public long LastTimestamp { get; private set; }

    // Lanzar desde Apply es fatal para el nodo: el estado puede quedar aplicado a medias. Term e index son los del entry del log: la
    // posicion de sus eventos.
    public void Apply(in KeyEntry<TKey> entry, long term = 0, long index = 0)
    {
        // Copias propias de lo que se guarda (estado, resultados, eventos): los bytes del entry viven en bloques del log que se liberan al
        // compactar, y apuntar a ellos retendria el bloque entero mientras la clave no cambie (RaftDataArena).
        if (entry.HasState) _states[entry.Key] = entry.State.ToArray();
        if (entry.Timestamp > LastTimestamp) LastTimestamp = entry.Timestamp;
        if (entry.Log)
        {
            ref List<LoggedCall>? pending = ref CollectionsMarshal.GetValueRefOrAddDefault(_pending, entry.Key, out _);
            pending ??= _spare.Count > 0 ? _spare.Pop() : new List<LoggedCall>();
            foreach (CallRecord call in entry.Calls.Span) pending.Add(new LoggedCall(call.ClientId, call.Seq, call.Op, call.Clock, call.Args, call.Failed));
        }

        ReadOnlySpan<ReadOnlyMemory<byte>> events = entry.Events.Span;
        if (!events.IsEmpty)
        {
            ref EventWindow? window = ref CollectionsMarshal.GetValueRefOrAddDefault(_events, entry.Key, out _);
            window ??= new EventWindow();
            for (int i = 0; i < events.Length; i++) window.Add(new StreamEvent(new GrainPosition(term, index, i), events[i].ToArray()), _eventWindow);
        }

        foreach (CallRecord call in entry.Calls.Span)
        {
            var id = (call.ClientId, entry.Key);
            _dedup.TryGetValue(id, out DedupRecord? rec);
            if (rec is null)
            {
                // Par desconocido (cliente nuevo o expirado): el ack prueba que <= ack ya se aplico, asi que el seq debe ir por encima; puede saltar.
                if (call.Seq <= call.ClientAck)
                    throw new InvalidOperationException($"Seq {call.Seq} no supera el ack {call.ClientAck} del cliente {call.ClientId} sin registro.");
                rec = new DedupRecord();
                _dedup.Add(id, rec);

                // Recreado por encima del ack (el registro expiro): de (ClientAck, Seq) ya no se sabe el desenlace, asi que su repeticion
                // responde Expired (OutcomeDropped) y nunca un Ok que callaria un fallo.
                if (call.Seq - 1 > call.ClientAck) rec.DroppedThrough = call.Seq - 1;
            }
            else if (call.Seq != Math.Max(rec.Applied, call.ClientAck) + 1)
            {
                // Tras una expiracion el registro puede renacer por debajo del ack del cliente, que prueba que <= ack ya se aplico.
                throw new InvalidOperationException($"Seq {call.Seq} fuera de orden para el cliente {call.ClientId}; el ultimo aplicado es {rec.Applied}.");
            }
            rec.Applied = call.Seq;
            rec.LastTouched = entry.Timestamp;
            if (call.Durable || call.Failed) rec.Outcomes.Add((call.Seq, call.Failed, call.Result.ToArray()));

            // Los resultados se guardan en orden de seq: el ack retira un prefijo.
            int drop = 0;
            while (drop < rec.Outcomes.Count && rec.Outcomes[drop].Seq <= call.ClientAck) drop++;
            if (drop > 0) rec.Outcomes.RemoveRange(0, drop);

            // Cliente que no hace ack: pasado el tope se tira el mas viejo; su repeticion responde Expired (spec §8).
            if (rec.Outcomes.Count > _maxOutcomes)
            {
                int excess = rec.Outcomes.Count - _maxOutcomes;
                rec.DroppedThrough = Math.Max(rec.DroppedThrough, rec.Outcomes[excess - 1].Seq);
                rec.Outcomes.RemoveRange(0, excess);
            }
        }

        // ponytail: O(n) por barrido, cada DedupRetentionMs/4; cola por tiempo si pesa
        if (entry.Timestamp - _lastSweep >= _sweepIntervalMs)
        {
            long cutoff = entry.Timestamp - _retentionMs;
            // Quitar durante la enumeracion es valido en Dictionary desde .NET Core 3.0.
            foreach (var kv in _dedup)
                if (kv.Value.LastTouched < cutoff) _dedup.Remove(kv.Key);
            _lastSweep = entry.Timestamp;
        }
    }

    public long Watermark(ulong clientId, TKey key) => TryGetWatermark(clientId, key, out long applied) ? applied : 0;

    public bool TryGetWatermark(ulong clientId, TKey key, out long applied)
    {
        if (_dedup.TryGetValue((clientId, key), out DedupRecord? rec))
        {
            applied = rec.Applied;
            return true;
        }
        applied = 0;
        return false;
    }

    public bool TryGetOutcome(ulong clientId, TKey key, long seq, out bool failed, out ReadOnlyMemory<byte> result)
    {
        failed = false;
        result = default;
        if (!_dedup.TryGetValue((clientId, key), out DedupRecord? rec)) return false;

        foreach (var outcome in rec.Outcomes)
        {
            if (outcome.Seq != seq) continue;
            failed = outcome.Failed;
            result = outcome.Result;
            return true;
        }
        return false;
    }

    public bool TryGetState(TKey key, out ReadOnlyMemory<byte> state)
    {
        if (_pending.Count > 0 && _pending.Remove(key, out List<LoggedCall>? calls)) Materialize(key, calls);
        return _states.TryGetValue(key, out state);
    }

    void Materialize(TKey key, List<LoggedCall> calls)
    {
        LogReplayer<TKey> replay = Replayer ?? throw new InvalidOperationException("Log entries applied without a replayer for the unit.");
        bool found = _states.TryGetValue(key, out ReadOnlyMemory<byte> state);
        _states[key] = replay(key, state, found, CollectionsMarshal.AsSpan(calls));
        calls.Clear();
        if (_spare.Count < MaxSpareLists && calls.Capacity <= MaxSpareCapacity) _spare.Push(calls);
    }

    // ponytail: materializar todo antes de un snapshot ejecuta en el hilo del llamador los handlers pendientes de todas las claves. Techo:
    // muchas claves Log con muchas llamadas por snapshot; mejora: reaplicar en la serializacion fuera de hilo (Capture).
    void MaterializeAll()
    {
        if (_pending.Count == 0) return;
        foreach (var (key, calls) in _pending) Materialize(key, calls);
        _pending.Clear();
    }

    /// <summary>
    /// Eventos comprometidos de la clave posteriores a (<paramref name="index"/>, <paramref name="ordinal"/>), en orden, a
    /// <paramref name="into"/>. False si la ventana ya tiro alguno de ellos (el suscriptor perdio eventos: Lost, nunca un hueco callado).
    /// </summary>
    public bool EventsAfter(TKey key, long index, int ordinal, List<StreamEvent> into, int maxEvents = int.MaxValue, GrainPosition? start = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEvents);
        if (!_events.TryGetValue(key, out EventWindow? window)) return true;
        if (window.HasDropped && Compare(window.DroppedThrough, index, ordinal) > 0 && IsAfterStart(window.DroppedThrough, start)) return false;

        for (int i = 0; i < window.Count; i++)
            if (Compare(window[i].Position, index, ordinal) > 0 && IsAfterStart(window[i].Position, start))
            {
                into.Add(window[i]);
                if (--maxEvents == 0) break;
            }
        return true;
    }

    /// <summary>Termino del entry <paramref name="index"/> si la ventana de la clave guarda un evento suyo (para decidir un Rewind sin log).</summary>
    public bool TryGetEventTerm(TKey key, long index, out long term)
    {
        if (_events.TryGetValue(key, out EventWindow? window))
        {
            if (window.HasDropped && window.DroppedThrough.Index == index)
            {
                term = window.DroppedThrough.Term;
                return true;
            }
            for (int i = 0; i < window.Count; i++)
                if (window[i].Position.Index == index)
                {
                    term = window[i].Position.Term;
                    return true;
                }
        }

        term = 0;
        return false;
    }

    // Orden de posiciones dentro de un log: indice y ordinal (el termino no ordena).
    static int Compare(GrainPosition p, long index, int ordinal) => p.Index != index ? p.Index.CompareTo(index) : p.Ordinal.CompareTo(ordinal);

    // Un nuevo lider puede reemplazar el sufijo con indices menores al inicio, pero solo con entradas de un termino posterior.
    internal static bool IsAfterStart(GrainPosition position, GrainPosition? start) =>
        start is not { } frontier || position.Term > frontier.Term || (position.Term == frontier.Term && position.Index > frontier.Index);

    /// <summary>
    /// Punto de un Rewind: ultimo evento comprometido no posterior a (<paramref name="maxIndex"/>, <paramref name="maxOrdinal"/>).
    /// Sin ninguno, el principio si la ventana no tiro eventos necesarios; false si se perdieron eventos que habria que reponer.
    /// </summary>
    public bool TryRewindPoint(TKey key, long maxIndex, out GrainPosition point, GrainPosition? start = null, int maxOrdinal = int.MaxValue)
    {
        point = default;
        if (!_events.TryGetValue(key, out EventWindow? window)) return true;
        for (int i = window.Count - 1; i >= 0; i--)
            if (Compare(window[i].Position, maxIndex, maxOrdinal) <= 0)
            {
                point = window[i].Position;
                return true;
            }

        if (!window.HasDropped) return true;
        point = window.DroppedThrough;
        if (Compare(point, maxIndex, maxOrdinal) > 0 && !IsAfterStart(point, start))
        {
            point = default;
            return true;
        }
        return Compare(point, maxIndex, maxOrdinal) <= 0;
    }

    /// <summary>
    /// El resultado guardado de <paramref name="seq"/> pudo tirarse por <see cref="PartitionOptions.MaxStoredOutcomes"/>: su repeticion
    /// sin resultado responde Expired (aunque fuera un input con Ok, que no guardaba nada; no se distinguen).
    /// </summary>
    public bool OutcomeDropped(ulong clientId, TKey key, long seq) =>
        _dedup.TryGetValue((clientId, key), out DedupRecord? rec) && seq <= rec.DroppedThrough;

    // En linea (sin capturar): el formato lo repite PartitionSnapshotView.Write para la serializacion fuera de hilo; una prueba los
    // compara byte a byte.
    public void WriteSnapshot(IBufferWriter<byte> writer)
    {
        MaterializeAll();
        Varint.WriteByte(writer, _events.Count == 0 ? FormatTag : FormatWithEvents);
        Varint.Write(writer, (ulong)_lastSweep);
        Varint.Write(writer, (ulong)LastTimestamp);

        Varint.Write(writer, (ulong)_states.Count);
        foreach (var (key, state) in _states)
        {
            TCodec.Write(writer, key);
            Varint.WriteBytes(writer, state.Span);
        }

        Varint.Write(writer, (ulong)_dedup.Count);
        foreach (var (id, rec) in _dedup)
        {
            Varint.WriteFixed64(writer, id.ClientId);
            TCodec.Write(writer, id.Key);
            Varint.Write(writer, (ulong)rec.Applied);
            Varint.Write(writer, (ulong)rec.LastTouched);
            Varint.Write(writer, (ulong)rec.DroppedThrough);
            Varint.Write(writer, (ulong)rec.Outcomes.Count);
            foreach (var outcome in rec.Outcomes)
            {
                Varint.Write(writer, (ulong)outcome.Seq);
                Varint.WriteByte(writer, outcome.Failed ? (byte)1 : (byte)0);
                Varint.WriteBytes(writer, outcome.Result.Span);
            }
        }

        if (_events.Count == 0) return;
        Varint.Write(writer, (ulong)_events.Count);
        foreach (var (key, window) in _events) WriteWindow(writer, key, window);
    }

    // [clave][0 | 1 termino indice ordinal de lo tirado][n]{[termino][indice][ordinal][bytes]}
    internal static void WriteWindow(IBufferWriter<byte> writer, TKey key, EventWindow window)
    {
        TCodec.Write(writer, key);
        Varint.WriteByte(writer, window.HasDropped ? (byte)1 : (byte)0);
        if (window.HasDropped) WritePosition(writer, window.DroppedThrough);
        Varint.Write(writer, (ulong)window.Count);
        for (int i = 0; i < window.Count; i++)
        {
            WritePosition(writer, window[i].Position);
            Varint.WriteBytes(writer, window[i].Data.Span);
        }
    }

    static void WritePosition(IBufferWriter<byte> writer, GrainPosition p)
    {
        Varint.Write(writer, (ulong)p.Term);
        Varint.Write(writer, (ulong)p.Index);
        Varint.Write(writer, (ulong)p.Ordinal);
    }

    static GrainPosition ReadPosition(ref ReadOnlySpan<byte> source)
    {
        long term = (long)Varint.Read(ref source);
        long index = (long)Varint.Read(ref source);
        ulong ordinal = Varint.Read(ref source);
        if (term < 0 || index < 0 || ordinal > int.MaxValue) throw new InvalidDataException("Posicion de evento invalida.");
        return new GrainPosition(term, index, (int)ordinal);
    }

    /// <summary>
    /// Copia de referencias del estado en este punto (O(claves + registros de dedup + eventos), sin copiar bytes: los estados y resultados son
    /// memoria inmutable que viene del log). Se puede serializar en otro hilo mientras esta particion sigue aplicando.
    /// </summary>
    public PartitionSnapshotView<TKey, TCodec> Capture()
    {
        MaterializeAll();
        var states = new KeyValuePair<TKey, ReadOnlyMemory<byte>>[_states.Count];
        int i = 0;
        foreach (var entry in _states) states[i++] = entry;

        var dedup = new PartitionSnapshotView<TKey, TCodec>.Dedup[_dedup.Count];
        i = 0;
        foreach (var (id, rec) in _dedup)
            dedup[i++] = new(id.ClientId, id.Key, rec.Applied, rec.LastTouched, rec.DroppedThrough, [.. rec.Outcomes]);

        var windows = new KeyValuePair<TKey, EventWindow>[_events.Count];
        i = 0;
        foreach (var (key, window) in _events) windows[i++] = new(key, window.Clone());

        return new PartitionSnapshotView<TKey, TCodec>(_lastSweep, LastTimestamp, states, dedup, windows);
    }

    internal const byte SnapshotFormat = FormatTag;

    internal const byte SnapshotFormatWithEvents = FormatWithEvents;

    public static PartitionState<TKey, TCodec> ReadSnapshot(ReadOnlyMemory<byte> data, PartitionOptions options)
    {
        var state = new PartitionState<TKey, TCodec>(options);
        ReadOnlySpan<byte> source = data.Span;
        byte format = Varint.ReadByte(ref source);
        if (format is not (FormatTag or FormatWithEvents)) throw new InvalidDataException("Formato de snapshot desconocido.");
        state._lastSweep = (long)Varint.Read(ref source);
        state.LastTimestamp = (long)Varint.Read(ref source);

        int stateCount = Varint.ReadCount(ref source);
        for (int i = 0; i < stateCount; i++)
        {
            TKey key = TCodec.Read(ref source);
            state._states[key] = Varint.ReadBytes(ref source).ToArray();
        }

        int dedupCount = Varint.ReadCount(ref source);
        for (int i = 0; i < dedupCount; i++)
        {
            ulong clientId = Varint.ReadFixed64(ref source);
            TKey key = TCodec.Read(ref source);
            var rec = new DedupRecord
            {
                Applied = (long)Varint.Read(ref source),
                LastTouched = (long)Varint.Read(ref source),
                DroppedThrough = (long)Varint.Read(ref source),
            };
            int outcomeCount = Varint.ReadCount(ref source);
            for (int j = 0; j < outcomeCount; j++)
            {
                long seq = (long)Varint.Read(ref source);
                byte failedByte = Varint.ReadByte(ref source);
                if (failedByte > 1) throw new InvalidDataException("Byte de fallo invalido en el snapshot.");
                bool failed = failedByte == 1;
                rec.Outcomes.Add((seq, failed, Varint.ReadBytes(ref source).ToArray()));
            }
            state._dedup[(clientId, key)] = rec;
        }

        int windowCount = format == FormatWithEvents ? Varint.ReadCount(ref source) : 0;
        for (int i = 0; i < windowCount; i++)
        {
            TKey key = TCodec.Read(ref source);
            byte droppedByte = Varint.ReadByte(ref source);
            if (droppedByte > 1) throw new InvalidDataException("Byte de eventos tirados invalido en el snapshot.");
            var window = new EventWindow();
            if (droppedByte == 1) window.Drop(ReadPosition(ref source));
            int eventCount = Varint.ReadCount(ref source);
            for (int j = 0; j < eventCount; j++)
            {
                GrainPosition position = ReadPosition(ref source);
                window.Add(new StreamEvent(position, Varint.ReadBytes(ref source).ToArray()), state._eventWindow);
            }

            state._events[key] = window;
        }

        if (!source.IsEmpty) throw new InvalidDataException("Bytes sobrantes tras el snapshot.");
        return state;
    }

    sealed class DedupRecord
    {
        public long Applied { get; set; }
        public long LastTouched { get; set; }

        // Mayor seq cuyo resultado se tiro por el tope (0 = ninguno).
        public long DroppedThrough { get; set; }
        public List<(long Seq, bool Failed, ReadOnlyMemory<byte> Result)> Outcomes { get; } = new();
    }
}

/// <summary>Evento comprometido de una clave en su posicion del log (spec 6.9).</summary>
public readonly record struct StreamEvent(GrainPosition Position, ReadOnlyMemory<byte> Data);

/// <summary>Llamada de una unidad Log tal como se grabo: lo que necesita su reaplicacion (spec 6.1, 6.11).</summary>
public readonly record struct LoggedCall(ulong ClientId, long Seq, int Op, long Clock, ReadOnlyMemory<byte> Args, bool Failed);

/// <summary>
/// Reaplica en orden <paramref name="calls"/> sobre el estado de <paramref name="key"/> (<paramref name="found"/> false: sin estado aun) y
/// devuelve el estado nuevo. Debe ser determinista: todas las replicas llegan asi al mismo estado.
/// </summary>
public delegate ReadOnlyMemory<byte> LogReplayer<TKey>(TKey key, ReadOnlyMemory<byte> state, bool found, ReadOnlySpan<LoggedCall> calls);

/// <summary>
/// Ultimos eventos comprometidos de una clave (como mucho <see cref="PartitionOptions.EventWindow"/>), en orden; recuerda la posicion del
/// ultimo tirado para negar una reanudacion anterior. Anillo propio: crece hasta el tope y luego sobrescribe el mas viejo.
/// </summary>
public sealed class EventWindow
{
    StreamEvent[] _ring = [];
    int _start;

    public int Count { get; private set; }

    public bool HasDropped { get; private set; }

    public GrainPosition DroppedThrough { get; private set; }

    public StreamEvent this[int i] => _ring[(_start + i) % _ring.Length];

    public void Add(StreamEvent e, int capacity)
    {
        if (Count == capacity)
        {
            Drop(this[0].Position);
            _ring[_start] = e;
            _start = (_start + 1) % _ring.Length;
            return;
        }

        if (Count == _ring.Length)
        {
            var grown = new StreamEvent[Math.Min(Math.Max(4, 2 * _ring.Length), capacity)];
            for (int i = 0; i < Count; i++) grown[i] = this[i];
            (_ring, _start) = (grown, 0);
        }

        _ring[(_start + Count) % _ring.Length] = e;
        Count++;
    }

    internal void Drop(GrainPosition position) => (HasDropped, DroppedThrough) = (true, position);

    internal EventWindow Clone()
    {
        var copy = new EventWindow { HasDropped = HasDropped, DroppedThrough = DroppedThrough, Count = Count, _ring = new StreamEvent[Count] };
        for (int i = 0; i < Count; i++) copy._ring[i] = this[i];
        return copy;
    }
}

/// <summary>
/// Estado de una particion capturado por <see cref="PartitionState{TKey, TCodec}.Capture"/>: inmutable, se serializa en cualquier hilo con el
/// mismo formato que lee <see cref="PartitionState{TKey, TCodec}.ReadSnapshot"/>.
/// </summary>
public sealed class PartitionSnapshotView<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    internal readonly record struct Dedup(ulong ClientId, TKey Key, long Applied, long LastTouched, long DroppedThrough,
        (long Seq, bool Failed, ReadOnlyMemory<byte> Result)[] Outcomes);

    readonly long _lastSweep;
    readonly long _lastTimestamp;
    readonly KeyValuePair<TKey, ReadOnlyMemory<byte>>[] _states;
    readonly Dedup[] _dedup;
    readonly KeyValuePair<TKey, EventWindow>[] _windows;

    internal PartitionSnapshotView(long lastSweep, long lastTimestamp, KeyValuePair<TKey, ReadOnlyMemory<byte>>[] states, Dedup[] dedup,
        KeyValuePair<TKey, EventWindow>[] windows)
        => (_lastSweep, _lastTimestamp, _states, _dedup, _windows) = (lastSweep, lastTimestamp, states, dedup, windows);

    public void Write(IBufferWriter<byte> writer)
    {
        Varint.WriteByte(writer, _windows.Length == 0 ? PartitionState<TKey, TCodec>.SnapshotFormat : PartitionState<TKey, TCodec>.SnapshotFormatWithEvents);
        Varint.Write(writer, (ulong)_lastSweep);
        Varint.Write(writer, (ulong)_lastTimestamp);

        Varint.Write(writer, (ulong)_states.Length);
        foreach (var (key, state) in _states)
        {
            TCodec.Write(writer, key);
            Varint.WriteBytes(writer, state.Span);
        }

        Varint.Write(writer, (ulong)_dedup.Length);
        foreach (Dedup rec in _dedup)
        {
            Varint.WriteFixed64(writer, rec.ClientId);
            TCodec.Write(writer, rec.Key);
            Varint.Write(writer, (ulong)rec.Applied);
            Varint.Write(writer, (ulong)rec.LastTouched);
            Varint.Write(writer, (ulong)rec.DroppedThrough);
            Varint.Write(writer, (ulong)rec.Outcomes.Length);
            foreach (var outcome in rec.Outcomes)
            {
                Varint.Write(writer, (ulong)outcome.Seq);
                Varint.WriteByte(writer, outcome.Failed ? (byte)1 : (byte)0);
                Varint.WriteBytes(writer, outcome.Result.Span);
            }
        }

        if (_windows.Length == 0) return;
        Varint.Write(writer, (ulong)_windows.Length);
        foreach (var (key, window) in _windows) PartitionState<TKey, TCodec>.WriteWindow(writer, key, window);
    }
}
