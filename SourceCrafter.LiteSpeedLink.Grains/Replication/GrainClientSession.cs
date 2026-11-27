namespace SourceCrafter.LiteSpeedLink.Replication;

/// <summary>
/// Sesion de un cliente: secuencias por clave, frontera de respuestas recibidas, watermark visto y buffer para repetir.
/// <para>
/// El buffer contiene exactamente los seqs (Dropped, Last], en orden, sin huecos. Un entry se repite cuando no esta recibido o
/// cuando su seq esta por encima del watermark; el servidor responde Duplicate con el resultado guardado para los cubiertos.
/// </para>
/// <para>
/// Contrato del llamador: no es thread-safe. La memoria de <c>payload</c> se usa sin copiar: no reutilizarla hasta que el
/// request salga del buffer. Tomar la replica antes del siguiente <see cref="Next"/> de la clave, o junto con el. Tras
/// Pending o Electing, esperar RetryAfterMs antes de atender <see cref="NeedsReplay"/>, que puede dar un true espurio.
/// </para>
/// </summary>
public sealed class GrainClientSession<TKey> where TKey : notnull, IEquatable<TKey>
{
    private sealed class KeyChannel
    {
        public long Last;
        public long Dropped;
        public long Received;
        public long Watermark;
        public bool FullReplay;
        public bool RetryMarks;
        public readonly List<Entry> Buffer = new();
    }

    private readonly record struct Entry(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload, bool Received, bool Retry);

    private readonly ulong _clientId;

    // ponytail: los canales por clave nunca se borran porque la continuidad de seq lo exige. Techo: un canal por clave usada
    // alguna vez. Mejora en P2c: acotar por las claves que el cliente usa de verdad, o derivar/persistir seq.
    private readonly Dictionary<TKey, KeyChannel> _channels = new();

    public GrainClientSession(ulong clientId)
    {
        _clientId = clientId;
    }

    public CallRequest<TKey> Next(TKey key, bool durable, ReadOnlyMemory<byte> payload)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel))
        {
            channel = new KeyChannel();
            _channels.Add(key, channel);
        }

        channel.Last++;
        var request = new CallRequest<TKey>(_clientId, key, channel.Last, AckOf(channel), durable);
        channel.Buffer.Add(new Entry(request, payload, false, false));
        return request;
    }

    // Un watermark nunca retrocede: un reply tardio con watermark menor no reabre lo ya cubierto.
    public void OnReply(TKey key, long seq, CallStatus status, long watermark)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return;

        channel.Watermark = Math.Max(channel.Watermark, watermark);
        switch (status)
        {
            case CallStatus.NotLeader:
            case CallStatus.Retry:
            case CallStatus.Electing:
                // Electing: el lider cambio o aun no esta listo; inputs ya respondidos pero sin commit pueden haberse perdido.
                channel.FullReplay = true;
                break;
            case CallStatus.Pending:
                if (IsBuffered(channel, seq))
                {
                    int index = Index(channel, seq);
                    if (!channel.Buffer[index].Received)
                    {
                        channel.Buffer[index] = channel.Buffer[index] with { Retry = true };
                        channel.RetryMarks = true;
                    }
                }
                break;
            case CallStatus.Ok:
            case CallStatus.Failed:
                if (IsBuffered(channel, seq))
                {
                    channel.Buffer[Index(channel, seq)] = channel.Buffer[Index(channel, seq)] with { Received = true, Retry = false };
                    while (channel.Received < channel.Last && channel.Buffer[(int)(channel.Received - channel.Dropped)].Received)
                        channel.Received++;
                }
                break;
        }

        // Solo se descarta lo recibido y cubierto por el watermark dentro del prefijo contiguo recibido.
        long limit = Math.Min(channel.Received, channel.Watermark);
        int count = (int)(limit - channel.Dropped);
        if (count > 0)
        {
            channel.Buffer.RemoveRange(0, count);
            channel.Dropped = limit;
        }
    }

    public bool NeedsReplay(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) && (channel.FullReplay || channel.RetryMarks);

    // Tras perder la conexion, todo lo no respondido puede haberse perdido: repetir en todas las claves.
    public void OnConnectionLost()
    {
        foreach (KeyChannel channel in _channels.Values) channel.FullReplay = true;
    }

    // Pide repetir todo lo bufferado de la clave (incluidos los recibidos no cubiertos) para que el servidor confirme su watermark.
    public void RequestConfirm(TKey key)
    {
        if (_channels.TryGetValue(key, out KeyChannel? channel)) channel.FullReplay = true;
    }

    // El host debe repetir estos entries dentro de DedupRetentionMs/4 de inactividad: el servidor responde Duplicate con el
    // watermark. Si no, la expiracion del dedup re-baselinea y re-aplica la cola de inputs.
    public bool HasUncovered(TKey key)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return false;

        for (int i = FirstUncovered(channel); i < channel.Buffer.Count; i++)
            if (channel.Buffer[i].Received) return true;
        return false;
    }

    // Añade a `into` los entries que hay que repetir, en orden de seq, con el ack actual: todos si hay repeticion completa,
    // si no solo los marcados por Pending. Un entry se repite si no esta recibido o su seq supera el watermark.
    public void TakeReplay(TKey key, List<(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload)> into)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return;

        long ack = AckOf(channel);
        for (int i = 0; i < channel.Buffer.Count; i++)
        {
            Entry entry = channel.Buffer[i];
            bool answerable = !entry.Received || entry.Request.Seq > channel.Watermark;
            if (answerable && (channel.FullReplay || entry.Retry))
                into.Add((entry.Request with { ClientAck = ack }, entry.Payload));
            if (entry.Retry) channel.Buffer[i] = entry with { Retry = false };
        }

        channel.FullReplay = false;
        channel.RetryMarks = false;
    }

    public int Buffered(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) ? channel.Buffer.Count : 0;

    // Ack nunca supera el prefijo recibido ni el watermark: todo request enviado o repetido cumple ack < seq.
    private static long AckOf(KeyChannel channel) => Math.Min(channel.Received, channel.Watermark);

    // Un seq fuera de (Dropped, Last] se ignora: ya se descarto (recibido y cubierto) o es un error del llamador.
    private static bool IsBuffered(KeyChannel channel, long seq) => seq > channel.Dropped && seq <= channel.Last;

    private static int Index(KeyChannel channel, long seq) => (int)(seq - channel.Dropped - 1);

    // Primer indice del buffer con seq > watermark. Un watermark por encima de lo asignado es un error del servidor: todo cubierto.
    private static int FirstUncovered(KeyChannel channel) =>
        (int)Math.Min(Math.Max(0, channel.Watermark - channel.Dropped), channel.Buffer.Count);
}
