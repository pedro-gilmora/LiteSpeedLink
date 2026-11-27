namespace SourceCrafter.LiteSpeedLink.Replication;

// Estado de un cliente por clave: secuencias, watermark visto, frontera recibida y buffer de requests no cubiertos.
// El buffer contiene exactamente los seqs (Dropped, Last], en orden, sin huecos.
public sealed class GrainClientSession<TKey> where TKey : notnull, IEquatable<TKey>
{
    private sealed class KeyChannel
    {
        public long Last;
        public long Dropped;
        public long Received;
        public long Watermark;
        public bool Replay;
        public readonly List<Entry> Buffer = new();
    }

    private readonly record struct Entry(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload, bool Received);

    private readonly ulong _clientId;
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
        channel.Buffer.Add(new Entry(request, payload, false));
        return request;
    }

    public void OnReply(TKey key, long seq, CallStatus status, long watermark)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return;

        channel.Watermark = Math.Max(channel.Watermark, watermark);
        if (status is CallStatus.Ok or CallStatus.Failed)
        {
            // Solo los seqs aún bufferados pueden marcarse; los ya descartados ya estaban dentro del prefijo recibido.
            if (seq > channel.Dropped && seq <= channel.Last)
            {
                int index = (int)(seq - channel.Dropped - 1);
                channel.Buffer[index] = channel.Buffer[index] with { Received = true };
                while (channel.Received < channel.Last && channel.Buffer[(int)(channel.Received - channel.Dropped)].Received)
                    channel.Received++;
            }
        }
        else
        {
            channel.Replay = true;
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

    public bool NeedsReplay(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) && channel.Replay;

    // Añade a `into` los requests bufferados no cubiertos por el watermark, en orden de seq, con el ack actual.
    public void TakeReplay(TKey key, List<(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload)> into)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return;

        channel.Replay = false;
        long ack = AckOf(channel);
        // Un watermark por encima de lo asignado es un error del servidor; se trata como "todo cubierto".
        int start = (int)Math.Min(Math.Max(0, channel.Watermark - channel.Dropped), channel.Buffer.Count);
        for (int i = start; i < channel.Buffer.Count; i++)
        {
            Entry entry = channel.Buffer[i];
            into.Add((entry.Request with { ClientAck = ack }, entry.Payload));
        }
    }

    public int Buffered(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) ? channel.Buffer.Count : 0;

    // Ack nunca supera el prefijo recibido ni el watermark: todo request enviado o repetido cumple ack < seq.
    private static long AckOf(KeyChannel channel) => Math.Min(channel.Received, channel.Watermark);
}
