using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Grains.Network;

namespace LiteSpeedLink.Grains.Tests;

// Grains que publican eventos (spec 6.9): uno con una union de C# 15 y otro con un [MemoryPackUnion] cerrado.

[MemoryPackable]
public sealed partial record RoomSaid(string Text);

[MemoryPackable]
public sealed partial record RoomLeft(long Who);

public union RoomEvent(RoomSaid, RoomLeft);

[MemoryPackable]
public sealed partial class RoomState
{
    public int Count { get; set; }
}

[Grain(Replicas = 3, Partitions = 1, Id = 6901)]
public interface IRoom : IServiceUnit
{
    ValueTask Say([GrainKey] long room, string text);

    [Durable] ValueTask<int> Leave([GrainKey] long room, long who);

    [Durable] ValueTask Fail([GrainKey] long room, long who);

    [Durable] IAsyncEnumerable<GrainEvent<RoomEvent>> Watch([GrainKey] long room, CancellationToken token = default);
}

public sealed class RoomGrain : Grain<RoomState, RoomEvent>, IRoom
{
    public ValueTask Say(long room, string text)
    {
        State.Count++;
        Publish(new RoomSaid(text));
        return default;
    }

    public ValueTask<int> Leave(long room, long who)
    {
        Publish(new RoomLeft(who));
        return new(++State.Count);
    }

    public ValueTask Fail(long room, long who)
    {
        Publish(new RoomLeft(who));
        State.Count++;
        throw new InvalidOperationException("room failed");
    }

    public IAsyncEnumerable<GrainEvent<RoomEvent>> Watch(long room, CancellationToken token = default) => Subscription();
}

[MemoryPackable]
[MemoryPackUnion(0, typeof(LobbyOpened))]
[MemoryPackUnion(1, typeof(LobbyClosed))]
public closed partial record LobbyEvent;

[MemoryPackable]
public sealed partial record LobbyOpened(string Name) : LobbyEvent;

[MemoryPackable]
public sealed partial record LobbyClosed(int Reason) : LobbyEvent;

[Grain(Replicas = 3, Partitions = 1, Id = 6902)]
public interface ILobby : IServiceUnit
{
    ValueTask Open([GrainKey] long lobby, string name);
}

public sealed class LobbyGrain : Grain<RoomState, LobbyEvent>, ILobby
{
    public ValueTask Open(long lobby, string name)
    {
        Publish(new LobbyOpened(name));
        return default;
    }
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true)]
[Transient<IRoom, RoomGrain>, Transient<ILobby, LobbyGrain>, Transient<ITally, TallyGrain>]
public partial class RoomHost
{
    internal static GrainsSetup? Next;
    internal static RoomHost? Last;

    internal ValueTask<ReadOnlyMemory<byte>> TestFail(GrainCall<long, RoomState> call, ReadOnlyMemory<byte> args) =>
        __grains_RoomGrain_Fail_0(call, args, default);

    private partial GrainsSetup ConfigureGrains()
    {
        Last = this;
        return Next ?? throw new InvalidOperationException("No setup for this start.");
    }
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<IRoom>, ServiceProvider]
public sealed partial class RoomLink
{
    internal int RoomLeader => __grains_Room.CachedLeader(0);
}

// Unidad Log (spec 6.1, 6.11): las replicas no reciben el estado sino las llamadas, y lo materializan reaplicandolas con el mismo Clock y Random.
[MemoryPackable]
public sealed partial class TallyState
{
    public long Count { get; set; }

    public long Mix { get; set; }
}

[Grain(Replicas = 3, Partitions = 1, Id = 6903, Replication = GrainReplication.Log)]
public interface ITally : IServiceUnit
{
    ValueTask Add([GrainKey] long id, int n);

    // Mezcla el reloj y el azar de la llamada en el estado vivo del lider y devuelve el resultado.
    [Durable] ValueTask<long> Stamp([GrainKey] long id);

    [ReadOnly] ValueTask<long> CountOf([GrainKey] long id);

    [ReadOnly] ValueTask<long> MixOf([GrainKey] long id);
}

public sealed class TallyGrain : Grain<TallyState>, ITally
{
    public ValueTask Add(long id, int n)
    {
        State.Count += n;
        return default;
    }

    public ValueTask<long> Stamp(long id) => new(State.Mix = State.Mix * 31 + Clock % 100_000 + Random.Next(1_000_000));

    public ValueTask<long> CountOf(long id) => new(State.Count);

    public ValueTask<long> MixOf(long id) => new(State.Mix);
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ITally>, ServiceProvider]
public sealed partial class TallyLink
{
    internal int TallyLeader => __grains_Tally.CachedLeader(0);
}
