using System.Text;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <param name="Removed">
/// Host quitado (P4): conserva su posicion (el id de nodo Raft es indice + 1) pero sale de los objetivos de colocacion; sus particiones se
/// mueven a otros hosts por cambios de membresia de Raft. No vuelve: un host nuevo es una entrada nueva, con su propio nombre.
/// </param>
public sealed record GrainHostInfo(string Address, string? Zone, bool Removed = false);

// Zone null: el host cuenta como su propia zona.
/// <summary>
/// Topologia del cluster. Direcciones y zonas se canonizan a ASCII en minusculas: dos procesos que escriban el mismo host con
/// distinta capitalizacion calculan las mismas replicas. El orden de <paramref name="hosts"/> debe ser identico en todos los
/// procesos, porque el id de nodo Raft es indice + 1.
/// <para>
/// Cambios (P4): la lista solo crece (<see cref="EnsureFollows"/>). Los <see cref="Founders"/> primeros hosts fijan la configuracion de
/// arranque de cada particion (colocacion sobre ellos, tambien si luego se quitan), asi que todos los procesos la calculan igual con
/// cualquier epoch. <see cref="Capacity"/> es el tope de hosts del cluster (tablas por host dimensionadas una vez).
/// </para>
/// </summary>
public sealed class GrainTopology
{
    readonly GrainHostInfo[] _hosts;
    readonly ulong[] _addressHashes;

