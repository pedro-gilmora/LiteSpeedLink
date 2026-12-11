using System.Runtime.InteropServices;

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
        // Entries desde Head (ListHead): descartar el prefijo cubierto es O(1) por respuesta.
        public readonly List<Entry> Buffer = new();
        public int Head;
    }

    private readonly record struct Entry(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload, bool Received, bool Retry);

    private readonly ulong _clientId;

    private readonly Dictionary<TKey, KeyChannel> _channels = new();

    // Canales compactados (TryCompact): solo el ultimo seq, que tambien es su ack y su watermark. La continuidad de seq lo exige:
    // volver a empezar en 1 podria dar con un resultado guardado del par. Con el conjunto lleno, la clave que se compacta no se guarda
    // y su ultimo seq sube _floor: una clave que no esta en ningun mapa (nueva u olvidada) empieza en _floor, con ack = _floor (el
    // servidor admite seq = max(aplicado, ack) + 1: el ack cubre los seqs que nunca emitio). Las claves activas no pagan nada; solo
    // las olvidadas (y las nuevas tras un olvido) llevan un seq mayor.
    private readonly Dictionary<TKey, long> _idle = new();
    private readonly int _maxIdleKeys;
    // Mayor ultimo seq de las claves olvidadas.
    private long _floor;

    public GrainClientSession(ulong clientId, int maxIdleKeys = 65_536)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxIdleKeys);
        _clientId = clientId;
        _maxIdleKeys = maxIdleKeys;
    }

    public CallRequest<TKey> Next(TKey key, bool durable, ReadOnlyMemory<byte> payload)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel))
        {
            channel = new KeyChannel();
            long last = _idle.Remove(key, out long idle) ? idle : _floor;
            channel.Last = channel.Dropped = channel.Received = channel.Watermark = last;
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
            case CallStatus.Expired:
                if (IsBuffered(channel, seq))
                {
                    channel.Buffer[Index(channel, seq)] = channel.Buffer[Index(channel, seq)] with { Received = true, Retry = false };
                    while (channel.Received < channel.Last && channel.Buffer[Index(channel, channel.Received + 1)].Received)
                        channel.Received++;
                }
                break;
        }

        // Solo se descarta lo recibido y cubierto por el watermark dentro del prefijo contiguo recibido.
        long limit = Math.Min(channel.Received, channel.Watermark);
        int count = (int)(limit - channel.Dropped);
        if (count > 0)
        {
            ListHead.Drop(channel.Buffer, ref channel.Head, count);
            channel.Dropped = limit;
        }
    }

    public bool NeedsReplay(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) && (channel.FullReplay || channel.RetryMarks);

    // Tras perder la conexion, todo lo no respondido puede haberse perdido: repetir en todas las claves.
    public void OnConnectionLost()
    {
        foreach (KeyChannel channel in _channels.Values) channel.FullReplay = true;
    }

    // Pide repetir todo lo bufferado de la clave (sin respuesta o recibido sin cubrir) para que el servidor lo confirme.
    public void RequestConfirm(TKey key)
    {
        if (_channels.TryGetValue(key, out KeyChannel? channel)) channel.FullReplay = true;
    }

    // Hay entries sin confirmar: sin respuesta propia, o recibidos por encima del watermark. El host debe repetirlos
    // (RequestConfirm) dentro de DedupRetentionMs/4 de inactividad de la clave: el servidor responde Duplicate con el resultado
    // guardado y el watermark. Si no, la expiracion del dedup re-baselinea por el ack y re-aplica esos seqs.
    // Equivale a un buffer no vacio: tras cada OnReply se descarta el prefijo recibido y cubierto, asi que el primer entry nunca
    // esta recibido y cubierto a la vez, y Next solo anade entries sin respuesta.
    public bool HasUnconfirmed(TKey key) => Buffered(key) > 0;

    // Añade a `into` los entries que hay que repetir, en orden de seq, con el ack actual: todos si hay repeticion completa,
    // si no solo los marcados por Pending. Un entry se repite si no esta recibido o su seq supera el watermark.
    public void TakeReplay(TKey key, List<(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload)> into)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel)) return;

        long ack = AckOf(channel);
        for (int i = channel.Head; i < channel.Buffer.Count; i++)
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

    public int Buffered(TKey key) => _channels.TryGetValue(key, out KeyChannel? channel) ? channel.Buffer.Count - channel.Head : 0;

    /// <summary>
    /// Compacta el canal de una clave sin nada bufferado (todo recibido y cubierto por el watermark) en un registro magro con su
    /// ultimo seq; el siguiente <see cref="Next"/> lo recrea y sigue la secuencia (con maxIdleKeys claves ya compactadas, la olvida: el
    /// siguiente Next sigue por encima del suelo de la sesion). Con entries en el buffer no hace nada.
    /// </summary>
    public bool TryCompact(TKey key)
    {
        if (!_channels.TryGetValue(key, out KeyChannel? channel) || channel.Buffer.Count > 0) return false;

        // Buffer vacio: Dropped == Last y Dropped = min(Received, Watermark), asi que los tres valen Last.
        _channels.Remove(key);
        // ponytail: con el conjunto lleno se olvida la clave que se compacta (O(1); un Dictionary no da otra victima barata: quitar la
        // primera y anadir reusa su hueco, y la siguiente victima seria la recien anadida). Techo: las primeras maxIdleKeys claves
        // inactivas se quedan hasta que vuelven; mejora, si las olvidadas recientes pesan: orden de llegada (LRU) aparte.
        if (_idle.Count < _maxIdleKeys) _idle[key] = channel.Last;
        else _floor = Math.Max(_floor, channel.Last);
        return true;
    }

    /// <summary>Diagnostico: canales completos (los compactados no cuentan).</summary>
    public int Channels => _channels.Count;

    /// <summary>Diagnostico: claves compactadas que recuerdan su ultimo seq (como mucho maxIdleKeys).</summary>
    public int IdleKeys => _idle.Count;

    // Ack nunca supera el prefijo recibido ni el watermark: todo request enviado o repetido cumple ack < seq.
    private static long AckOf(KeyChannel channel) => Math.Min(channel.Received, channel.Watermark);

    // Un seq fuera de (Dropped, Last] se ignora: ya se descarto (recibido y cubierto) o es un error del llamador.
    private static bool IsBuffered(KeyChannel channel, long seq) => seq > channel.Dropped && seq <= channel.Last;

    private static int Index(KeyChannel channel, long seq) => channel.Head + (int)(seq - channel.Dropped - 1);
}

// Cola sobre una List<T> con indice de cabeza: soltar la cabeza es O(1) amortizado. Los huecos pasan a default (no retienen payloads),
// la lista se limpia al vaciarse (Count == 0 sigue significando vacia) y el prefijo consumido se compacta al pasar de la mitad.
internal static class ListHead
{
    public static void Drop<T>(List<T> list, ref int head, int count)
    {
        CollectionsMarshal.AsSpan(list).Slice(head, count).Clear();
        head += count;
        if (head == list.Count)
        {
            list.Clear();
            head = 0;
        }
        else if (head >= 32 && head * 2 >= list.Count)
        {
            list.RemoveRange(0, head);
            head = 0;
        }
    }
}
