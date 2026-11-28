using System.Diagnostics;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Sonda rapida de las filas LSL replicadas (<c>--probe [rounds]</c>, fuera de BenchmarkDotNet) para medir antes y despues de un cambio
/// sin una corrida completa: mismo cluster y afinidad a los P-cores que el arnes; por fila, mediana de las rondas en us y bytes por
/// llamada (todo el proceso: cliente, 3 hosts y replicacion, como <c>Allocated</c> de BDN).
/// </summary>
public static class Probe
{
    public static async Task RunAsync(int rounds)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new ReplicatedComparisonBenchmarks();
        await bench.SetupLsl();
        try
        {
            await RowAsync("Lsl_Input", 2000, rounds, async () => await bench.Lsl_Input());
            await RowAsync("Lsl_Durable", 2000, rounds, async () => await bench.Lsl_Durable());
            await RowAsync("Lsl_Input_x100", 200, rounds, async () => await bench.Lsl_Input_x100());
            await RowAsync("Lsl_Durable_x100", 200, rounds, async () => await bench.Lsl_Durable_x100());
        }
        finally
        {
            await bench.CleanupLsl();
        }
    }

    static async Task RowAsync(string name, int ops, int rounds, Func<Task> call)
    {
        for (int i = 0; i < ops; i++) await call();
        var micros = new List<double>();
        var bytes = new List<double>();
        for (int round = 0; round < rounds; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < ops; i++) await call();
            micros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds / ops);
            bytes.Add((GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)ops);
        }

        micros.Sort();
        bytes.Sort();
        Console.WriteLine($"{name,-18} {micros[rounds / 2],10:F1} us {bytes[rounds / 2],12:F0} B   (us {micros[0]:F1}-{micros[^1]:F1})");
    }
}
