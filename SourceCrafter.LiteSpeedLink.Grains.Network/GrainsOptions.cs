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
    /// <summary>
    /// Version de la lista de hosts. Cada cambio de la lista sube el epoch (P4: <see cref="GrainsNode.ApplyTopology"/>); durante un cambio,
    /// pares y clientes con otro epoch se atienden si su identidad esta en la lista propia.
    /// </summary>
    public long Epoch { get; set; }

    /// <summary>
    /// Hosts de arranque: los primeros de <see cref="Hosts"/> (null = todos). Fijan la configuracion inicial de cada particion; no cambian
    /// nunca, aunque luego se quiten (P4).
    /// </summary>
    public int? Founders { get; set; }

    /// <summary>Tope de hosts del cluster (null = los de <see cref="Hosts"/>): la lista puede crecer hasta aqui sin reiniciar (P4). No cambia nunca.</summary>
    public int? MaxHosts { get; set; }

    /// <summary>
    /// Ajuste automatico (P4c): hosts disponibles por debajo de los cuales no se deja fuera a ninguno caido. Ver
    /// <see cref="GrainTopology.MinHosts"/>. Solo el host; se puede cambiar con cada lista.
    /// </summary>
    public int MinHosts { get; set; }

    /// <summary>
    /// Ajuste automatico (P4c): ms sin latidos tras los que el lider de una particion la mueve fuera de un host caido; 0 (por defecto) lo
    /// desactiva. Ver <see cref="GrainTopology.HostDownMs"/>. Solo el host; se puede cambiar con cada lista.
    /// </summary>
    public int HostDownMs { get; set; }

    /// <summary>
    /// true tras el primer arranque del cluster (como <c>initial-cluster-state=existing</c> de etcd): un host sin estado (disco nuevo o
    /// perdido) vuelve como aprendiz y no vota hasta ponerse al dia. Dejarlo en false solo para el primer arranque: con true en todos los hosts
    /// de un cluster nuevo ninguno vota y no se elige lider. Ver <see cref="GrainTopology.ExistingCluster"/>. Solo el host.
    /// </summary>
    public bool ExistingCluster { get; set; }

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
    /// Deliver de Raft en vuelo por par: con mas de 1 un lote nuevo sale sin esperar la respuesta del anterior (los lotes pueden llegar
    /// desordenados; Raft lo tolera). Para hosts entre zonas (RTT alto): con 20 ms por salto y 2000 pagos/s, 4 dan p50 -27 % y p99 -20 % frente
    /// a 1. En una red local cuesta: 4 da +2-5 % de tiempo y +3 % de bytes en rafagas de 100 llamadas (PLAN, fase D). Cada Deliver en vuelo
    /// lleva hasta 4 MB de tramas. Por defecto 1, como mucho <see cref="MaxPeerWindow"/>. Solo el host.
    /// </summary>
    public int PeerWindow { get; set; } = 1;

    /// <summary>Tope de <see cref="PeerWindow"/>: cada Deliver en vuelo retiene hasta 4 MB de tramas fuera del tope de la cola.</summary>
    public const int MaxPeerWindow = 16;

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
    /// Llamadas colocadas (<c>[GrainCluster]</c>): plazo de cada llamada en el cliente, como el <c>ResponseTimeout</c> de Orleans. Al vencer
    /// lanza <see cref="TimeoutException"/> (quizas se ejecuto: a lo sumo una vez, no se repite) y el host queda sospechoso
    /// <see cref="GrainsClient.SuspectMs"/>, asi que las siguientes van al siguiente por rango hasta que responda. Cubre un host medio abierto
    /// (proceso colgado, red sin RST), que el keepalive TCP no detecta: sin plazo, la llamada esperaria hasta que reviva. -1: sin plazo;
    /// 0: sin espera (vence en cuanto se programa). Se lee al crear el cliente. Por defecto 30 s. Coste: sin bytes por llamada (el plazo sale
    /// de un pool), pero el transporte registra su token en cada llamada: ~+5-8 % de tiempo en rafagas de 100 llamadas colocadas; -1 lo quita.
    /// </summary>
    public int PlacedCallTimeoutMs { get; set; } = 30_000;

    /// <summary>
    /// Vigilancia de silencio del cliente (host medio abierto: proceso colgado o congelado, red sin RST; el keepalive TCP no lo ve porque el
    /// kernel sigue respondiendo). Si la conexion con un host tiene peticiones sin respuesta o suscripciones abiertas y no llega nada suyo en
    /// este tiempo, se le envia la sonda sin efectos (Deliver sin tramas); si tampoco la responde en otro tanto, se cierra la conexion y el
    /// host se da por perdido: los routers replicados mueven sus particiones y reabren sus suscripciones en otra replica, las llamadas
    /// replicadas en vuelo se repiten (exactamente una vez) y las colocadas en vuelo fallan con <see cref="IOException"/> (quizas se
    /// ejecutaron); las siguientes van al siguiente host por rango. Cualquier respuesta cuenta como senal de vida: con trafico no se envia
    /// nada; una conexion ociosa (nada pendiente ni suscrito) no se sondea. 0 la desactiva. Se lee al crear el cliente. Por defecto 1000 ms.
    /// </summary>
    public int HostSilenceMs { get; set; } = 1000;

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

    /// <summary>Maximum concurrent event subscriptions per host. Must be positive.</summary>
    public int MaxSubscriptions { get; set; } = 10_000;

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
        ArgumentOutOfRangeException.ThrowIfNegative(MinHosts);
        ArgumentOutOfRangeException.ThrowIfNegative(HostDownMs);
        var topology = new GrainTopology(Epoch, Array.ConvertAll(Hosts, h => new GrainHostInfo(h?.Address!, h?.Zone, h?.Removed ?? false)), Founders, MaxHosts)
        {
            MinHosts = MinHosts,
            HostDownMs = HostDownMs,
            ExistingCluster = ExistingCluster,
        };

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
    /// Logs del nodo (opcional): arranque, parada, listas de hosts aplicadas y fail-stop en el momento; particiones muertas, reconstrucciones,
    /// divergencias Log, tramas y llamadas rechazadas, envios fallidos a pares y subidas de snapshots fallidas, sumados por segundo. Sin
    /// coste en las llamadas: lee los mismos contadores que <see cref="GrainsMetrics"/>.
    /// </summary>
    public Microsoft.Extensions.Logging.ILogger? Logger { get; init; }

    /// <summary>
    /// CAs que tambien se aceptan ademas de <see cref="ClusterCa"/>, para rotar la del cluster sin parar. Tres pasos, cada uno con un reinicio
    /// rodante de hosts y clientes: todos confian en la vieja y la nueva; cada uno pasa a un certificado de la nueva; se quita la vieja.
    /// </summary>
    public X509Certificate2[]? OtherClusterCas { get; init; }

    /// <summary>
    /// P4d: almacen externo de snapshots de particion (<see cref="ExternalSnapshots"/>; p. ej. el mismo Redis o Postgres de <c>[Grain(Storage)]</c>).
    /// Con el, el nodo sube los de las particiones que lidera cada <see cref="SnapshotExportMs"/>.
    /// </summary>
    public IGrainStorage? Snapshots { get; init; }

    /// <summary>Intervalo de subida a <see cref="Snapshots"/> (por defecto 60 s; 0 = no subir).</summary>
    public int SnapshotExportMs { get; init; } = 60_000;

    /// <summary>
    /// P4d, solo en el arranque de restauracion del operador: restaura desde <see cref="Snapshots"/> antes de arrancar
    /// (<see cref="GrainsNode.RestoreSnapshotsAsync"/>: exige un StatePath vacio y <see cref="GrainsOptions.ExistingCluster"/>; si no, el arranque falla). Quitarlo despues.
    /// </summary>
    public bool RestoreSnapshots { get; init; }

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

    /// <summary>Host quitado (P4): conserva su posicion y sus particiones pasan a otros hosts. No vuelve.</summary>
    public bool Removed { get; set; }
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
