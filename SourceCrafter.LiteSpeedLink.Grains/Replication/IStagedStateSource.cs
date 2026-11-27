namespace SourceCrafter.LiteSpeedLink.Replication;

/// <summary>
/// Estado vivo de las claves de una particion, serializado por <see cref="PartitionMachine{TKey, TCodec}.Flush"/> una vez por clave
/// marcada con el Record sin bytes.
/// <list type="bullet">
/// <item>Consistencia: Serialize refleja solo llamadas ya grabadas. Mientras dura el Flush no corre ningun handler de esa clave; el
/// host lo garantiza arrancando el siguiente handler de la clave solo tras el Flush del lote.</item>
/// <item>Vida: la memoria devuelta sigue valida hasta que el entry de la clave se proponga; si Propose se niega, espera al re-Flush
/// de Advance.</item>
/// <item>Fallos: si Serialize lanza, Flush deja la maquina consistente y propaga la excepcion, que es fatal para la replica (se
/// descarta y se reconstruye como learner).</item>
/// </list>
/// </summary>
public interface IStagedStateSource<TKey>
{
    ReadOnlyMemory<byte> Serialize(TKey key);
}
