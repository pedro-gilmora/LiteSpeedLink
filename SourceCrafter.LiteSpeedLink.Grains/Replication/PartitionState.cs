using System.Buffers;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Estado comprometido de una particion: estado por clave y dedup por (cliente, clave). Lo aplican lider y seguidores en orden de log.
// No es thread-safe.
public sealed class PartitionState<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    // 2: DroppedThrough por registro (tope de resultados guardados).
    const byte FormatTag = 2;

    readonly long _retentionMs;
    readonly long _sweepIntervalMs;
    readonly int _maxOutcomes;
    readonly Dictionary<TKey, ReadOnlyMemory<byte>> _states = new();
    readonly Dictionary<(ulong ClientId, TKey Key), DedupRecord> _dedup = new();

    // Tiempo de entrada del ultimo barrido de expiracion; el siguiente toca cuando el log avanza otro intervalo.
    long _lastSweep;

    public PartitionState(PartitionOptions options)
    {
        _retentionMs = options.DedupRetentionMs;
        _sweepIntervalMs = options.DedupRetentionMs / 4;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxStoredOutcomes, 1);
        _maxOutcomes = options.MaxStoredOutcomes;
    }

    public int KeyCount => _states.Count;

    public int DedupCount => _dedup.Count;

    // Marca de tiempo maxima de las entradas aplicadas; el lider la usa para rebasar sus sellos.
    public long LastTimestamp { get; private set; }

    // Lanzar desde Apply es fatal para el nodo: el estado puede quedar aplicado a medias.
    public void Apply(in KeyEntry<TKey> entry)
    {
        if (entry.HasState) _states[entry.Key] = entry.State;
        if (entry.Timestamp > LastTimestamp) LastTimestamp = entry.Timestamp;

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
            if (call.Durable || call.Failed) rec.Outcomes.Add((call.Seq, call.Failed, call.Result));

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

    public bool TryGetState(TKey key, out ReadOnlyMemory<byte> state) => _states.TryGetValue(key, out state);

    /// <summary>
    /// El resultado guardado de <paramref name="seq"/> pudo tirarse por <see cref="PartitionOptions.MaxStoredOutcomes"/>: su repeticion
    /// sin resultado responde Expired (aunque fuera un input con Ok, que no guardaba nada; no se distinguen).
    /// </summary>
    public bool OutcomeDropped(ulong clientId, TKey key, long seq) =>
        _dedup.TryGetValue((clientId, key), out DedupRecord? rec) && seq <= rec.DroppedThrough;

    public void WriteSnapshot(IBufferWriter<byte> writer)
    {
        Varint.WriteByte(writer, FormatTag);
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
    }

    public static PartitionState<TKey, TCodec> ReadSnapshot(ReadOnlyMemory<byte> data, PartitionOptions options)
    {
        var state = new PartitionState<TKey, TCodec>(options);
        ReadOnlySpan<byte> source = data.Span;
        if (Varint.ReadByte(ref source) != FormatTag) throw new InvalidDataException("Formato de snapshot desconocido.");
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
