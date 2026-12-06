using System.Diagnostics;
using Orleans.Configuration;
using SourceCrafter.LiteSpeedLink.Grains.Network;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Failover de la paridad (<c>--parity-failover [runs] [series...]</c>, fuera de BenchmarkDotNet): 3 hosts con TLS mutuo, el de la clave
/// sondeada en un proceso hijo que muere con <see cref="Process.Kill()"/> (sin aviso); se mide desde la muerte hasta el primer Ok de una
/// llamada a esa clave empezada despues (<see cref="MeasureAsync"/>: carga ligera sobre otras claves). Mediana de <c>runs</c>.
/// <list type="bullet">
/// <item>D/E (LSL): grains colocados con opciones por defecto (<see cref="GrainsClient.SuspectMs"/>); hosts 0-1 en el proceso, el 2 en el
/// hijo, clave cuyo dueno es el 2. La llamada es la de la fila (E: con <c>WriteStateAsync</c>; el siguiente host lee el estado).</item>
/// <item>F (LSL): <c>Replicas = 3</c>, los 3 hosts en procesos hijos; muere el lider de la particion de la sonda; llamada <c>[Durable]</c>.</item>
/// <item>Orleans D/E: 3 silos (primario y segundo en el proceso, el tercero en el hijo), clave alojada en el hijo; membresia por defecto
/// y afinada (<see cref="OrleansSilos.Tune"/>). F se compara con Orleans E.</item>
/// </list>
/// Series: <c>lsl-d lsl-redis lsl-pg lsl-f orleans-d orleans-redis orleans-pg orleans-d-tuned orleans-redis-tuned orleans-pg-tuned</c>
/// (sin series, todas).
/// </summary>
public static partial class FailoverScenario
{
    const int Victim = 2;

    public static async Task RunParityAsync(int runs, string[] series)
    {
        var all = new (string Name, Func<string, Task<double>> Once)[]
        {
            ("lsl-d", dir => LslPlacedOnceAsync(ParityStore.Memory, dir)),
            ("lsl-redis", dir => LslPlacedOnceAsync(ParityStore.Redis, dir)),
            ("lsl-pg", dir => LslPlacedOnceAsync(ParityStore.Postgres, dir)),
            ("lsl-f", LslReplicatedOnceAsync),
            ("orleans-d", dir => OrleansParityOnceAsync(ParityStore.Memory, tuned: false, dir)),
            ("orleans-redis", dir => OrleansParityOnceAsync(ParityStore.Redis, tuned: false, dir)),
            ("orleans-pg", dir => OrleansParityOnceAsync(ParityStore.Postgres, tuned: false, dir)),
            ("orleans-d-tuned", dir => OrleansParityOnceAsync(ParityStore.Memory, tuned: true, dir)),
            ("orleans-redis-tuned", dir => OrleansParityOnceAsync(ParityStore.Redis, tuned: true, dir)),
            ("orleans-pg-tuned", dir => OrleansParityOnceAsync(ParityStore.Postgres, tuned: true, dir)),
        };

        var raft = new SourceCrafter.LiteSpeedLink.Raft.RaftOptions();
        var m = new ClusterMembershipOptions();
        var t = new ClusterMembershipOptions();
        OrleansSilos.Tune(t);
        Console.WriteLine($"LSL placed: GrainsClient.SuspectMs default 2000 ms, Grains.ConnectTimeoutMs default {GrainsOptions.DefaultConnectTimeoutMs} ms (no membership). LSL Raft (F): election {raft.ElectionTimeoutMinMs}-{raft.ElectionTimeoutMaxMs} ms, heartbeat {raft.HeartbeatIntervalMs} ms");
        Console.WriteLine($"Orleans membership defaults: ProbeTimeout {m.ProbeTimeout}, NumMissedProbesLimit {m.NumMissedProbesLimit}, NumVotesForDeathDeclaration {m.NumVotesForDeathDeclaration}, "
            + $"TableRefreshTimeout {m.TableRefreshTimeout}; tuned: ProbeTimeout {t.ProbeTimeout}, NumMissedProbesLimit {t.NumMissedProbesLimit}; client ResponseTimeout {new ClientMessagingOptions().ResponseTimeout}");

        string certDir = ParityCerts.Shared.Export();
        var summary = new List<string>();
        try
        {
            foreach (var (name, once) in all)
            {
                if (series.Length > 0 && !series.Contains(name)) continue;
                var values = new List<double>();
                for (int run = 0; run < runs; run++)
                {
                    values.Add(await once(certDir));
                    Console.WriteLine($"{name} run {run + 1}: {values[^1]:F0} ms");
                }

                summary.Add($"{name,-20} median {Median(values),7:F0} ms  [{string.Join(", ", values.Select(v => v.ToString("F0")))}]");
            }
        }
        finally
        {
            Directory.Delete(certDir, recursive: true);
        }

        Console.WriteLine($"Failover median of {runs}:");
        foreach (string line in summary) Console.WriteLine(line);
    }

