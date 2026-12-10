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
/// <item>Entry de mas de <c>PartitionMachine.MaxEntryBytes</c>: Flush no propaga nada; el lote de la clave falla (sus llamadas se
/// comprometen como fallidas, sin estado ni eventos, salvo un input sin <c>[Durable]</c> ya publicado Ok, que se queda Ok sin sus
/// mutaciones) y la fuente recibe <see cref="Discard"/>.</item>
/// </list>
/// </summary>
public interface IStagedStateSource<TKey>
{
    ReadOnlyMemory<byte> Serialize(TKey key);

    /// <summary>
    /// El estado vivo de la clave ya no es el que se compromete (lleva mutaciones de un lote rechazado). Descartar su activacion en
    /// cuanto nada de la clave quede sin comprometer (<see cref="PartitionMachine{TKey, TCodec}.CollectUnsettled"/>), y retener hasta
    /// entonces sus siguientes turnos: la siguiente llamada parte del estado comprometido. Se llama dentro de Flush.
    /// </summary>
    void Discard(TKey key);
}
