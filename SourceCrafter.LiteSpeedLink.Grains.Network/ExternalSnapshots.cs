using System.Buffers.Binary;

using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// P4d: snapshots de particion en un <see cref="IGrainStorage"/> externo. Un registro por particion en la unidad <see cref="StorageUnit"/>,
/// clave <c>[genesis 8][unidad 4][particion 4]</c> (LE) y valor <c>[version 1][genesis 8][indice 8][termino 8][datos]</c>; los datos
/// empiezan por la configuracion Raft (<see cref="RaftNode.SnapshotHeader"/>).
/// </summary>
public static class ExternalSnapshots
{
    public const string StorageUnit = "lsl.grains.snapshots";

    const byte Version = 1;
    const int Head = 1 + 8 + 8 + 8;

    /// <summary>Clave del registro de una particion en <see cref="StorageUnit"/>.</summary>
    public static byte[] Key(long genesis, int unit, int partition)
    {
        var key = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(key, genesis);
        BinaryPrimitives.WriteInt32LittleEndian(key.AsSpan(8), unit);
        BinaryPrimitives.WriteInt32LittleEndian(key.AsSpan(12), partition);
        return key;
    }

    internal static byte[] Encode(long genesis, RaftSnapshot snapshot)
    {
        var blob = new byte[Head + snapshot.Data.Length];
        blob[0] = Version;
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(1), genesis);
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(9), snapshot.LastIndex);
        BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(17), snapshot.LastTerm);
        snapshot.Data.Span.CopyTo(blob.AsSpan(Head));
        return blob;
    }

    /// <summary>
    /// Guarda <paramref name="snapshot"/> salvo que el almacen ya tenga uno de este cluster con indice igual o mayor (CAS por etag: un
    /// escritor concurrente hace fallar la escritura con <see cref="GrainStateConflictException"/>). Devuelve el indice guardado al volver.
    /// </summary>
    public static async ValueTask<long> ExportAsync(IGrainStorage storage, long genesis, int unit, int partition, RaftSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(snapshot);
        byte[] key = Key(genesis, unit, partition);
        (byte[]? stored, string? etag) = await storage.ReadAsync(StorageUnit, key).ConfigureAwait(false);
        if (stored is not null && TryReadIndex(stored, genesis, out long index) && index >= snapshot.LastIndex) return index;
        await storage.WriteAsync(StorageUnit, key, Encode(genesis, snapshot), etag).ConfigureAwait(false);
        return snapshot.LastIndex;
    }

    // Solo el indice, para no retroceder al exportar; un valor mal formado o de otro cluster se sobrescribe.
    static bool TryReadIndex(byte[] blob, long genesis, out long index)
    {
        index = 0;
        if (blob.Length < Head || blob[0] != Version || BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(1)) != genesis) return false;
        index = BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(9));
        return true;
    }

    // El almacen es externo: cabecera, indice, termino y configuracion se validan antes de restaurar nada.
    internal static bool TryDecode(byte[] blob, out long genesis, out RaftSnapshot? snapshot, out RaftConfig? config)
    {
        genesis = 0;
        snapshot = null;
        config = null;
        if (blob.Length < Head || blob[0] != Version) return false;
        genesis = BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(1));
        long index = BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(9)), term = BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(17));
        if (index < 1 || term < 1) return false;
        try
        {
            ReadOnlySpan<byte> data = blob.AsSpan(Head);
            config = RaftConfig.Read(ref data);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        snapshot = new RaftSnapshot(index, term, blob.AsMemory(Head));
        return true;
    }
}