    static async Task<double> LslPlacedOnceAsync(ParityStore store, string certDir)
    {
        await using LslParityCluster cluster = await LslParityCluster.StartAsync(store, childIndex: Victim, certDir);
        (string contract, Func<long, Task<long>> add) = store switch
        {
            ParityStore.Redis => (typeof(IParityRedisCounter).FullName!, (Func<long, Task<long>>)(k => cluster.Link.ParityRedisCounter.AddAsync(k, 1).AsTask())),
            ParityStore.Postgres => (typeof(IParityPgCounter).FullName!, k => cluster.Link.ParityPgCounter.AddAsync(k, 1).AsTask()),
            _ => (typeof(IParityCounter).FullName!, k => cluster.Link.ParityCounter.AddAsync(k, 1).AsTask()),
        };

        long key = 0;
        while (cluster.OwnerOf(contract, key) != Victim) key++;
        ParityBenchmarks.Positive(await add(key));

        return await MeasureAsync(
            light: other => add(key + 1 + other),
            kill: () =>
            {
                cluster.KillChild();
                return Task.CompletedTask;
            },
            call: () => add(key));
    }

    static async Task<double> OrleansParityOnceAsync(ParityStore store, bool tuned, string certDir)
    {
        await using OrleansParityCluster cluster = await OrleansParityCluster.StartAsync(silos: 3, tls: true, store, tuned, lastInChild: true, certDir);
        IClusterClient client = cluster.Client;
        (Func<long, Task<long>> add, Func<long, Task<int>> where) = store switch
        {
            ParityStore.Redis => ((Func<long, Task<long>>)(k => client.GetGrain<IParityRedisGrain>(k).Add(1).AsTask()), (Func<long, Task<int>>)(k => client.GetGrain<IParityRedisGrain>(k).SiloPort().AsTask())),
            ParityStore.Postgres => (k => client.GetGrain<IParityPgGrain>(k).Add(1).AsTask(), k => client.GetGrain<IParityPgGrain>(k).SiloPort().AsTask()),
            _ => (k => client.GetGrain<IParityGrain>(k).Add(1).AsTask(), k => client.GetGrain<IParityGrain>(k).SiloPort().AsTask()),
        };

        // Una clave alojada en el silo que va a morir (colocacion por defecto de Orleans).
        long key = 0;
        while (await where(key) != cluster.ChildSiloPort) key++;
        ParityBenchmarks.Positive(await add(key));

        return await MeasureAsync(
            light: other => add(key + 1 + other),
            kill: () =>
            {
                cluster.KillChild();
                return Task.CompletedTask;
            },
            call: () => add(key));
    }

    // F: los 3 hosts replicados en procesos hijos (el lider de la sonda puede ser cualquiera); el cliente en este proceso.
    static async Task<double> LslReplicatedOnceAsync(string certDir)
    {
        ParityCerts certs = ParityCerts.Shared;
        string root = Path.Combine(AppContext.BaseDirectory, "parity-state", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string[] addresses = [.. Enumerable.Range(0, ParityCerts.HostCount).Select(i => $"{ParityCerts.Ip(i)}:{LslParityCluster.FreePort(ParityCerts.Ip(i))}")];
        var children = new List<(Process Child, string Ready)>();
        GrainsClient? grains = null;
        LslReplicatedRemote? link = null;
        try
        {
            for (int i = 0; i < addresses.Length; i++)
                children.Add(await ChildProcess.StartAsync($"--parity-replicated-host {i} {certDir} {Path.Combine(root, $"host-{i}.state")} {string.Join(' ', addresses)}"));

            grains = GrainsClient.Create(new GrainsOptions { Epoch = 1, Hosts = [.. addresses.Select(a => new GrainsHostEntry { Address = a })] }, certs.Client, certs.Ca);
            // El listener LSL de los hosts no se usa (la sonda es replicada); el puerto es el del primero.
            link = new LslReplicatedRemote("127.0.0.1", int.Parse(children[0].Ready.Split(' ')[1])) { Grains = grains };
            var probe = link.FailoverProbe;
            ParityBenchmarks.Positive(await probe.AddAndGetAsync(0, 1));

            // Una sola particion: su lider es el unico hijo que lidera algo.
            int leader = -1;
            for (long deadline = Environment.TickCount64 + 30_000; leader < 0; await Task.Delay(10))
            {
                int[] led = [.. Enumerable.Range(0, children.Count).Where(i => Ask(children[i].Child, "led") == "1")];
                if (led.Length == 1) leader = led[0];
                else if (Environment.TickCount64 > deadline) throw new TimeoutException("No single leader for the probe partition.");
            }

            return await MeasureAsync(
                light: key => probe.AddAsync(key, 1).AsTask(),
                kill: () =>
                {
                    children[leader].Child.Kill(entireProcessTree: true);
                    children[leader].Child.WaitForExit();
                    return Task.CompletedTask;
                },
                call: () => probe.AddAndGetAsync(0, 1).AsTask());
        }
        finally
        {
            if (link is not null) await link.DisposeAsync();
            if (grains is not null) await grains.DisposeAsync();
            foreach (var (child, _) in children)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                child.WaitForExit();
                child.Dispose();
            }

            Directory.Delete(root, recursive: true);
        }
    }

