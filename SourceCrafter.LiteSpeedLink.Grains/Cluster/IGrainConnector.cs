using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Entrega una llamada con clave al host <c>hostIndex</c> (indice en la topologia). Lanza si la conexion falla; el token cancela
/// el intento (timeout del router o cierre) y, una vez completada la llamada, no se vuelve a usar. El router no depende de que el
/// conector lo respete: al vencer abandona el intento. La memoria de <see cref="GrainReply.Result"/> pasa al llamador del router
/// tal cual.
/// </summary>
public interface IGrainConnector<TKey>
{
    ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token);
}
