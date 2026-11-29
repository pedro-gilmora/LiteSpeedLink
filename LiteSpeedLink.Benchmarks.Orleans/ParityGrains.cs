using MemoryPack;
using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Network;

namespace LiteSpeedLink.Benchmarks.Orleans;

// Paridad con Orleans (A-F): los mismos grains a los dos lados. Cada llamada suma n al contador de la clave y devuelve el valor nuevo;
// las variantes persistentes lo escriben ademas en el almacen (WriteStateAsync) antes de responder. Clave long, argumento int.

// ---------- LiteSpeedLink: contratos, grains, hosts y clientes generados ----------

/// <summary>Estado en memoria de la activacion (A-D). <c>Replicas = 1</c>: P1 en un host, colocado con <c>[GrainCluster]</c>.</summary>
[Grain]
public interface IParityCounter : IServiceUnit
{
    ValueTask<long> Add([GrainKey] long id, int n);
}

[Grain(Storage = ParityStores.Redis)]
public interface IParityRedisCounter : IServiceUnit
{
    ValueTask<long> Add([GrainKey] long id, int n);
}

[Grain(Storage = ParityStores.Postgres)]
public interface IParityPgCounter : IServiceUnit
{
    ValueTask<long> Add([GrainKey] long id, int n);
}

public sealed class ParityCounterGrain : IParityCounter
{
    long _value;

    public ValueTask<long> Add(long id, int n) => new(_value += n);
}

[MemoryPackable]
public sealed partial class ParityState
{
    public long Value { get; set; }
}

public sealed class ParityRedisGrain : IParityRedisCounter, IPersistentGrain<ParityState>
{
    public SourceCrafter.LiteSpeedLink.IPersistentState<ParityState> State { get; set; } = null!;

    public async ValueTask<long> Add(long id, int n)
    {
        State.State.Value += n;
        await State.WriteStateAsync();
        return State.State.Value;
    }
}

public sealed class ParityPgGrain : IParityPgCounter, IPersistentGrain<ParityState>
{
    public SourceCrafter.LiteSpeedLink.IPersistentState<ParityState> State { get; set; } = null!;

    public async ValueTask<long> Add(long id, int n)
    {
        State.State.Value += n;
        await State.WriteStateAsync();
        return State.State.Value;
    }
}

/// <summary>
/// Almacenes de LSL del banco: los singletons del contenedor son estaticos (compartidos por los hosts del proceso), asi que delegan en el
/// almacen que el montaje crea para la corrida (<see cref="Inner"/>).
/// </summary>
public sealed class ParityRedisStore : SourceCrafter.LiteSpeedLink.IGrainStorage
{
    internal static SourceCrafter.LiteSpeedLink.IGrainStorage? Inner;

    static SourceCrafter.LiteSpeedLink.IGrainStorage Store => Inner ?? throw new InvalidOperationException("No Redis store for this run.");

    public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key) => Store.ReadAsync(unit, key);

    public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) => Store.WriteAsync(unit, key, state, etag);

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => Store.ClearAsync(unit, key, etag);
}

public sealed class ParityPgStore : SourceCrafter.LiteSpeedLink.IGrainStorage
{
    internal static SourceCrafter.LiteSpeedLink.IGrainStorage? Inner;

    static SourceCrafter.LiteSpeedLink.IGrainStorage Store => Inner ?? throw new InvalidOperationException("No Postgres store for this run.");

    public ValueTask<(byte[]? State, string? Etag)> ReadAsync(string unit, ReadOnlyMemory<byte> key) => Store.ReadAsync(unit, key);

    public ValueTask<string> WriteAsync(string unit, ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> state, string? etag) => Store.WriteAsync(unit, key, state, etag);

    public ValueTask<string?> ClearAsync(string unit, ReadOnlyMemory<byte> key, string? etag) => Store.ClearAsync(unit, key, etag);
}

/// <summary>A: un host P1 sin TLS.</summary>
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]   // loopback del banco
[ServiceProvider(exportTransients: true)]
[Transient<IParityCounter, ParityCounterGrain>]
public partial class ParityHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None)]
[ServiceUnit<IParityCounter>]
[ServiceProvider]
public sealed partial class ParityLink;

