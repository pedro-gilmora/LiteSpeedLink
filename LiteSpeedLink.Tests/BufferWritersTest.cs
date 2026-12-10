using System.Buffers;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Tests;

public class BufferWritersTest
{
    [Fact]
    public void ARoundWithALargeUseKeepsTheWriterAndASmallRoundReleasesIt()
    {
        const int Large = 1024 * 1024;
        var writer = new ArrayBufferWriter<byte>(256);
        writer.GetSpan(Large);
        writer.Advance(Large);
        var big = writer;

        // La ronda tuvo un uso grande (aunque el ultimo fuese pequeno): se queda.
        BufferWriters.Shrink(ref writer, peak: Large);
        writer.Should().BeSameAs(big);
        BufferWriters.Shrink(ref writer, peak: writer.Capacity / 4);
        writer.Should().BeSameAs(big);

        // Ronda pequena tras el pico: se cambia por uno de su tamano.
        BufferWriters.Shrink(ref writer, peak: 100);
        writer.Should().NotBeSameAs(big);
        writer.Capacity.Should().BeLessThanOrEqualTo(64 * 1024);

        // Uno pequeno nunca se toca.
        var small = writer;
        BufferWriters.Shrink(ref writer, peak: 0);
        writer.Should().BeSameAs(small);
    }
}
