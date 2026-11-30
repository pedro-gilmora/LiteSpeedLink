using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Configuration;

namespace LiteSpeedLink.Benchmarks.Orleans;

/// <summary>
/// Tiempo de failover (<c>--failover [runs]</c>, fuera de BenchmarkDotNet): con una carga ligera (un bucle secuencial sobre otras claves),
/// se mata el host que aloja la clave sondeada y se mide desde la muerte hasta el primer Ok de una llamada a esa clave empezada despues.
/// <list type="bullet">
/// <item>LSL: 3 hosts (R = 3, TLS mutuo, <c>RaftOptions</c> por defecto); muere el lider de la particion de la clave (su nodo
/// se libera sin traspaso). La llamada medida es <c>[Durable]</c>: necesita un lider nuevo y un commit.</item>
/// <item>Orleans: 2 silos con clustering de desarrollo (primario en el proceso, el segundo en un proceso hijo); muere el hijo, que aloja
/// el grain sondeado (<c>Process.Kill</c>: sin aviso a la membresia). Dos series: membresia por defecto y afinada
/// (<see cref="OrleansSilos.Tune"/>: <c>ProbeTimeout</c> 1 s, <c>NumMissedProbesLimit</c> 2), para no comparar solo valores por defecto.</item>
/// </list>
/// </summary>
public static partial class FailoverScenario
{
    public static async Task RunAsync(int runs, bool lslOnly = false)
    {
        var raft = new SourceCrafter.LiteSpeedLink.Raft.RaftOptions();
        Console.WriteLine($"LSL Raft defaults: election {raft.ElectionTimeoutMinMs}-{raft.ElectionTimeoutMaxMs} ms, heartbeat {raft.HeartbeatIntervalMs} ms, lease margin {raft.LeaseMarginMs} ms");
        var lsl = new List<double>();
        for (int run = 0; run < runs; run++)
        {
            lsl.Add(await LslOnceAsync());
            Console.WriteLine($"LSL run {run + 1}: {lsl[^1]:F0} ms");
        }

        if (lslOnly)
        {
            Console.WriteLine($"Failover median of {runs}: LSL {Median(lsl):F0} ms [{string.Join(", ", lsl.Select(v => v.ToString("F0")))}]");
            return;
        }

        var m = new ClusterMembershipOptions();
        Console.WriteLine($"Orleans membership defaults: ProbeTimeout {m.ProbeTimeout}, NumMissedProbesLimit {m.NumMissedProbesLimit}, NumProbedSilos {m.NumProbedSilos}, "
            + $"NumVotesForDeathDeclaration {m.NumVotesForDeathDeclaration}, DeathVoteExpirationTimeout {m.DeathVoteExpirationTimeout}, TableRefreshTimeout {m.TableRefreshTimeout}, "
            + $"IAmAliveTablePublishTimeout {m.IAmAliveTablePublishTimeout}, EnableIndirectProbes {m.EnableIndirectProbes}; client ResponseTimeout {new ClientMessagingOptions().ResponseTimeout}");
        var orleans = new List<double>();
        for (int run = 0; run < runs; run++)
        {
            orleans.Add(await OrleansOnceAsync(tuned: false));
            Console.WriteLine($"Orleans run {run + 1}: {orleans[^1]:F0} ms");
        }

        var t = new ClusterMembershipOptions();
        OrleansSilos.Tune(t);
        Console.WriteLine($"Orleans tuned: ProbeTimeout {t.ProbeTimeout}, NumMissedProbesLimit {t.NumMissedProbesLimit} (rest as defaults)");
        var tuned = new List<double>();
        for (int run = 0; run < runs; run++)
        {
            tuned.Add(await OrleansOnceAsync(tuned: true));
            Console.WriteLine($"Orleans tuned run {run + 1}: {tuned[^1]:F0} ms");
        }

        Console.WriteLine($"Failover median of {runs}: LSL {Median(lsl):F0} ms [{string.Join(", ", lsl.Select(v => v.ToString("F0")))}], "
            + $"Orleans {Median(orleans):F0} ms [{string.Join(", ", orleans.Select(v => v.ToString("F0")))}], "
            + $"Orleans tuned {Median(tuned):F0} ms [{string.Join(", ", tuned.Select(v => v.ToString("F0")))}]");
    }

    /// <summary>
    /// Parada planificada (<c>--handoff [runs]</c>): lo mismo que el failover de LSL, pero el host lider se para con handoff (spec 6.8) en
    /// vez de caer. Se intercala con caidas (<c>--failover</c> sin handoff) en el mismo proceso para comparar en las mismas condiciones.
    /// </summary>
    public static async Task RunHandoffAsync(int runs)
    {
        var planned = new List<double>();
        var crash = new List<double>();
        for (int run = 0; run < runs; run++)
        {
            planned.Add(await LslOnceAsync(handoff: true));
            crash.Add(await LslOnceAsync(handoff: false));
            Console.WriteLine($"run {run + 1}: handoff {planned[^1]:F1} ms, crash {crash[^1]:F0} ms");
        }

        Console.WriteLine($"Median of {runs}: handoff {Median(planned):F1} ms (max {planned.Max():F1}) [{string.Join(", ", planned.Select(v => v.ToString("F1")))}], "
            + $"crash {Median(crash):F0} ms (max {crash.Max():F0}) [{string.Join(", ", crash.Select(v => v.ToString("F0")))}]");
    }

