using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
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
[Transient<IRoom, RoomGrain>, Transient<ILobby, LobbyGrain>]
public partial class RoomHost
{
    internal static GrainsSetup? Next;

    private partial GrainsSetup ConfigureGrains() => Next ?? throw new InvalidOperationException("No setup for this start.");
}
