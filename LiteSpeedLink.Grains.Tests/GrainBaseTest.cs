using FluentAssertions;

using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Grains.Tests;

public class GrainBaseTest
{
    sealed class Room : Grain<object, string>
    {
        public void Say(string text) => Publish(text);
    }

    // Publicar fuera de la llamada (una tarea que sobrevive al handler) lanza: el evento no saldria del log.
    [Fact]
    public void PublishOutsideACallThrows()
    {
        var room = new Room();
        Action outside = () => room.Say("late");
        outside.Should().Throw<InvalidOperationException>();

        var events = new List<string>();
        room.PublishedEvents = events;
        room.Say("a");
        room.Say("b");
        events.Should().Equal("a", "b");
    }
}
