using System.Buffers;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Placement por rendezvous: sin tabla que mantener; al anadir un host solo se mueve la parte que le corresponde.
public static class Placement
{
    [ThreadStatic] static ArrayBufferWriter<byte>? _keyBuffer;
    const int MaxRetainedKeyBufferBytes = 4 * 1024;

    public static int Partition<TKey, TCodec>(TKey key, int partitions)
        where TCodec : struct, IKeyCodec<TKey>
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);
        ArrayBufferWriter<byte> writer = _keyBuffer ??= new ArrayBufferWriter<byte>(64);
        writer.ResetWrittenCount();
        TCodec.Write(writer, key);
        ulong hash = StableHash.Hash(writer.WrittenSpan);
        // Una clave grande deja el buffer crecido: se descarta para no retener memoria en el hilo.
        if (writer.Capacity > MaxRetainedKeyBufferBytes) _keyBuffer = null;
        else writer.ResetWrittenCount();
        return (int)(hash % (ulong)partitions);
    }

    // Escribe en `into` los indices de host en orden de rango. Primero el mejor host de cada zona distinta; luego el resto por peso.
    public static void Replicas(GrainTopology topology, int unit, int partition, Span<int> into)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (into.Length > topology.Count) throw new ArgumentException("Hay mas replicas que hosts.", nameof(into));

        ulong seed = StableHash.Mix((ulong)unit, (ulong)partition);
        int count = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            bool distinctZones = pass == 0;
            while (count < into.Length)
            {
                int best = -1;
                ulong bestWeight = 0;
                for (int host = 0; host < topology.Count; host++)
                {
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
