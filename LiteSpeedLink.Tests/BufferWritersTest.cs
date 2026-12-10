using System.Buffers;
using FluentAssertions;
using SourceCrafter.LiteSpeedLink;

namespace LiteSpeedLink.Tests;

public class BufferWritersTest
{
    [Fact]
    public void AOneOffSpikeIsReleasedAndASteadySizeIsKept()
    {
        const int Spike = 1024 * 1024;
        var writer = new ArrayBufferWriter<byte>(256);

        // Uso grande y estable: conserva su buffer.
        for (int i = 0; i < 3; i++)
        {
            var kept = writer;
            writer.GetSpan(Spike);
            writer.Advance(Spike);
            BufferWriters.ResetOrShrink(ref writer);
            writer.Should().BeSameAs(kept);
            writer.WrittenCount.Should().Be(0);
        }

        // Tras el pico, el siguiente uso pequeno lo suelta.
        writer.GetSpan(100);
        writer.Advance(100);
        BufferWriters.ResetOrShrink(ref writer);
        writer.Capacity.Should().BeLessThanOrEqualTo(64 * 1024);
        writer.WrittenCount.Should().Be(0);
    }
}
