using System.Diagnostics;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Sonda rapida de las filas LSL replicadas (<c>--probe [rounds]</c>, fuera de BenchmarkDotNet) para medir antes y despues de un cambio
/// sin una corrida completa: mismo cluster y afinidad a los P-cores que el arnes; por fila, mediana de las rondas en us y bytes por
/// llamada (todo el proceso: cliente, 3 hosts y replicacion, como <c>Allocated</c> de BDN).
/// </summary>
public static class Probe
{
    public static async Task StreamAsync(int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rounds);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new StreamPublicationBenchmarks();
        await bench.Setup();
        try
        {
            await RowAsync("Lsl_Publish", 2000, rounds, bench.Lsl_Publish);
        }
        finally
        {
            await bench.Cleanup();
        }
    }

    /// <summary>
    /// <c>--probe-split [rounds] [pinned]</c>: los 3 hosts replicados de LSL y el silo de Orleans en procesos hijos y el cliente en este, como
    /// nodos separados. Con <c>pinned</c>, cada proceso en sus 2 P-cores (cliente 0x5, hosts 0x50/0x500/0x5000, silo 0x50): nodos de 2 nucleos.
    /// Sin el, todos comparten los 8 P-cores, como el banco en proceso.
    /// </summary>
    public static async Task SplitAsync(int rounds, bool pinned)
    {
        long[] masks = [0x50, 0x500, 0x5000];
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = pinned ? 0x5 : 0x5555;
        string certDir = ParityCerts.Shared.Export();
        string root = Path.Combine(AppContext.BaseDirectory, "split-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string[] addresses = [.. Enumerable.Range(0, ParityCerts.HostCount).Select(i => $"{ParityCerts.Ip(i)}:{LslParityCluster.FreePort(ParityCerts.Ip(i))}")];
        var children = new List<Process>();
        try
        {
            var ready = new List<string>();
            for (int i = 0; i < addresses.Length; i++)
            {
                var (child, line) = await ChildProcess.StartAsync($"--parity-replicated-host {i} {certDir} {Path.Combine(root, $"host-{i}.state")} {string.Join(' ', addresses)}");
                children.Add(child);
                ready.Add(line);
                if (pinned) child.ProcessorAffinity = (nint)masks[i];
            }

            await using (var grains = SourceCrafter.LiteSpeedLink.Grains.Network.GrainsClient.Create(
                new SourceCrafter.LiteSpeedLink.Grains.Network.GrainsOptions { Epoch = 1, Hosts = [.. addresses.Select(a => new SourceCrafter.LiteSpeedLink.Grains.Network.GrainsHostEntry { Address = a })] },
                ParityCerts.Shared.Client, ParityCerts.Shared.Ca))
            await using (var link = new LslReplicatedRemote("127.0.0.1", int.Parse(ready[0].Split(' ')[1])) { Grains = grains })
            {
                var lsl = link.ReplicatedBench;
                var calls = new Task[ReplicatedComparisonBenchmarks.Concurrent];
                if (SplitLatency)
                {
                    async Task HostGc(bool report)
                    {
                        for (int h = 0; h < children.Count; h++)
                        {
                            await children[h].StandardInput.WriteLineAsync("gc");
                            string? line = await children[h].StandardOutput.ReadLineAsync();
                            if (report) Console.WriteLine($"  host {h}: {line}");
                            // PROBE_FULLGC=1: ademas, memoria viva tras un GC completo (fugas entre filas).
                            if (report && Environment.GetEnvironmentVariable("PROBE_FULLGC") == "1")
                            {
                                await children[h].StandardInput.WriteLineAsync("full");
                                Console.WriteLine($"  host {h}: {await children[h].StandardOutput.ReadLineAsync()}");
                            }
                        }
                    }

                    await LatencyRowAsync("Lsl_Input_x100", calls.Length, SplitBursts, (i, lat, t0) => Timed(lsl.AddAsync(i, 1), lat, i, t0), HostGc);
                    await LatencyRowAsync("Lsl_Durable_x100", calls.Length, SplitBursts, (i, lat, t0) => Timed(lsl.AddAndGetAsync(i, 1), lat, i, t0), HostGc);
                    // Otra vez Input, ya en regimen: separa el coste del arranque (logs y registros que crecen) del de cada llamada. PROBE_AGAIN=N la
                    // repite N veces (con PROBE_FULLGC=1, prueba de fugas: la memoria viva de los hosts debe estabilizarse).
                    int again = int.TryParse(Environment.GetEnvironmentVariable("PROBE_AGAIN"), out int n) ? n : 1;
                    for (int r = 0; r < again; r++)
                        await LatencyRowAsync("Lsl_Input_x100_again", calls.Length, SplitBursts, (i, lat, t0) => Timed(lsl.AddAsync(i, 1), lat, i, t0), HostGc);
                }
                else
                {
                await RowAsync("Lsl_Input", 2000, rounds, async () => await lsl.AddAsync(0, 1));
                await RowAsync("Lsl_Durable", 2000, rounds, async () => await lsl.AddAndGetAsync(0, 1));
                await RowAsync("Lsl_Input_x100", 200, rounds, async () =>
                {
                    for (int i = 0; i < calls.Length; i++) calls[i] = lsl.AddAsync(i, 1).AsTask();
                    await Task.WhenAll(calls);
                });
                await RowAsync("Lsl_Durable_x100", 200, rounds, async () =>
                {
                    for (int i = 0; i < calls.Length; i++) calls[i] = lsl.AddAndGetAsync(i, 1).AsTask();
                    await Task.WhenAll(calls);
                });
                }
            }

            // Kill no espera: el silo va a los nucleos del host 0, que deben quedar libres antes.
            foreach (Process child in children) child.Kill(entireProcessTree: true);
            foreach (Process child in children) child.WaitForExit();
            int siloPort = OrleansSilos.FreePort(), gatewayPort = OrleansSilos.FreePort();
            var (silo, _) = await ChildProcess.StartAsync($"--silo {siloPort} {gatewayPort} {siloPort}");
            children.Add(silo);
            if (pinned) silo.ProcessorAffinity = (nint)masks[0];
            using Microsoft.Extensions.Hosting.IHost client = await OrleansSilos.StartClientAsync(gatewayPort);
            var cluster = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<global::Orleans.IClusterClient>(client.Services);
            IStateGrain one = cluster.GetGrain<IStateGrain>(0);
            IStateGrain[] many = [.. Enumerable.Range(0, ReplicatedComparisonBenchmarks.Concurrent).Select(k => cluster.GetGrain<IStateGrain>(k))];
            var tasks = new Task[many.Length];
            if (SplitLatency)
            {
                await LatencyRowAsync("Orleans_Input_x100", many.Length, SplitBursts, (i, lat, t0) => Timed(many[i].Add(1), lat, i, t0));
                await LatencyRowAsync("Orleans_Durable_x100", many.Length, SplitBursts, (i, lat, t0) => Timed(many[i].AddDurable(1), lat, i, t0));
                await client.StopAsync();
                return;
            }

            await RowAsync("Orleans_Input", 2000, rounds, async () => await one.Add(1));
            await RowAsync("Orleans_Durable", 2000, rounds, async () => await one.AddDurable(1));
            await RowAsync("Orleans_Input_x100", 200, rounds, async () =>
            {
                for (int i = 0; i < tasks.Length; i++) tasks[i] = many[i].Add(1).AsTask();
                await Task.WhenAll(tasks);
            });
            await RowAsync("Orleans_Durable_x100", 200, rounds, async () =>
            {
                for (int i = 0; i < tasks.Length; i++) tasks[i] = many[i].AddDurable(1).AsTask();
                await Task.WhenAll(tasks);
            });
            await client.StopAsync();
        }
        finally
        {
            foreach (Process child in children)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit();
                child.Dispose();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// <c>--probe-freeze [ms]</c>: host medio abierto. Los 3 hosts replicados en procesos hijos y 100 claves en bucle cerrado (Input y luego
    /// Durable); a los 2 s se suspende el proceso del host que mas lidera (el kernel sigue aceptando y confirmando TCP: el keepalive pasa) y
    /// se reanuda a los <c>ms</c>. Por fila: llamadas por tramo de 250 ms, llamadas lentas (> 500 ms) y cuando vuelve el caudal. Windows.
    /// </summary>
    public static async Task FreezeAsync(int freezeMs)
    {
        string certDir = ParityCerts.Shared.Export();
        string root = Path.Combine(AppContext.BaseDirectory, "freeze-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string[] addresses = [.. Enumerable.Range(0, ParityCerts.HostCount).Select(i => $"{ParityCerts.Ip(i)}:{LslParityCluster.FreePort(ParityCerts.Ip(i))}")];
        var children = new List<Process>();
        try
        {
            string first = "";
            for (int i = 0; i < addresses.Length; i++)
            {
                var (child, line) = await ChildProcess.StartAsync($"--parity-replicated-host {i} {certDir} {Path.Combine(root, $"host-{i}.state")} {string.Join(' ', addresses)}");
                children.Add(child);
                if (i == 0) first = line;
            }

            await using var grains = SourceCrafter.LiteSpeedLink.Grains.Network.GrainsClient.Create(
                new SourceCrafter.LiteSpeedLink.Grains.Network.GrainsOptions { Epoch = 1, Hosts = [.. addresses.Select(a => new SourceCrafter.LiteSpeedLink.Grains.Network.GrainsHostEntry { Address = a })] },
                ParityCerts.Shared.Client, ParityCerts.Shared.Ca);
            await using var link = new LslReplicatedRemote("127.0.0.1", int.Parse(first.Split(' ')[1])) { Grains = grains };
            var lsl = link.ReplicatedBench;
            await FreezeRowAsync("Lsl_Input", children, freezeMs, i => lsl.AddAsync(i, 1).AsTask());
            await FreezeRowAsync("Lsl_Durable", children, freezeMs, i => lsl.AddAndGetAsync(i, 1).AsTask());
        }
        finally
        {
            foreach (Process child in children)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit();
                child.Dispose();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")] static extern int NtSuspendProcess(nint process);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")] static extern int NtResumeProcess(nint process);

    static async Task FreezeRowAsync(string name, List<Process> children, int freezeMs, Func<int, Task> call)
    {
        const int Keys = 100, BucketMs = 250, BeforeMs = 2000, AfterMs = 6000, SlowMs = 500;
        for (int i = 0; i < Keys; i++) await call(i);
        // Tras la fila anterior el host congelado pudo perder su liderazgo: se elige otra vez.
        int[] led = [.. children.Select(c => int.Parse(FailoverScenario.Ask(c, "led") ?? "-1"))];
        int victim = Array.IndexOf(led, led.Max());

        int buckets = (BeforeMs + freezeMs + AfterMs) / BucketMs;
        var done = new int[buckets];
        var slow = new System.Collections.Concurrent.ConcurrentQueue<(double Start, double Ms)>();
        int failed = 0;
        long start = Stopwatch.GetTimestamp();
        static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
        using var stop = new CancellationTokenSource();

        async Task Loop(int key)
        {
            await Task.Yield();
            while (!stop.IsCancellationRequested)
            {
                long t0 = Stopwatch.GetTimestamp();
                try
                {
                    await call(key);
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failed);
                }

                long t1 = Stopwatch.GetTimestamp();
                int bucket = (int)(Ms(start, t1) / BucketMs);
                if (bucket < buckets) Interlocked.Increment(ref done[bucket]);
                if (Ms(t0, t1) > SlowMs) slow.Enqueue((Ms(start, t0), Ms(t0, t1)));
            }
        }

        Task[] loops = [.. Enumerable.Range(0, Keys).Select(Loop)];
        await Task.Delay(BeforeMs);
        double frozenAt = Ms(start, Stopwatch.GetTimestamp());
        NtSuspendProcess(children[victim].Handle);
        await Task.Delay(freezeMs);
        double resumedAt = Ms(start, Stopwatch.GetTimestamp());
        NtResumeProcess(children[victim].Handle);
        await Task.Delay(AfterMs);
        stop.Cancel();
        bool drained = await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(30)).ContinueWith(t => t.IsCompletedSuccessfully);

        // Caudal de referencia: los tramos antes de congelar, sin el primero (arranque de los bucles).
        int before = (int)(frozenAt / BucketMs);
        double baseline = done[1..before].Average();
        int frozenBucket = (int)(frozenAt / BucketMs);
        int recovered = Enumerable.Range(frozenBucket + 1, buckets - frozenBucket - 1).FirstOrDefault(b => done[b] >= 0.8 * baseline
            && done[(b + 1)..Math.Min(b + 4, buckets)].All(n => n >= 0.8 * baseline), -1);
        (double Start, double Ms)[] slowCalls = [.. slow.OrderBy(s => s.Start)];
        Console.WriteLine($"{name}: congelado el host {victim} (lidera {string.Join('/', led)}) {frozenAt:F0}-{resumedAt:F0} ms; caudal {baseline:F0} por {BucketMs} ms; "
            + $"fallos {failed}; {(drained ? "" : "BUCLES COLGADOS; ")}recupera el 80% a los "
            + (recovered < 0 ? "nunca" : $"{recovered * BucketMs - frozenAt:F0} ms") + " de congelar");
        Console.WriteLine($"  tramos (x{BucketMs} ms): {string.Join(' ', done)}");
        if (slowCalls.Length > 0)
        {
            Console.WriteLine($"  lentas (> {SlowMs} ms): {slowCalls.Length}, max {slowCalls.Max(s => s.Ms):F0} ms, mediana {slowCalls.OrderBy(s => s.Ms).ElementAt(slowCalls.Length / 2).Ms:F0} ms; "
                + $"empezadas desde {slowCalls[0].Start - frozenAt:F0} hasta {slowCalls[^1].Start - frozenAt:F0} ms de congelar");
        }
    }

    // --probe-parity [rounds]: filas Call y Call_x100 de la paridad A (un host, sin TLS) y B (un host, TLS mutuo), LSL y Orleans.
    public static async Task ParityAsync(int rounds)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        ParityBenchmarks[] benches = [new ParityA_OneHost(), new ParityB_OneHostMtls()];
        // PARITY_REVERSE=1: B antes que A (separa el efecto del orden: calentamiento del proceso y del pool).
        if (Environment.GetEnvironmentVariable("PARITY_REVERSE") == "1") Array.Reverse(benches);
        foreach (ParityBenchmarks bench in benches)
        {
            string name = bench.GetType().Name[..7];
            // Con --only solo se monta lo que mide esa fila (perfiles limpios).
            if (Only is { } only && !only.StartsWith(name, StringComparison.Ordinal)) continue;
            if (Only?.Contains("_Lsl_") != false)
            {
            await bench.SetupLsl();
            try
            {
                await RowAsync($"{name}_Lsl_Call", 2000, rounds, async () => await bench.Lsl_Call());
                await RowAsync($"{name}_Lsl_Call_x100", 200, rounds, async () => await bench.Lsl_Call_x100());
            }
            finally
            {
                await bench.CleanupLsl();
            }
            }

            if (Only?.Contains("_Lsl_") == true) continue;
            await bench.SetupOrleans();
            try
            {
                await RowAsync($"{name}_Orl_Call", 2000, rounds, async () => await bench.Orleans_Call());
                await RowAsync($"{name}_Orl_Call_x100", 200, rounds, async () => await bench.Orleans_Call_x100());
            }
            finally
            {
                await bench.CleanupOrleans();
            }
        }
    }
    // --probe-router: GrainRouter x100 con un conector que responde Ok en el acto (sin red ni replicas): el coste del enrutado del cliente.
    public static async Task RouterAsync(int rounds)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var topology = new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainTopology(1, [new("a:1", null), new("b:1", null), new("c:1", null)]);
        await using var router = new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainRouter<long, LongKey>(topology, 1, 1024, 3, new OkConnector(),
            new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainRouterOptions(), 1);
        var calls = new Task[ReplicatedComparisonBenchmarks.Concurrent];
        async Task Batch()
        {
            for (int i = 0; i < calls.Length; i++) calls[i] = router.CallAsync(i, false, default, default).AsTask();
            await Task.WhenAll(calls);
        }

        await RowAsync("Router_x100", 2000, rounds, Batch);
    }

    readonly struct LongKey : SourceCrafter.LiteSpeedLink.Replication.IKeyCodec<long>
    {
        public static void Write(System.Buffers.IBufferWriter<byte> writer, long key) => SourceCrafter.LiteSpeedLink.Replication.Varint.Write(writer, (ulong)key);

        public static long Read(ref ReadOnlySpan<byte> source) => (long)SourceCrafter.LiteSpeedLink.Replication.Varint.Read(ref source);
    }

    sealed class OkConnector : SourceCrafter.LiteSpeedLink.Grains.Cluster.IGrainConnector<long>
    {
        public ValueTask<SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainReply> CallAsync(int hostIndex, SourceCrafter.LiteSpeedLink.Replication.CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token) =>
            new(new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainReply(SourceCrafter.LiteSpeedLink.Replication.CallStatus.Ok, request.Seq, 0, 0, default));

        public ValueTask<SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainReply> ReadAsync(int hostIndex, long key, ReadOnlyMemory<byte> args, CancellationToken token) =>
            new(new SourceCrafter.LiteSpeedLink.Grains.Cluster.GrainReply(SourceCrafter.LiteSpeedLink.Replication.CallStatus.Ok, 0, 0, 0, default));
    }
    // --probe-unary: LSL simple (sin grains) x100 y Orleans, para separar el coste del transporte del de la replicacion.
    public static async Task UnaryAsync(int rounds)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new OrleansComparisonBenchmarks();
        await bench.SetupLsl();
        try
        {
            await RowAsync("Lsl_Unary_x100_PerRead", 200, rounds, async () => await bench.Lsl_Unary_x100_PerRead());
            await RowAsync("Lsl_Unary_x100_Inline", 200, rounds, async () => await bench.Lsl_Unary_x100_Inline().ConfigureAwait(ConfigureAwaitOptions.ForceYielding));
        }
        finally
        {
            await bench.CleanupLsl();
        }

        await bench.SetupOrleans();
        try
        {
            await RowAsync("Orleans_Unary_x100", 200, rounds, async () => await bench.Orleans_Unary_x100());
        }
        finally
        {
            await bench.CleanupOrleans();
        }
    }
    // orleans: tambien las filas de Orleans (--probe N --orleans), para comparar CPU por operacion.
    public static async Task RunAsync(int rounds, bool orleans = false)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new ReplicatedComparisonBenchmarks();
        if (orleans)
        {
            await bench.SetupOrleans();
            try
            {
                await RowAsync("Orleans_Input", 2000, rounds, async () => await bench.Orleans_Input());
                await RowAsync("Orleans_Durable", 2000, rounds, async () => await bench.Orleans_Durable());
                await RowAsync("Orleans_Input_x100", 200, rounds, async () => await bench.Orleans_Input_x100());
                await RowAsync("Orleans_Durable_x100", 200, rounds, async () => await bench.Orleans_Durable_x100());
            }
            finally
            {
                await bench.CleanupOrleans();
            }
        }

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
            await AllocAsync("Lsl_Input", calls, bench.Lsl_Input);
        }
        finally
        {
            await bench.CleanupLsl();
        }
    }

    /// <summary><c>--alloc-placed [calls]</c>: como <c>--alloc</c>, en la llamada colocada de la paridad D (3 hosts, TLS mutuo).</summary>
    public static async Task PlacedAllocAsync(int calls)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new ParityD_ThreeHostsMtls();
        await bench.SetupLsl();
        try
        {
            await AllocAsync("ParityD_Lsl_Call", calls, async () => await bench.LslCall(0));
        }
        finally
        {
            await bench.CleanupLsl();
        }
    }

    public static async Task StreamAllocAsync(int calls)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        var bench = new StreamPublicationBenchmarks();
        await bench.Setup();
        try
        {
            await AllocAsync("Lsl_Publish", calls, bench.Lsl_Publish);
        }
        finally
        {
            await bench.Cleanup();
        }
    }

    static async Task AllocAsync(string name, int calls, Func<Task> call)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(calls);
        for (int i = 0; i < 2000; i++) await call();
        using var listener = new AllocListener();
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 0; i < calls; i++) await call();
        double perCall = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)calls;
        listener.Stop();
        long sampled = listener.Bytes.Values.Sum();
        Console.WriteLine($"{name} {perCall:F0} B/call, {listener.Samples} samples");
        foreach (var (type, bytes) in listener.Bytes.OrderByDescending(kv => kv.Value).Take(30))
            Console.WriteLine($"{bytes * perCall / sampled,8:F0} B/call  {type}");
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

    /// <summary>
    /// <c>--probe-latency [bursts]</c>: latencia de cada llamada, desde su envio hasta su respuesta, con 1 y con 100 en vuelo (claves distintas,
    /// lanzadas juntas como en las filas x100), LSL y Orleans: replicadas (Input, Durable) y paridad D (colocados, 3 hosts con mTLS).
    /// Percentiles sobre todas las llamadas de <paramref name="bursts"/> rafagas; "rafaga" es el cierre de las 100 (lo que miden las filas x100).
    /// </summary>
    public static async Task LatencyAsync(int bursts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bursts);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) Process.GetCurrentProcess().ProcessorAffinity = 0x5555;
        const int n = ReplicatedComparisonBenchmarks.Concurrent;
        int singles = bursts * 20;

        var replicated = new ReplicatedComparisonBenchmarks();
        if (Only is null || !Only.StartsWith("ParityD_", StringComparison.Ordinal))
        {
        await replicated.SetupOrleans();
        try
        {
            await LatencyRowAsync("Orleans_Input", 1, singles, (i, lat, t0) => Timed(replicated.OrleansInputCall(i), lat, i, t0));
            await LatencyRowAsync("Orleans_Input_x100", n, bursts, (i, lat, t0) => Timed(replicated.OrleansInputCall(i), lat, i, t0));
            await LatencyRowAsync("Orleans_Durable", 1, singles, (i, lat, t0) => Timed(replicated.OrleansDurableCall(i), lat, i, t0));
            await LatencyRowAsync("Orleans_Durable_x100", n, bursts, (i, lat, t0) => Timed(replicated.OrleansDurableCall(i), lat, i, t0));
        }
        finally
        {
            await replicated.CleanupOrleans();
        }

        await replicated.SetupLsl();
        try
        {
            await LatencyRowAsync("Lsl_Input", 1, singles, (i, lat, t0) => Timed(replicated.LslInputCall(i), lat, i, t0));
            await LatencyRowAsync("Lsl_Input_x100", n, bursts, (i, lat, t0) => Timed(replicated.LslInputCall(i), lat, i, t0));
            await LatencyRowAsync("Lsl_Durable", 1, singles, (i, lat, t0) => Timed(replicated.LslDurableCall(i), lat, i, t0));
            await LatencyRowAsync("Lsl_Durable_x100", n, bursts, (i, lat, t0) => Timed(replicated.LslDurableCall(i), lat, i, t0));
        }
        finally
        {
            await replicated.CleanupLsl();
        }
        }

        var placed = new ParityD_ThreeHostsMtls();
        if (Only is null || Only.StartsWith("ParityD_Orl", StringComparison.Ordinal))
        {
            await placed.SetupOrleans();
            try
            {
                await LatencyRowAsync("ParityD_Orl_Call", 1, singles, (i, lat, t0) => Timed(placed.OrleansCall(i), lat, i, t0));
                await LatencyRowAsync("ParityD_Orl_Call_x100", n, bursts, (i, lat, t0) => Timed(placed.OrleansCall(i), lat, i, t0));
            }
            finally
            {
                await placed.CleanupOrleans();
            }
        }

        if (Only is null || Only.StartsWith("ParityD_Lsl", StringComparison.Ordinal))
        {
            await placed.SetupLsl();
            try
            {
                await LatencyRowAsync("ParityD_Lsl_Call", 1, singles, (i, lat, t0) => Timed(placed.LslCall(i), lat, i, t0));
                await LatencyRowAsync("ParityD_Lsl_Call_x100", n, bursts, (i, lat, t0) => Timed(placed.LslCall(i), lat, i, t0));
            }
            finally
            {
                await placed.CleanupLsl();
            }
        }
    }

    // Una llamada que agota su plazo (TimeoutException del cliente) se anota con su latencia y su hora en vez de abortar la sonda: se vio
    // una vez en Orleans (30 s en el calentamiento de un silo recien arrancado), sin reproducirse en ~50 M llamadas.
    static readonly System.Collections.Concurrent.ConcurrentQueue<string> s_timeouts = new();

    static async Task Timed(ValueTask call, long[] latencies, int i, long start)
    {
        try { await call.ConfigureAwait(false); }
        catch (TimeoutException) { s_timeouts.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} key {i}"); }
        latencies[i] = Stopwatch.GetTimestamp() - start;
    }

    static async Task Timed(ValueTask<long> call, long[] latencies, int i, long start)
    {
        try { ParityBenchmarks.Positive(await call.ConfigureAwait(false)); }
        catch (TimeoutException) { s_timeouts.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} key {i}"); }
        latencies[i] = Stopwatch.GetTimestamp() - start;
    }

    // launch(i, latencias, inicio): envia la llamada i (el inicio se toma antes de invocarla) y anota su latencia al completar.
    // hostGc(report): GC de los hosts en procesos hijos; false justo antes de medir (descarta el calentamiento), true al acabar (imprime).
    static async Task LatencyRowAsync(string name, int n, int bursts, Func<int, long[], long, Task> launch, Func<bool, Task>? hostGc = null)
    {
        if (Only is not null && Only != name) return;
        var latencies = new long[n];
        var tasks = new Task[n];

        async Task<long> Burst()
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < n; i++) tasks[i] = launch(i, latencies, Stopwatch.GetTimestamp());
            await Task.WhenAll(tasks);
            return Stopwatch.GetTimestamp() - start;
        }

        // Mismo calentamiento que RowAsync: al menos 3 s para que el JIT promueva a Tier1.
        long warmUntil = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
        while (Stopwatch.GetTimestamp() < warmUntil) await Burst();

        var all = new long[bursts * n];
        var spans = new long[bursts];
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        TimeSpan paused = GC.GetTotalPauseDuration();
        long lastGc = GC.GetGCMemoryInfo(GCKind.Any).Index, promoted = 0, gcs = 0;
        double maxPause = 0;
        // Rafagas cuya llamada mas lenta pasa de 30 ms, con su hora: se cruzan con los eventos de los hosts (WAL, GC).
        var slow = new List<string>();
        long slowTicks = Stopwatch.Frequency * 30 / 1000;
        if (hostGc is not null) await hostGc(false);
        for (int b = 0; b < bursts; b++)
        {
            spans[b] = await Burst();
            Array.Copy(latencies, 0, all, b * n, n);
            if (spans[b] > slowTicks && slow.Count < 40) slow.Add($"{DateTime.UtcNow:HH:mm:ss.fff} {spans[b] * 1000.0 / Stopwatch.Frequency:F0} ms");

            // Ultima GC (si hubo una nueva): sus bytes promovidos son lo que sobrevivio y hubo que copiar o marcar.
            GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
            if (info.Index != lastGc)
            {
                lastGc = info.Index;
                gcs++;
                promoted += info.PromotedBytes;
                maxPause = Math.Max(maxPause, info.PauseDurations[0].TotalMilliseconds);
            }
        }

        // Pausas del GC durante la medida: una cola de varios ms que coincide con ellas es del GC, no de la ruta.
        string gc = $"   gc {GC.CollectionCount(0) - gen0}/{GC.CollectionCount(1) - gen1}/{GC.CollectionCount(2) - gen2} pausa {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F0} ms"
            + $" (max {maxPause:F1} ms, promovido {(gcs == 0 ? 0 : promoted / gcs / 1024)} KB/gc)";
        Array.Sort(all);
        Array.Sort(spans);
        static double Us(long ticks) => ticks * 1_000_000.0 / Stopwatch.Frequency;
        static long At(long[] sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
        Console.WriteLine($"{name,-22} p50 {Us(At(all, 0.50)),8:F1}  p90 {Us(At(all, 0.90)),8:F1}  p99 {Us(At(all, 0.99)),8:F1}  p99.9 {Us(At(all, 0.999)),8:F1}  max {Us(all[^1]),9:F1} us"
            + (n > 1 ? $"   rafaga p50 {Us(At(spans, 0.50)),8:F1} us" : null) + gc);
        if (slow.Count > 0) Console.WriteLine($"  rafagas > 30 ms (UTC, fin): {string.Join(", ", slow)}");
        // Incluye las del calentamiento: un plazo agotado en cualquier momento de la fila es un dato, no ruido.
        if (!s_timeouts.IsEmpty)
        {
            var timeouts = new List<string>();
            while (s_timeouts.TryDequeue(out string? timeout)) timeouts.Add(timeout);
            Console.WriteLine($"  llamadas con plazo agotado (UTC): {timeouts.Count}: {string.Join(", ", timeouts.Take(10))}");
        }
        if (hostGc is not null) await hostGc(true);
    }

    // --probe-split ... latency: percentiles por llamada (LatencyRowAsync) en vez de medias por ronda. El GC que se ve es el del cliente.
    public static bool SplitLatency { get; set; }

    // PROBE_BURSTS: rafagas por fila de --probe-split latency (1000 por defecto); mas para tener tiempo de volcar el heap de un host.
    static int SplitBursts => int.TryParse(Environment.GetEnvironmentVariable("PROBE_BURSTS"), out int bursts) ? bursts : 1000;

    // --only <fila>: solo esa fila (para perfilarla con dotnet-trace).
    public static string? Only { get; set; }

    static async Task RowAsync(string name, int ops, int rounds, Func<Task> call)
    {
        if (Only is not null && Only != name) return;
        // Calentamiento de al menos 3 s: el JIT promueve a Tier1 tras ~100 ms sin compilar nada nuevo, y una fila x100 corta (sola en el
        // proceso) se media entera en Tier0 (el doble de tiempo y CPU).
        long warmUntil = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
        for (int i = 0; i < ops || Stopwatch.GetTimestamp() < warmUntil; i++) await call();
        var micros = new List<double>();
        var bytes = new List<double>();
        var cpu = new List<double>();
        for (int round = 0; round < rounds; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            TimeSpan cpuStart = Environment.CpuUsage.TotalTime;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < ops; i++) await call();
            micros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds / ops);
            cpu.Add((Environment.CpuUsage.TotalTime - cpuStart).TotalMicroseconds / ops);
            bytes.Add((GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)ops);
        }

        micros.Sort();
        bytes.Sort();
        cpu.Sort();
        // cpu: tiempo de CPU del proceso (todos los hilos) por operacion; cpu/us = nucleos ocupados de media.
        Console.WriteLine($"{name,-18} {micros[rounds / 2],10:F1} us {bytes[rounds / 2],12:F0} B {cpu[rounds / 2],10:F1} cpu-us   (us {micros[0]:F1}-{micros[^1]:F1})");
    }
}