    internal static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    static async Task<double> LslOnceAsync(bool handoff = false)
    {
        await using var cluster = LslGrainsCluster.Start(handoff);
        var probe = cluster.Link.FailoverProbe;
        await probe.AddAndGetAsync(0, 1);

        // Una sola particion: su lider es el unico host que lidera algo.
        int leader = -1;
        for (long deadline = Environment.TickCount64 + 30_000; leader < 0; await Task.Delay(10))
        {
            int[] led = [.. Enumerable.Range(0, cluster.Hosts.Length).Where(i => cluster.Hosts[i]!.GrainsNode!.LedPartitions == 1)];
            if (led.Length == 1) leader = led[0];
            else if (Environment.TickCount64 > deadline) throw new TimeoutException("No single leader for the probe partition.");
        }

        return await MeasureAsync(
            light: key => probe.AddAsync(key, 1).AsTask(),
            kill: () => cluster.KillAsync(leader),
            call: () => probe.AddAndGetAsync(0, 1).AsTask());
    }

    static async Task<double> OrleansOnceAsync(bool tuned)
    {
        int silo1 = OrleansSilos.FreePort(), gateway1 = OrleansSilos.FreePort(), silo2 = OrleansSilos.FreePort(), gateway2 = OrleansSilos.FreePort();
        using IHost primary = await OrleansSilos.StartSiloAsync(silo1, gateway1, tuned: tuned);
        using Process child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--silo {silo2} {gateway2} {silo1}{(tuned ? " tuned" : "")}") { RedirectStandardOutput = true, UseShellExecute = false })!;
        try
        {
            while (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) is { } line && line != "READY")
            {
            }

            if (child.HasExited) throw new InvalidOperationException("The second silo exited before it was ready.");

            using IHost clientHost = await OrleansSilos.StartClientAsync(gateway1, gateway2);
            var client = clientHost.Services.GetRequiredService<IClusterClient>();
            var management = client.GetGrain<IManagementGrain>(0);
            for (long deadline = Environment.TickCount64 + 60_000; (await management.GetHosts(onlyActive: true)).Count < 2; await Task.Delay(50))
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException("The second silo never joined.");
            }

            // Una clave alojada en el silo que va a morir (colocacion por defecto de Orleans).
            long key = 0;
            while (await client.GetGrain<IProbeGrain>(key).SiloPort() != silo2) key++;

            IProbeGrain probe = client.GetGrain<IProbeGrain>(key);
            double ms = await MeasureAsync(
                light: other => client.GetGrain<IProbeGrain>(key + 1 + other).SiloPort().AsTask(),
                kill: () =>
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                    return Task.CompletedTask;
                },
                call: () => probe.SiloPort().AsTask());

            await clientHost.StopAsync();
            await primary.StopAsync();
            return ms;
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    // Carga ligera: un bucle secuencial sobre 7 claves distintas de la sondeada (sus fallos se ignoran). Tras 500 ms se mata el host y se
    // repite la llamada a la clave sondeada hasta el primer Ok; el tiempo cuenta desde el inicio de la muerte.
    internal static async Task<double> MeasureAsync(Func<long, Task> light, Func<Task> kill, Func<Task> call)
    {
        // FAILOVER_TRACE=1: cada intento fallido (carga ligera y llamada medida), cuando termino y por que, para explicar un tiempo.
        bool trace = Environment.GetEnvironmentVariable("FAILOVER_TRACE") == "1";
        var clock = new Stopwatch();
        using var stop = new CancellationTokenSource();
        Task load = Task.Run(async () =>
        {
            for (long i = 0; !stop.IsCancellationRequested; i++)
            {
                double start = clock.Elapsed.TotalMilliseconds;
                try
                {
                    await light(1 + i % 7);
                }
                catch (Exception e)
                {
                    if (trace) Console.WriteLine($"  light failed started {start,8:F1} ms, ended {clock.Elapsed.TotalMilliseconds,8:F1} ms: {e.GetType().Name}: {e.Message}");
                }
            }
        });

        await Task.Delay(500);
        clock.Start();
        await kill();
        while (true)
        {
            double start = clock.Elapsed.TotalMilliseconds;
            try
            {
                await call();
                if (trace) Console.WriteLine($"  ok      started {start,8:F1} ms, ended {clock.Elapsed.TotalMilliseconds,8:F1} ms");
                break;
            }
            catch (Exception e)
            {
                if (trace) Console.WriteLine($"  failed  started {start,8:F1} ms, ended {clock.Elapsed.TotalMilliseconds,8:F1} ms: {e.GetType().Name}: {e.Message}");
                await Task.Yield();
            }
        }

        double ms = clock.Elapsed.TotalMilliseconds;
        stop.Cancel();
        await load;
        return ms;
    }

    /// <summary>Proceso hijo (<c>--silo siloPort gatewayPort primarySiloPort [tuned]</c>): un silo que se une al primario y espera a que lo maten.</summary>
    public static async Task RunSiloAsync(int siloPort, int gatewayPort, int primarySiloPort, bool tuned)
    {
        using IHost silo = await OrleansSilos.StartSiloAsync(siloPort, gatewayPort, primarySiloPort, tuned);
        Console.WriteLine("READY");
        await Task.Delay(Timeout.Infinite);
    }
}
