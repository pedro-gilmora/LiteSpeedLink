using System.Buffers;

using FluentAssertions;

namespace LiteSpeedLink.Grains.Tests;

// Codecs de eventos generados (spec 6.9): una union de C# 15 va como [caso][caso] y un [MemoryPackUnion] cerrado por su formateador.
public class EventCodecTest
{
    [Fact]
    public void UnionEventRoundTrips()
    {
        foreach (RoomEvent e in new RoomEvent[] { new RoomSaid("hi"), new RoomLeft(7) })
        {
            var writer = new ArrayBufferWriter<byte>();
            RoomHost.__grains_RoomGrain_Event.Write(writer, e);
            RoomEvent back = RoomHost.__grains_RoomGrain_Event.Read(writer.WrittenSpan);
            back.Value.Should().Be(e.Value);
        }

        var unknown = new ArrayBufferWriter<byte>();
        RoomHost.__grains_RoomGrain_Event.Write(unknown, new RoomLeft(1));
        byte[] bad = unknown.WrittenSpan.ToArray();
        bad[0] = 9;
        Action read = () => RoomHost.__grains_RoomGrain_Event.Read(bad);
        read.Should().Throw<InvalidDataException>();

        Action empty = () => RoomHost.__grains_RoomGrain_Event.Write(new ArrayBufferWriter<byte>(), default);
        empty.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void ClosedRecordEventRoundTrips()
    {
        foreach (LobbyEvent e in new LobbyEvent[] { new LobbyOpened("a"), new LobbyClosed(3) })
        {
            var writer = new ArrayBufferWriter<byte>();
            RoomHost.__grains_LobbyGrain_Event.Write(writer, e);
            RoomHost.__grains_LobbyGrain_Event.Read(writer.WrittenSpan).Should().Be(e);
        }
    }
}