    /// <param name="founders">Hosts de arranque (los primeros); null = todos.</param>
    /// <param name="capacity">Tope de hosts (<c>MaxHosts</c>); null = los de la lista.</param>
    public GrainTopology(long epoch, IReadOnlyList<GrainHostInfo> hosts, int? founders = null, int? capacity = null)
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
            _hosts[i] = new GrainHostInfo(address, zone, host.Removed);
            _addressHashes[i] = StableHash.Hash(Encoding.UTF8.GetBytes(address));
            if (!host.Removed) ActiveCount++;
        }

        Founders = founders ?? hosts.Count;
        Capacity = capacity ?? hosts.Count;
        ArgumentOutOfRangeException.ThrowIfLessThan(Founders, 1, nameof(founders));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Founders, hosts.Count, nameof(founders));
        ArgumentOutOfRangeException.ThrowIfLessThan(Capacity, hosts.Count, nameof(capacity));
        if (ActiveCount == 0) throw new ArgumentException("La topologia necesita al menos un host activo.", nameof(hosts));
        Epoch = epoch;

        var genesis = new StringBuilder().Append('f').Append(FormatVersion).Append('|').Append(Founders).Append('|').Append(Capacity);
        for (int i = 0; i < Founders; i++) genesis.Append('|').Append(_hosts[i].Address).Append('@').Append(_hosts[i].Zone);
        Genesis = StableHash.Hash(Encoding.UTF8.GetBytes(genesis.ToString()));
    }

    /// <summary>
    /// Huella de lo que nunca cambia (fundadores con su direccion y zona, capacidad): fija la configuracion de arranque de cada particion.
    /// Viaja en cada trama y llamada en lugar del epoch (P4): dos procesos con otra huella son clusters distintos y no se hablan; con otro
    /// epoch y la misma huella si (una lista nueva se aplica host a host).
    /// </summary>
    public ulong Genesis { get; }

    /// <summary>
    /// Formato de los grains replicados y colocados en el cable y en el log de Raft. Sin negociacion (cliente y hosts salen de los mismos
    /// contratos): entra en <see cref="Genesis"/>, asi que dos procesos de formatos distintos son clusters distintos (sus tramas se
    /// descartan y sus llamadas se rechazan, nunca se leen con otro formato, y 0 bytes por mensaje), y en el fichero de genesis del host, que
    /// no arranca sobre un <c>StatePath</c> de otro formato. Cambiarlo es un cluster nuevo: migrar el estado es de la aplicacion.
    /// 1: la clave de una llamada replicada viaja solo en la cabecera del router, no tambien en los args.
    /// </summary>
    public const int FormatVersion = 1;

    static string Canonical(string? value, string what)
    {
        if (value is null || !Ascii.IsValid(value)) throw new ArgumentException($"{what} debe ser ASCII no nulo.", "hosts");
        return value.ToLowerInvariant();
    }

    /// <summary>Version de la lista de hosts; crece con cada cambio (<see cref="EnsureFollows"/>).</summary>
    public long Epoch { get; }

    public IReadOnlyList<GrainHostInfo> Hosts => _hosts;

    public int Count => _hosts.Length;

    /// <summary>Hosts de arranque: los primeros <see cref="Founders"/>. No cambia entre versiones.</summary>
    public int Founders { get; }

    /// <summary>Tope de hosts del cluster (<c>MaxHosts</c>). No cambia entre versiones.</summary>
    public int Capacity { get; }

    /// <summary>
    /// Ajuste automatico (P4c): un miembro de una particion que no confirma latidos durante este tiempo sale de su objetivo (otro host
    /// ocupa su sitio con cambios de membresia de un servidor), mientras queden al menos <see cref="MinHosts"/> hosts y las replicas de la
    /// unidad. 0 (por defecto) lo desactiva. Opera sobre lo que ve el lider de cada particion: no cambia la lista ni salta el quorum.
    /// </summary>
    public int HostDownMs { get; init; }

    /// <summary>Hosts disponibles por debajo de los cuales el ajuste automatico ya no deja fuera a ninguno caido (P4c).</summary>
    public int MinHosts { get; init; }

    /// <summary>
    /// El cluster ya arranco alguna vez (como <c>initial-cluster-state=existing</c> de etcd). Un host sin estado (disco nuevo o perdido) vuelve
    /// con sus replicas como aprendices: no vota hasta ponerse al dia con un lider, asi no puede elegir a uno sin entradas comprometidas.
    /// false (por defecto) solo en el primer arranque del cluster; con la lista de arranque cambiada da igual (un host sin estado ya es
    /// aprendiz). Fuera de la huella de genesis.
    /// </summary>
    public bool ExistingCluster { get; init; }

    /// <summary>Hosts no quitados.</summary>
    public int ActiveCount { get; }

    /// <summary>La lista de arranque, sin cambios: solo fundadores y ninguno quitado (P2/P3, sin membresia que reconciliar).</summary>
    public bool IsGenesis => Count == Founders && ActiveCount == Count;

    public bool IsActive(int host) => !_hosts[host].Removed;

    /// <summary>
    /// Valida que esta lista sustituye a <paramref name="previous"/> (P4): epoch mayor, mismos fundadores (direccion y zona) y capacidad, cada
    /// host anterior en su posicion con la misma direccion, y ninguno quitado vuelve. Las zonas de los fundadores no cambian: fijan la
    /// configuracion de arranque. Lanza <see cref="ArgumentException"/> si no.
    /// </summary>
    public void EnsureFollows(GrainTopology previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (Epoch <= previous.Epoch) throw new ArgumentException($"Topology epoch {Epoch} must be greater than {previous.Epoch}.");
        if (Founders != previous.Founders || Capacity != previous.Capacity)
            throw new ArgumentException("Founders and MaxHosts never change.");
        if (Count < previous.Count) throw new ArgumentException("Hosts are never dropped from the list; mark them Removed.");
        for (int i = 0; i < previous.Count; i++)
        {
            GrainHostInfo before = previous._hosts[i], after = _hosts[i];
            if (before.Address != after.Address) throw new ArgumentException($"Host {i} changed its address ({before.Address} -> {after.Address}).");
            if (i < Founders && before.Zone != after.Zone) throw new ArgumentException($"Founder {i} changed its zone.");
            if (before.Removed && !after.Removed) throw new ArgumentException($"Host {i} was removed and cannot come back; add it as a new host.");
        }
    }

    internal ulong AddressHash(int index) => _addressHashes[index];
}