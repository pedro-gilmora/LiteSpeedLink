using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Entrega una llamada con clave al host <c>hostIndex</c> (indice en la topologia). Lanza si la conexion falla; el token es la vida
/// del router (se cancela al liberarlo), no el plazo del intento: el router barre sus plazos y abandona el intento vencido sin
/// cancelarlo, y descarta su respuesta si llega despues. La memoria de <see cref="GrainReply.Result"/> pasa al llamador del router
/// tal cual. Los args pueden leerse hasta que la tarea del conector termina (un transporte puede escribirlos al conectar).
/// </summary>
public interface IGrainConnector<TKey>
{
    ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token);

    /// <summary>
    /// Lectura <c>[ReadOnly]</c>: solo clave y args (<c>[id de op][argumentos]</c>), sin cliente, seq ni ack, que el host no usaria. Mismo
    /// contrato de fallo y token que <see cref="CallAsync"/>.
    /// </summary>
    ValueTask<GrainReply> ReadAsync(int hostIndex, TKey key, ReadOnlyMemory<byte> args, CancellationToken token);

    /// <summary>Tramas de admision y eventos de una suscripcion; la enumeracion es cancelable.</summary>
    IAsyncEnumerable<ReadOnlyMemory<byte>> SubscribeAsync(int hostIndex, TKey key, int op, GrainPosition? after,
        long committedSeen, GrainPosition? start, CancellationToken token) => throw new NotSupportedException("This connector does not support subscriptions.");
}
