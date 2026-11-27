using System.Text;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed record GrainHostInfo(string Address, string? Zone);

// Zone null: el host cuenta como su propia zona.
public sealed class GrainTopology
{
    readonly GrainHostInfo[] _hosts;
    readonly ulong[] _addressHashes;

    public GrainTopology(long epoch, IReadOnlyList<GrainHostInfo> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count < 1) throw new ArgumentException("La topologia necesita al menos un host.", nameof(hosts));

        var seen = new HashSet<string>(hosts.Count, StringComparer.OrdinalIgnoreCase);
        _hosts = new GrainHostInfo[hosts.Count];
        _addressHashes = new ulong[hosts.Count];
        for (int i = 0; i < hosts.Count; i++)
        {
            GrainHostInfo host = hosts[i];
            if (!seen.Add(host.Address)) throw new ArgumentException($"Direccion de host duplicada: {host.Address}.", nameof(hosts));
            _hosts[i] = host;
            _addressHashes[i] = StableHash.Hash(Encoding.UTF8.GetBytes(host.Address));
        }
        Epoch = epoch;
    }

    public long Epoch { get; }

    public IReadOnlyList<GrainHostInfo> Hosts => _hosts;

    public int Count => _hosts.Length;

    internal ulong AddressHash(int index) => _addressHashes[index];
}
