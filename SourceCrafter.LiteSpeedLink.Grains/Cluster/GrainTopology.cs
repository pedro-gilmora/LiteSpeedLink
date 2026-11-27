using System.Text;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

public sealed record GrainHostInfo(string Address, string? Zone);

// Zone null: el host cuenta como su propia zona.
/// <summary>
/// Topologia del cluster. Direcciones y zonas se canonizan a ASCII en minusculas: dos procesos que escriban el mismo host con
/// distinta capitalizacion calculan las mismas replicas. El orden de <paramref name="hosts"/> debe ser identico en todos los
/// procesos, porque el id de nodo Raft es indice + 1.
/// </summary>
public sealed class GrainTopology
{
    readonly GrainHostInfo[] _hosts;
    readonly ulong[] _addressHashes;

    public GrainTopology(long epoch, IReadOnlyList<GrainHostInfo> hosts)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count < 1) throw new ArgumentException("La topologia necesita al menos un host.", nameof(hosts));

        var seen = new HashSet<string>(hosts.Count, StringComparer.Ordinal);
        _hosts = new GrainHostInfo[hosts.Count];
        _addressHashes = new ulong[hosts.Count];
        for (int i = 0; i < hosts.Count; i++)
        {
            GrainHostInfo host = hosts[i] ?? throw new ArgumentException("Host nulo.", nameof(hosts));
            string address = Canonical(host.Address, "Direccion de host");
            string? zone = host.Zone is null ? null : Canonical(host.Zone, "Zona");
            if (!seen.Add(address)) throw new ArgumentException($"Direccion de host duplicada: {address}.", nameof(hosts));
            _hosts[i] = new GrainHostInfo(address, zone);
            _addressHashes[i] = StableHash.Hash(Encoding.UTF8.GetBytes(address));
        }
        Epoch = epoch;
    }

    static string Canonical(string? value, string what)
    {
        if (value is null || !Ascii.IsValid(value)) throw new ArgumentException($"{what} debe ser ASCII no nulo.", "hosts");
        return value.ToLowerInvariant();
    }

    /// <summary>
    /// Version de la lista de hosts. En P2c2 un par o un cliente configurado con otro epoch se rechaza; en P2c1 no se usa.
    /// </summary>
    public long Epoch { get; }

    public IReadOnlyList<GrainHostInfo> Hosts => _hosts;

    public int Count => _hosts.Length;

    internal ulong AddressHash(int index) => _addressHashes[index];
}
