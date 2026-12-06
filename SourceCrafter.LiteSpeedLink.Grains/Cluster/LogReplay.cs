using System.ComponentModel;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Reaplicador de una unidad Log (spec 6.1, 6.11) sobre su tabla de operaciones: deserializa el estado materializado, ejecuta en orden el
/// handler de cada llamada con su reloj, cliente y seq grabados (y por tanto el mismo <see cref="GrainCall{TKey, TState}.Random"/>) y lo
/// serializa. Las mutaciones quedan tambien si el handler lanza, como en el lider. Los eventos no se repiten: ya van en el entry.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class LogReplay<TKey, TState, TStateCodec>
    where TStateCodec : struct, IStateCodec<TState>
{
    /// <param name="handlerOf">Handler de escritura de una operacion; null si no existe (la llamada fallo igual en el lider).</param>
    /// <param name="divergence">
    /// Una reaplicacion que no reproduce el lider: fallo distinto del grabado, o un handler que no completa en el acto (la unidad Log exige
    /// handlers sincronos; se espera igualmente para no perder la llamada). Sus replicas pueden divergir.
    /// </param>
    public static LogReplayer<TKey> Create(Func<int, GrainHandler<TKey, TState>?> handlerOf, Action divergence)
    {
        ArgumentNullException.ThrowIfNull(handlerOf);
        ArgumentNullException.ThrowIfNull(divergence);
        return (key, state, found, calls) =>
        {
            TState value = found ? TStateCodec.Read(state.Span) : TStateCodec.Create();
            ReplayCall? call = null;
            foreach (LoggedCall logged in calls)
            {
                if (call is null) call = new ReplayCall(key, value, logged.Clock, logged.ClientId, logged.Seq);
                else call.Rebind(value, logged.Clock, logged.ClientId, logged.Seq);
                bool failed = false;
                try
                {
                    GrainHandler<TKey, TState> handler = handlerOf(logged.Op) ?? throw new InvalidOperationException($"Unknown grain operation {logged.Op}.");
                    ValueTask<ReadOnlyMemory<byte>> pending = handler(call, logged.Args, CancellationToken.None);
                    if (pending.IsCompleted) pending.GetAwaiter().GetResult();
                    else
                    {
                        divergence();
                        pending.AsTask().GetAwaiter().GetResult();
                    }
                }
                catch (Exception)
                {
                    failed = true;
                }

                if (failed != logged.Failed) divergence();
                value = call.State;
            }

            var writer = new System.Buffers.ArrayBufferWriter<byte>();
            TStateCodec.Write(writer, value);
            return writer.WrittenMemory;
        };
    }

    // Los eventos de la llamada ya estan en el entry: al reaplicar se descartan.
    sealed class ReplayCall(TKey key, TState state, long clock, ulong clientId, long seq) : GrainCall<TKey, TState>(key, state, clock, clientId, seq)
    {
        public override void AddEvent(ReadOnlyMemory<byte> data)
        {
        }

        public override bool Replaying => true;
    }
}
