namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Hash de 64 bits estable entre procesos y versiones: nunca GetHashCode, que en .NET cambia en cada proceso.
public static class StableHash
{
    const ulong FnvOffset = 14695981039346656037UL;
    const ulong FnvPrime = 1099511628211UL;
    const ulong GoldenGamma = 0x9E3779B97F4A7C15UL;

    public static ulong Hash(ReadOnlySpan<byte> data)
    {
        ulong hash = FnvOffset;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= FnvPrime;
        }
        return Avalanche(hash);
    }

    public static ulong Mix(ulong a, ulong b) => Avalanche(a ^ (b * GoldenGamma));

    // Finalizador de SplitMix64.
    static ulong Avalanche(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
