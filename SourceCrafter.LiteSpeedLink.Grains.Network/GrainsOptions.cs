using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Seccion JSON <c>"Grains"</c> (via <c>[JsonSetting&lt;GrainsOptions&gt;("Grains")]</c>). El host fija <see cref="Self"/> y
/// <see cref="StatePath"/>; el cliente usa la misma seccion sin ellos. El orden de <see cref="Hosts"/> debe ser identico en todos los
/// procesos (id de nodo Raft = indice + 1).
/// </summary>
public sealed class GrainsOptions
{
    /// <summary>Version de la lista de hosts: un par con otro epoch se descarta y se cuenta; un cliente con otro, se rechaza.</summary>
    public long Epoch { get; set; }

    /// <summary>Indice propio en <see cref="Hosts"/>; explicito, nunca deducido de la red. Solo el host.</summary>
    public int? Self { get; set; }

    public GrainsHostEntry[] Hosts { get; set; } = [];

    /// <summary>Archivo del estado duro de Raft de este host (<see cref="FileRaftStateStore"/>). Solo el host, y solo si tiene unidades replicadas.</summary>
    public string? StatePath { get; set; }

    /// <summary>Por defecto de <see cref="ConnectTimeoutMs"/>.</summary>
    public const int DefaultConnectTimeoutMs = 250;

    /// <summary>
    /// Plazo de connect + handshake TLS de cada (re)conexion a un host (clientes y pares). Al vencer, la llamada no salio: el host queda
    /// sospechoso y una llamada colocada pasa al siguiente por rango. Corto a proposito: Windows tarda ~2 s en dar por rechazado el connect
    /// a un host caido (reintenta el SYN). Subirlo si los hosts estan lejos (RTT alto) o el primer handshake es lento.
    /// </summary>
    public int ConnectTimeoutMs { get; set; } = DefaultConnectTimeoutMs;

    internal GrainTopology ToTopology()
    {
        if (Hosts is null || Hosts.Length == 0) throw new ArgumentException("Grains.Hosts needs at least one host.");
        if (ConnectTimeoutMs <= 0) throw new ArgumentException($"Grains.ConnectTimeoutMs must be positive (was {ConnectTimeoutMs}).");
        var topology = new GrainTopology(Epoch, Array.ConvertAll(Hosts, h => new GrainHostInfo(h?.Address!, h?.Zone)));

        // La identidad de un par es el SAN de su certificado (nombre o IP), sin puerto: dos hosts con el mismo nombre no se distinguen.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GrainHostInfo host in topology.Hosts)
        {
            string name = GrainsAddress.Parse(host.Address).Host;
            if (!names.Add(IPAddress.TryParse(name, out IPAddress? ip) ? ip.ToString() : name))
                throw new ArgumentException($"Grains.Hosts: '{name}' appears twice; peers are identified by certificate name, so each host needs its own name or IP.");
        }

        return topology;
    }
}

/// <summary>
/// Lo que el host generado necesita para arrancar su <see cref="GrainsNode"/>: lo devuelve el metodo parcial <c>ConfigureGrains()</c>
/// que el contenedor implementa (desde un <c>[JsonSetting&lt;GrainsOptions&gt;("Grains")]</c> y certificados cargados en codigo).
/// </summary>
/// <param name="Certificate">El de este host, con clave privada y SAN con el nombre o IP de su direccion en <see cref="GrainsOptions.Hosts"/>.</param>
/// <param name="ClusterCa">La CA del cluster: unica raiz de confianza.</param>
public sealed record GrainsSetup(GrainsOptions Options, X509Certificate2 Certificate, X509Certificate2 ClusterCa)
{
    public RaftOptions? Raft { get; init; }

    public GrainsHostOptions? Host { get; init; }
}

public sealed class GrainsHostEntry
{
    /// <summary><c>host:port</c> (IPv6 entre corchetes: <c>[::1]:5000</c>); el host es el nombre o IP del SAN de su certificado.</summary>
    public string Address { get; set; } = "";

    public string? Zone { get; set; }
}

internal static class GrainsAddress
{
    public static (string Host, int Port) Parse(string address)
    {
        int colon = address.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(address.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new ArgumentException($"Grains host address '{address}' must be host:port.");

        string host = address[..colon];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        else if (host.Contains(':')) throw new ArgumentException($"Grains host address '{address}': IPv6 goes in brackets ([::1]:5000).");

        if (host.Length == 0) throw new ArgumentException($"Grains host address '{address}' has no host.");
        // Un SAN de IP no lleva zona: con zona (fe80::1%eth0) la identidad del certificado no podria coincidir.
        if (host.Contains('%')) throw new ArgumentException($"Grains host address '{address}': IPv6 scope ids are not supported.");
        return (host, port);
    }
}
