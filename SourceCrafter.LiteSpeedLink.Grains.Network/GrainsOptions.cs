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

    /// <summary>
    /// TCP keepalive de los enlaces entre hosts y de los clientes (los dos extremos): tras estos segundos sin trafico el SO sondea al par cada
    /// <see cref="KeepAliveIntervalSeconds"/>, y tras <see cref="KeepAliveRetryCount"/> sondas sin respuesta la conexion cae (el cliente
    /// marca al host sospechoso). Detecta un host apagado o una red cortada (sin RST) aunque el enlace este ocioso. Solo sondea enlaces
    /// ociosos: sin coste por llamada. 0 lo desactiva. Por defecto 5 s, cada 1 s, 3 sondas (~8 s).
    /// </summary>
    public int KeepAliveTimeSeconds { get; set; } = 5;

    public int KeepAliveIntervalSeconds { get; set; } = 1;

    public int KeepAliveRetryCount { get; set; } = 3;

    /// <summary>
    /// Handoff planificado al cerrar el host (spec 6.8): antes de parar, cada particion que lidera pasa su liderazgo a un seguidor al dia, y
    /// los clientes ven una pausa de una ronda en vez de una eleccion. Plazo total de ese paso; lo que no pase a tiempo se para como antes
    /// (eleccion mas replay). 0 lo desactiva. Solo el host.
    /// </summary>
    public int HandoffTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Unidades con <c>Durability = LocalLog</c>: el log Raft se escribe antes de que salga ningun mensaje y se hace fsync cada estos ms
    /// (la ventana de perdida ante un corte de luz). <c>LocalLogSync</c> hace fsync en cada lote. 0: solo al rodar segmento y al cerrar. Solo el host.
    /// </summary>
    public int LocalLogFlushMs { get; set; } = 100;

    /// <summary>
    /// Red de grains en texto plano (sin TLS): solo con <see cref="GrainsSetup.Plaintext"/> o <see cref="GrainsClient.CreatePlaintext"/>,
    /// nunca desde la configuracion (como <c>AllowUntrustedPeers</c> de LSL, SCLSL027). Ver <see cref="GrainsSetup.Plaintext"/>.
    /// </summary>
    public bool Plaintext => _plaintext;

    bool _plaintext;

    // Copia en texto plano: quien lo pide en codigo no cambia las opciones que le pasaron (pueden ser el setting compartido del contenedor).
    internal GrainsOptions AsPlaintext()
    {
        var copy = (GrainsOptions)MemberwiseClone();
        copy._plaintext = true;
        return copy;
    }

    internal GrainTopology ToTopology()
    {
        if (Hosts is null || Hosts.Length == 0) throw new ArgumentException("Grains.Hosts needs at least one host.");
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
/// <param name="Certificate">El de este host, con clave privada y SAN con el nombre o IP de su direccion en <see cref="GrainsOptions.Hosts"/>.
/// Null solo en <see cref="Plaintext"/>.</param>
/// <param name="ClusterCa">La CA del cluster: unica raiz de confianza. Null solo en <see cref="Plaintext"/>.</param>
public sealed record GrainsSetup(GrainsOptions Options, X509Certificate2? Certificate, X509Certificate2? ClusterCa)
{
    public RaftOptions? Raft { get; init; }

    public GrainsHostOptions? Host { get; init; }

    /// <summary>
    /// Red de grains sin TLS, solo para redes de confianza (red privada, pruebas locales), como <c>AllowUntrustedPeers</c> de LSL
    /// (SCLSL027): cualquiera que alcance el puerto de un host puede llamar a sus grains, y los cuerpos se deserializan con MemoryPack,
    /// seguro solo con datos de confianza. Todos los hosts y clientes del cluster deben usarlo (<see cref="GrainsClient.CreatePlaintext"/>):
    /// no hay negociacion, un extremo con TLS y otro sin el no se conectan.
    /// <para>
    /// Identidad de un par (tramas Raft de las unidades replicadas): solo de la configuracion, el host de <see cref="GrainsOptions.Hosts"/>
    /// cuya IP (literal o resuelta al crear el nodo) es la de origen de la conexion; ninguna o varias: sin identidad (sus tramas se cuentan y
    /// se descartan). Cada host necesita su propia IP de origen: en una sola maquina con alias de loopback (127.0.0.2, ...) todas las
    /// conexiones salen de 127.0.0.1 (se atribuyen al host 0 y los mensajes cuyo remitente no cuadra se descartan), asi que ahi solo sirven
    /// las unidades colocadas, que no usan la identidad.
    /// </para>
    /// </summary>
    public static GrainsSetup Plaintext(GrainsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(options.AsPlaintext(), null, null);
    }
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
