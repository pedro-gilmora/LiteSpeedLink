using System.Buffers;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;
using Xunit;

namespace LiteSpeedLink.Tests;

public class BodyFillTest
{
    /// <summary>Un cuerpo de 4 MB parado en 1 KB solo retiene lo recibido (<= 64 KB); al llegar el resto, crece sin perder un byte.</summary>
    [Fact]
    public void AStalledLargeBodyHoldsOnlyWhatArrived()
    {
        const int Announced = 4 * 1024 * 1024;
        var source = new byte[Announced];
        Random.Shared.NextBytes(source);

        var fill = new BodyFill();
        fill.Start(Announced, new ReadOnlySequence<byte>(source, 0, 1024));
        fill.Buffer.Length.Should().BeLessThanOrEqualTo(64 * 1024);
        fill.Filled.Should().Be(1024);

        int offset = 1024;
        while (offset < Announced)
        {
            int chunk = Math.Min(100 * 1024, Announced - offset);
            var sequence = new ReadOnlySequence<byte>(source, offset, chunk);
            fill.Append(ref sequence).Should().Be(offset + chunk == Announced);
            offset += chunk;
        }

        fill.Filled.Should().Be(Announced);
        fill.Length.Should().Be(Announced);
        fill.Buffer.AsSpan(0, Announced).SequenceEqual(source).Should().BeTrue();
        fill.Return();
    }

    /// <summary>Un cuerpo de hasta 64 KB se alquila una sola vez, con su tamano anunciado: no crece al llegar el resto.</summary>
    [Fact]
    public void ABodyOf64KbOrLessRentsOnce()
    {
        const int Announced = 64 * 1024;
        var source = new byte[Announced];

        var fill = new BodyFill();
        fill.Start(Announced, new ReadOnlySequence<byte>(source, 0, 1000));
        var rented = fill.Buffer;

        var rest = new ReadOnlySequence<byte>(source, 1000, Announced - 1000);
        fill.Append(ref rest).Should().BeTrue();
        fill.Buffer.Should().BeSameAs(rented);
        rented.Length.Should().Be(Announced);
        fill.Return();
    }
}
