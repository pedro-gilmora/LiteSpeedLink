using System.Runtime.ExceptionServices;

namespace LiteSpeedLink.Grains.Tests;

/// <summary>
/// Reparte semillas de simulacion (CPU pura) en hilos dedicados, fuera del ThreadPool. <c>Parallel.For</c> ocupaba cada worker que el pool
/// inyectaba (48 de 55 en un volcado de la suite) y los timers y la E/S de las pruebas que corren en paralelo esperaban segundos.
/// </summary>
static class SeedRunner
{
    public static void For(int count, Action<int> body)
    {
        int next = -1;
        ExceptionDispatchInfo? failure = null;
        var threads = new Thread[Math.Min(count, Math.Max(1, Environment.ProcessorCount / 2))];
        for (int t = 0; t < threads.Length; t++)
        {
            threads[t] = new Thread(() =>
            {
                try
                {
                    for (int k; (k = Interlocked.Increment(ref next)) < count && Volatile.Read(ref failure) is null;) body(k);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                }
            }) { IsBackground = true, Name = "sim-seeds" };
            threads[t].Start();
        }

        foreach (Thread thread in threads) thread.Join();
        failure?.Throw();
    }
}
