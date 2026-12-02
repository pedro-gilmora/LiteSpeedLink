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
            await RowAsync("Lsl_Read", 2000, rounds, async () => await bench.Lsl_Read());
            await RowAsync("Lsl_StaleRead", 2000, rounds, async () => await bench.Lsl_StaleRead());
        }
        finally
        {
            await bench.CleanupLsl();
        }
    }

    /// <summary>
    /// <c>--alloc [calls]</c>: tipos que mas asignan en <c>Lsl_Input</c> (muestreo GCAllocationTick del runtime, uno cada ~100 KB por
    /// heap): reparto aproximado de los bytes por llamada entre tipos.
    /// </summary>
    public static async Task AllocAsync(int calls)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new ReplicatedComparisonBenchmarks();
        await bench.SetupLsl();
        try
        {
            for (int i = 0; i < 2000; i++) await bench.Lsl_Input();
            using var listener = new AllocListener();
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < calls; i++) await bench.Lsl_Input();
            double perCall = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)calls;
            listener.Stop();
            long sampled = listener.Bytes.Values.Sum();
            Console.WriteLine($"Lsl_Input {perCall:F0} B/call, {listener.Samples} samples");
            foreach (var (type, bytes) in listener.Bytes.OrderByDescending(kv => kv.Value).Take(30))
                Console.WriteLine($"{bytes * perCall / sampled,8:F0} B/call  {type}");
        }
        finally
        {
            await bench.CleanupLsl();
        }
    }

    sealed class AllocListener : System.Diagnostics.Tracing.EventListener
    {
        public readonly Dictionary<string, long> Bytes = new();
        public int Samples;
        volatile bool _stopped;

        public void Stop() => _stopped = true;

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (_stopped || e.EventName is null || !e.EventName.StartsWith("GCAllocationTick") || e.Payload is null) return;
            int typeAt = e.PayloadNames!.IndexOf("TypeName");
            int amountAt = e.PayloadNames.IndexOf("AllocationAmount64");
            string type = typeAt >= 0 ? e.Payload[typeAt]?.ToString() ?? "?" : "?";
            long amount = amountAt >= 0 ? Convert.ToInt64(e.Payload[amountAt]) : 100_000;
            lock (Bytes)
            {
                Bytes[type] = Bytes.GetValueOrDefault(type) + amount;
                Samples++;
            }
        }
    }

    /// <summary>: el cluster replicado de las filas con las 1024 particiones vivas (lider elegido en cada una) y sin carga;
    /// mide elementos de trabajo del thread pool y CPU del proceso por segundo (3 hosts y el cliente).
    /// </summary>
    public static async Task IdleAsync(int seconds)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        await using LslGrainsCluster cluster = LslGrainsCluster.Start();
        var lsl = cluster.Link.ReplicatedBench;
        int led = 0;
        for (long key = 0; led < 1024; key += ReplicatedComparisonBenchmarks.Concurrent)
        {
            var calls = new Task[ReplicatedComparisonBenchmarks.Concurrent];
            for (int i = 0; i < calls.Length; i++) calls[i] = lsl.AddAsync(key + i, 1).AsTask();
            await Task.WhenAll(calls);
            led = cluster.Hosts.Sum(h => h?.GrainsNode?.LedPartitions ?? 0);
            if (key > 1_000_000) throw new InvalidOperationException($"Only {led} partitions led.");
        }

        await Task.Delay(3000);
        for (int round = 0; round < 3; round++)
        {
            long items = ThreadPool.CompletedWorkItemCount;
            long bytes = GC.GetTotalAllocatedBytes(precise: true);
            TimeSpan cpu = Environment.CpuUsage.TotalTime;
            long start = Stopwatch.GetTimestamp();
            await Task.Delay(seconds * 1000);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            Console.WriteLine($"idle: {cluster.Hosts.Sum(h => h?.GrainsNode?.LedPartitions ?? 0)} led partitions, "
                + $"{(ThreadPool.CompletedWorkItemCount - items) / elapsed,10:F0} work items/s, {(Environment.CpuUsage.TotalTime - cpu).TotalMilliseconds / elapsed,8:F1} CPU ms/s, "
                + $"{(GC.GetTotalAllocatedBytes(precise: true) - bytes) / elapsed,10:F0} B/s");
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
