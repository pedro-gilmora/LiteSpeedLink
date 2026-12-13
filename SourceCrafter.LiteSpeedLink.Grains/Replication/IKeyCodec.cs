using System.Buffers;

namespace SourceCrafter.LiteSpeedLink.Replication;

// Static abstract: el struct TCodec se resuelve en compilacion y el JIT lo pliega; sin delegados ni reflexion.
public interface IKeyCodec<TKey>
{
    static abstract void Write(IBufferWriter<byte> writer, TKey key);

    static abstract TKey Read(ref ReadOnlySpan<byte> source);
}
