using System.Buffers;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using Xunit;

namespace LiteSpeedLink.Tests;

public class BodyFillTest
{
    /// <summary>Un cuerpo de 4 MB que llega en trozos de 100 KB queda entero y en orden, sin perder ni repetir un byte.</summary>
    [Fact]
    public void ABodyArrivingInChunksIsCopiedWhole()
    {
        const int Announced = 4 * 1024 * 1024;
        var source = new byte[Announced];
        Random.Shared.NextBytes(source);

        var fill = new BodyFill();
        fill.Start(Announced, new ReadOnlySequence<byte>(source, 0, 1024));
        fill.Filled.Should().Be(1024);

        int offset = 1024;
        while (offset < Announced)
        {
            int chunk = Math.Min(100 * 1024, Announced - offset);
            var sequence = new ReadOnlySequence<byte>(source, offset, chunk);
            fill.Append(ref sequence).Should().Be(offset + chunk == Announced);
            sequence.Length.Should().Be(0);
            offset += chunk;
        }

        fill.Filled.Should().Be(Announced);
        fill.Buffer.AsSpan(0, Announced).SequenceEqual(source).Should().BeTrue();
        fill.Return();
    }

    /// <summary>El cuerpo se alquila una sola vez, con su tamano anunciado (crecer segun llega costaba copias: ver BodyFill).</summary>
    [Fact]
    public void ABodyRentsOnceAtItsAnnouncedSize()
    {
        const int Announced = 1024 * 1024;
        var source = new byte[Announced];

        var fill = new BodyFill();
        fill.Start(Announced, new ReadOnlySequence<byte>(source, 0, 1000));
        var rented = fill.Buffer;
        rented.Length.Should().BeGreaterThanOrEqualTo(Announced);

        var rest = new ReadOnlySequence<byte>(source, 1000, Announced - 1000);
        fill.Append(ref rest).Should().BeTrue();
        fill.Buffer.Should().BeSameAs(rented);
        fill.Return();
    }
}