    internal static string? Ask(Process child, string question)
    {
        child.StandardInput.WriteLine(question);
        child.StandardInput.Flush();
        return child.StandardOutput.ReadLine();
    }

    /// <summary>
    /// Proceso hijo (<c>--parity-replicated-host index certDir statePath addr0 addr1 addr2</c>): un host replicado; responde por la entrada
    /// estandar a <c>led</c> con sus particiones lideradas.
    /// </summary>
    public static async Task RunReplicatedHostAsync(string[] args)
    {
        int self = int.Parse(args[1]);
        ParityCerts certs = ParityCerts.Load(args[2]);
        var options = new GrainsOptions { Epoch = 1, Self = self, StatePath = args[3], Hosts = [.. args[4..].Select(a => new GrainsHostEntry { Address = a })] };
        ReplicatedBenchHost.Next = new GrainsSetup(options, certs.Hosts[self], certs.Ca);
        var listener = ReplicatedBenchHost.Start(0);
        ReplicatedBenchHost host = ReplicatedBenchHost.Last ?? throw new InvalidOperationException("The host did not start.");
        Console.WriteLine($"READY {((System.Net.IPEndPoint)listener.LocalEndpoint).Port}");
        using var gc = new GcWatch();
        while (await Console.In.ReadLineAsync() is { } line)
            if (line == "led") Console.WriteLine(host.GrainsNode?.LedPartitions ?? -1);
            else if (line == "gc") Console.WriteLine(gc.TakeReport());
            else if (line == "full")
            {
                // Memoria viva tras un GC completo: lo que sobrevive entre filas (una fuga crece de fila en fila).
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Console.WriteLine($"live {GC.GetTotalMemory(forceFullCollection: true) / 1024} KB");
            }
    }
}

/// <summary>
/// GCs del proceso desde el ultimo <see cref="TakeReport"/>: colecciones por generacion, pausa total (exacta) y maxima, y KB promovidos por GC
/// (muestreados cada ~1 ms: dos GCs en la misma muestra cuentan como una para el maximo y lo promovido).
/// </summary>
public sealed class GcWatch : IDisposable
{
    readonly Thread _poller;
    volatile bool _stopped;
    readonly Lock _lock = new();
    long _lastIndex = GC.GetGCMemoryInfo(GCKind.Any).Index, _promoted, _sampled;
    double _maxPause;
    int _gen0 = GC.CollectionCount(0), _gen1 = GC.CollectionCount(1), _gen2 = GC.CollectionCount(2);
    TimeSpan _paused = GC.GetTotalPauseDuration();

    public GcWatch()
    {
        _poller = new Thread(Poll) { IsBackground = true, Name = "gc-watch" };
        _poller.Start();
    }

    void Poll()
    {
        while (!_stopped)
        {
            GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
            lock (_lock)
            {
                if (info.Index != _lastIndex)
                {
                    _lastIndex = info.Index;
                    _sampled++;
                    _promoted += info.PromotedBytes;
                    _maxPause = Math.Max(_maxPause, info.PauseDurations[0].TotalMilliseconds);
                }
            }

            Thread.Sleep(1);
        }
    }

    public string TakeReport()
    {
        lock (_lock)
        {
            int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            TimeSpan paused = GC.GetTotalPauseDuration();
            string report = $"gc {gen0 - _gen0}/{gen1 - _gen1}/{gen2 - _gen2} pausa {(paused - _paused).TotalMilliseconds:F0} ms (max {_maxPause:F1} ms, promovido {(_sampled == 0 ? 0 : _promoted / _sampled / 1024)} KB/gc, heap {GC.GetGCMemoryInfo(GCKind.Any).HeapSizeBytes / (1024 * 1024)} MB)";
            (_gen0, _gen1, _gen2, _paused, _maxPause, _promoted, _sampled) = (gen0, gen1, gen2, paused, 0, 0, 0);
            return report;
        }
    }

    public void Dispose() => _stopped = true;
}