/// <summary>B: el mismo host P1 con TLS mutuo (modo por defecto de LSL: certificado compartido y fijado a los dos lados).</summary>
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual)]
[ServiceProvider(exportTransients: true)]
[Transient<IParityCounter, ParityCounterGrain>]
public partial class ParityTlsHost;

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual)]
[ServiceUnit<IParityCounter>]
[ServiceProvider]
public sealed partial class ParityTlsLink;

/// <summary>
/// C/D/E: grains colocados (<c>[GrainCluster]</c>) en 3 hosts; las llamadas con clave van al dueno por la red de grains (texto plano en C,
/// TLS mutuo en D/E). El listener LSL del host no se usa.
/// </summary>
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
[ServiceProvider(exportTransients: true)]
[Transient<IParityCounter, ParityCounterGrain>]
[Transient<IParityRedisCounter, ParityRedisGrain>]
[Transient<IParityPgCounter, ParityPgGrain>]
[Singleton<SourceCrafter.LiteSpeedLink.IGrainStorage, ParityRedisStore>(ParityStores.Redis)]
[Singleton<SourceCrafter.LiteSpeedLink.IGrainStorage, ParityPgStore>(ParityStores.Postgres)]
[GrainCluster]
public partial class ParityClusterHost
{
    // Start crea el contenedor por dentro: se pasa la configuracion del siguiente arranque y se recoge el contenedor arrancado.
    internal static GrainsSetup? Next;
    internal static ParityClusterHost? Last;

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        return Next ?? throw new InvalidOperationException("No setup for this start.");
    }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None)]
[ServiceUnit<IParityCounter>]
[ServiceUnit<IParityRedisCounter>]
[ServiceUnit<IParityPgCounter>]
[ServiceProvider]
[GrainCluster]
public sealed partial class ParityClusterLink;

public static class ParityStores
{
    public const string Redis = "redis", Postgres = "pg";
}

// ---------- Orleans: los mismos grains ----------

public interface IParityGrain : IGrainWithIntegerKey
{
    ValueTask<long> Add(int n);

    /// <summary>Puerto del silo que aloja la activacion (solo el failover: busca una clave del silo que va a matar).</summary>
    ValueTask<int> SiloPort();
}

// Interfaces aparte (no derivadas de IParityGrain): con herencia, IParityGrain tendria tres implementaciones y Orleans no sabria cual activar.
public interface IParityRedisGrain : IGrainWithIntegerKey
{
    ValueTask<long> Add(int n);

    ValueTask<int> SiloPort();
}

public interface IParityPgGrain : IGrainWithIntegerKey
{
    ValueTask<long> Add(int n);

    ValueTask<int> SiloPort();
}

public sealed class OrleansParityGrain(global::Orleans.Runtime.ILocalSiloDetails silo) : Grain, IParityGrain
{
    long _value;

    public ValueTask<long> Add(int n) => new(_value += n);

    public ValueTask<int> SiloPort() => new(silo.SiloAddress.Endpoint.Port);
}

[GenerateSerializer]
public sealed class OrleansParityState
{
    [Id(0)] public long Value { get; set; }
}

public abstract class OrleansPersistentParityGrain(global::Orleans.Runtime.IPersistentState<OrleansParityState> counter, global::Orleans.Runtime.ILocalSiloDetails silo) : Grain
{
    public async ValueTask<long> Add(int n)
    {
        counter.State.Value += n;
        await counter.WriteStateAsync();
        return counter.State.Value;
    }

    public ValueTask<int> SiloPort() => new(silo.SiloAddress.Endpoint.Port);
}

public sealed class OrleansParityRedisGrain([global::Orleans.Runtime.PersistentState("counter", ParityStores.Redis)] global::Orleans.Runtime.IPersistentState<OrleansParityState> counter, global::Orleans.Runtime.ILocalSiloDetails silo)
    : OrleansPersistentParityGrain(counter, silo), IParityRedisGrain;

public sealed class OrleansParityPgGrain([global::Orleans.Runtime.PersistentState("counter", ParityStores.Postgres)] global::Orleans.Runtime.IPersistentState<OrleansParityState> counter, global::Orleans.Runtime.ILocalSiloDetails silo)
    : OrleansPersistentParityGrain(counter, silo), IParityPgGrain;
