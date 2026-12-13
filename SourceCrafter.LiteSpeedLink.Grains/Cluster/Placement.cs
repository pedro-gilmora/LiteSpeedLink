using System.Buffers;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Placement por rendezvous: sin tabla que mantener; al anadir un host solo se mueve la parte que le corresponde.
public static class Placement
{
    [ThreadStatic] static ArrayBufferWriter<byte>? _keyBuffer;
    const int MaxRetainedKeyBufferBytes = 4 * 1024;

    /// <summary>Tope de una clave de grain replicado codificada (codec de clave, prefijo incluido): el host rechaza las mayores (S1).</summary>
    public const int MaxKeyBytes = 2048;

    public static int Partition<TKey, TCodec>(TKey key, int partitions)
        where TCodec : struct, IKeyCodec<TKey> => Partition<TKey, TCodec>(key, partitions, out _);

    /// <summary>Como <see cref="Partition{TKey, TCodec}(TKey, int)"/>, con los bytes de la clave codificada.</summary>
    public static int Partition<TKey, TCodec>(TKey key, int partitions, out int keyBytes)
        where TCodec : struct, IKeyCodec<TKey>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);
        ArrayBufferWriter<byte> writer = _keyBuffer ??= new ArrayBufferWriter<byte>(64);
        writer.ResetWrittenCount();
        TCodec.Write(writer, key);
        keyBytes = writer.WrittenCount;
        ulong hash = StableHash.Hash(writer.WrittenSpan);
        // Una clave grande deja el buffer crecido: se descarta para no retener memoria en el hilo.
        if (writer.Capacity > MaxRetainedKeyBufferBytes) _keyBuffer = null;
        else writer.ResetWrittenCount();
        return (int)(hash % (ulong)partitions);
    }

    // Escribe en `into` los indices de host en orden de rango y devuelve cuantos (menos que into.Length si el ambito no tiene tantos). Primero
    // el mejor host de cada zona distinta; luego el resto por peso. Un prefijo del rango es el rango con menos replicas.
    public static int Replicas(GrainTopology topology, int unit, int partition, Span<int> into, PlacementScope scope = PlacementScope.All)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (into.Length > topology.Count) throw new ArgumentException("Hay mas replicas que hosts.", nameof(into));
        int hosts = scope == PlacementScope.Founders ? topology.Founders : topology.Count;

        ulong seed = StableHash.Mix((ulong)unit, (ulong)partition);
        int count = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            bool distinctZones = pass == 0;
            while (count < into.Length)
            {
                int best = -1;
                ulong bestWeight = 0;
                for (int host = 0; host < hosts; host++)
                {
                    if (scope == PlacementScope.Active && !topology.IsActive(host)) continue;
                    if (Contains(into[..count], host)) continue;
                    if (distinctZones && ZoneTaken(topology, into[..count], host)) continue;
                    ulong weight = StableHash.Mix(seed, topology.AddressHash(host));
                    if (best < 0 || weight > bestWeight)
                    {
                        best = host;
                        bestWeight = weight;
                    }
                }
                if (best < 0) break;
                into[count++] = best;
            }
        }

        return count;
    }

    static bool Contains(ReadOnlySpan<int> chosen, int host)
    {
        foreach (int c in chosen)
            if (c == host) return true;
        return false;
    }

    static bool ZoneTaken(GrainTopology topology, ReadOnlySpan<int> chosen, int host)
    {
        string? zone = topology.Hosts[host].Zone;
        if (zone is null) return false;
        foreach (int c in chosen)
            if (string.Equals(topology.Hosts[c].Zone, zone, StringComparison.Ordinal)) return true;
        return false;
    }
}

/// <summary>Hosts que entran en una colocacion (P4).</summary>
public enum PlacementScope
{
    /// <summary>Todos los de la lista.</summary>
    All,

    /// <summary>Solo los fundadores, tambien los quitados: la configuracion de arranque de cada particion.</summary>
    Founders,

    /// <summary>Los no quitados: el objetivo de la membresia y el orden en que un cliente busca al lider.</summary>
    Active,
}
