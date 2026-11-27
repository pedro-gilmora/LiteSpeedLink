namespace SourceCrafter.LiteSpeedLink.Replication;

/// <summary>
/// Estado vivo de las claves de una particion, serializado por <see cref="PartitionMachine{TKey, TCodec}.Flush"/> una vez por clave
/// marcada con el Record sin bytes. La memoria devuelta debe seguir valida hasta que el entry de la clave se proponga: si Propose
/// se niega, espera al re-Flush de Advance.
/// </summary>
public interface IStagedStateSource<TKey>
{
    ReadOnlyMemory<byte> Serialize(TKey key);
}
