using System.Buffers;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Estado de grano: static abstract, como IKeyCodec; el struct se resuelve en compilacion, sin reflexion.
public interface IStateCodec<TState>
{
    static abstract TState Create();

    static abstract void Write(IBufferWriter<byte> writer, TState state);

    static abstract TState Read(ReadOnlySpan<byte> data);
}
