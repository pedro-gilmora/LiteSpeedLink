using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

using LiteSpeedLink.Grains.Chaos;
using LiteSpeedLink.Tests;

using MemoryPack;

using SourceCrafter.DependencyInjection.Attributes;
using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Network;
using SourceCrafter.LiteSpeedLink.Raft;

// Prueba de caos con contabilidad (chaos.ps1 la orquesta en contenedores). Modos:
//   certs <dir>                                              CA, los tres hosts y el cliente (PFX sin clave)
//   host <i> <certs> <data>                                  host generado i (10.77.0.11-13:5000) hasta SIGTERM
//   driver <certs> <seconds> <workers> <accounts> <seed> <report>
//   load <certs> <seconds> <rate> <customers> <hot> <seed> <report>   (prueba 4: pagos/s en lazo abierto)
// El driver mueve importes entre cuentas (dos [Durable] por transferencia: cargo y abono) mientras chaos.ps1 rompe el cluster, y al final
// lee cada cuenta: saldo, legs aplicadas y pliegue (suma de un hash de cada leg, independiente del orden) deben ser exactamente los de las
// legs emitidas. Una leg perdida o repetida cambia la cuenta y el pliegue; la suma de saldos tiene que ser 0. LEDGER_PAD_BYTES (hosts):
// relleno del estado de cada cuenta (el estado viaja entero en cada escritura replicada).
return args.Length > 0 ? args[0] switch
{
    "certs" => Certs(args[1]),
    "host" => await HostAsync(int.Parse(args[1]), args[2], args[3]),
    "driver" => await DriverAsync(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]), args[6]),
    "load" => await LoadAsync(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6]), args[7]),
    _ => Usage(),
} : Usage();

static int Usage()
{
    Console.Error.WriteLine("usage: certs <dir> | host <i> <certs> <data> | driver <certs> <seconds> <workers> <accounts> <seed> <report> "
        + "| load <certs> <seconds> <rate> <customers> <hot> <seed> <report>");
    return 2;
}

static int Certs(string dir)
{
    Directory.CreateDirectory(dir);
    var ca = TestCertificates.CreateAuthority("CN=Grains Chaos CA");
    Save(dir, "ca", ca);
    for (int i = 0; i < Cluster.Hosts; i++) Save(dir, $"host-{i}", TestCertificates.CreateLeaf(ca, $"host-{i}", Cluster.Ip(i)));
    Save(dir, "client", TestCertificates.CreateClient(ca, "client", "grains-client"));
    Console.WriteLine("certs written to " + dir);
    return 0;

    static void Save(string dir, string name, X509Certificate2 cert) => File.WriteAllBytes(Path.Combine(dir, name + ".pfx"), cert.Export(X509ContentType.Pfx, ""));
}

static async Task<int> HostAsync(int self, string certs, string data)
{
    // CHAOS_ELECTION="min,max,heartbeat" (ms): tiempos de eleccion de Raft distintos de los de por defecto (iguales en los tres hosts).
    RaftOptions? raft = Environment.GetEnvironmentVariable("CHAOS_ELECTION") is { Length: > 0 } election
        && election.Split(',') is [var min, var max, var heartbeat]
        ? new RaftOptions { ElectionTimeoutMinMs = int.Parse(min), ElectionTimeoutMaxMs = int.Parse(max), HeartbeatIntervalMs = int.Parse(heartbeat) }
        : null;
    GrainsOptions options = Cluster.Options(self, data);
    // CHAOS_PEER_WINDOW: Deliver en vuelo por par (GrainsOptions.PeerWindow; los tres hosts igual); 0 o vacio = el valor por defecto.
    if (Environment.GetEnvironmentVariable("CHAOS_PEER_WINDOW") is { Length: > 0 } window && int.Parse(window) is > 0 and var peerWindow) options.PeerWindow = peerWindow;
    ChaosHost.Next = new GrainsSetup(options, Cluster.Load(certs, $"host-{self}"), Cluster.Load(certs, "ca")) { Raft = raft };
    // Puerto LSL por host: en local (sin contenedores) los tres escuchan en la misma maquina. El cliente no lo usa.
    TcpListener listener = ChaosHost.Start(Cluster.LslPort + self);
    var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.TrySetResult(); });
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; stop.TrySetResult(); });
    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} host {self} up ({Cluster.Durability})");

    // Detector de paradas del proceso (GC, la maquina o el contenedor sin CPU): un hilo que duerme 5 ms y apunta su mayor retraso; cada
    // parada de mas de 50 ms se escribe con su hora, para cruzarla con los picos de latencia del driver.
    long stallMax = 0;
    var stalls = new Thread(() =>
    {
        long last = Stopwatch.GetTimestamp();
        while (true)
        {
            Thread.Sleep(5);
            long now = Stopwatch.GetTimestamp(), late = (long)Stopwatch.GetElapsedTime(last, now).TotalMilliseconds - 5;
            last = now;
            if (late > Interlocked.Read(ref stallMax)) Interlocked.Exchange(ref stallMax, late);
            if (late > 50) Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} host {self} stall {late} ms");
        }
    }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "stall-detector" };
    stalls.Start();

    while (!stop.Task.IsCompleted)
    {
        await Task.WhenAny(stop.Task, Task.Delay(10_000));
        if (ChaosHost.Last?.GrainsNode is { } node)
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} host {self} led={node.LedPartitions} live={node.LiveReplicas} rejected={node.RejectedCalls} "
                + $"divergences={node.LogDivergences} fault={node.Fault?.GetType().Name ?? "-"} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} "
                + $"pause={GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms heap={GC.GetTotalMemory(false) >> 20}MB ws={Environment.WorkingSet >> 20}MB "
                + $"disk={DiskBytes(data) >> 20}MB stallMax={Interlocked.Exchange(ref stallMax, 0)}ms");
    }

    listener.Stop();
    await ChaosHost.Last!.StopGrainsAsync();
    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} host {self} stopped");
    return 0;

    // Estado en disco (WAL con sus segmentos preasignados, snapshots, estado duro); un fichero borrado a mitad del recorrido no cuenta.
    static long DiskBytes(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(static file =>
            {
                try { return new FileInfo(file).Length; }
                catch (IOException) { return 0L; }
            });
        }
        catch (IOException)
        {
            return -1;
        }
    }
}

static async Task<int> DriverAsync(string certs, int seconds, int workers, int accounts, int seed, string report)
{
    await using GrainsClient grains = GrainsClient.Create(Cluster.Options(null, null), Cluster.Load(certs, "client"), Cluster.Load(certs, "ca"));
    // El host LSL de la unidad no se usa: sus operaciones van todas al cluster.
    await using var link = new ChaosLink { Grains = grains };
    var ledger = link.LedgerAccount;

    var expected = Enumerable.Range(0, accounts).Select(_ => new Expected()).ToArray();
    var okPerSecond = new int[seconds + 600];
    var failures = new ConcurrentDictionary<string, int>();
    long transfers = 0, ok = 0, abandoned = 0, failed = 0;
    var clock = Stopwatch.StartNew();
    var end = TimeSpan.FromSeconds(seconds);
    const int CallTimeoutMs = 60_000;

    using var progressStop = new CancellationTokenSource();
    Task progress = Task.Run(async () =>
    {
        long last = 0;
        while (!progressStop.IsCancellationRequested)
        {
            try { await Task.Delay(5000, progressStop.Token); } catch (OperationCanceledException) { break; }
            long now = Interlocked.Read(ref ok);
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} t={clock.Elapsed.TotalSeconds:F0}s ok/s={(now - last) / 5} abandoned={Interlocked.Read(ref abandoned)} failed={Interlocked.Read(ref failed)}");
            last = now;
        }
    });

    var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
    {
        var rng = new Random(seed * 1000 + w);
        var latencies = new List<float>();
        while (clock.Elapsed < end)
        {
            int from = rng.Next(accounts), to = rng.Next(accounts - 1);
            if (to >= from) to++;
            long amount = rng.Next(1, 1000), transfer = Interlocked.Increment(ref transfers);
            await Leg(from, transfer, -amount);
            await Leg(to, transfer, amount);
        }

        return latencies;

        async Task Leg(int account, long transfer, long delta)
        {
            // Antes de enviar: toda leg emitida tiene que aplicarse exactamente una vez (una abandonada sigue en el router y se entrega).
            expected[account].Add(transfer, delta);
            long start = Stopwatch.GetTimestamp();
            using var timeout = new CancellationTokenSource(CallTimeoutMs);
            try
            {
                await ledger.ApplyAsync(account, transfer, delta, timeout.Token);
                Interlocked.Increment(ref ok);
                Interlocked.Increment(ref okPerSecond[(int)clock.Elapsed.TotalSeconds]);
                latencies.Add((float)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Interlocked.Increment(ref abandoned);
            }
            catch (Exception e)
            {
                Interlocked.Increment(ref failed);
                failures.AddOrUpdate(e.GetType().Name + ": " + e.Message, 1, static (_, n) => n + 1);
            }
        }
    })).ToArray();

    float[] all = [.. (await Task.WhenAll(tasks)).SelectMany(l => l)];
    double issuing = clock.Elapsed.TotalSeconds;
    progressStop.Cancel();
    await progress;

    var auditClock = Stopwatch.StartNew();
    (List<string> mismatches, long sum, long audited) = await AuditAsync(async (a, t) => await ledger.AuditAsync(a, t), expected, failures, CallTimeoutMs);
    Array.Sort(all);
    float Percentile(double p) => all.Length == 0 ? 0 : all[Math.Min(all.Length - 1, (int)(p * all.Length))];
    int first = Array.FindIndex(okPerSecond, n => n > 0), lastSecond = (int)issuing - 1, longestStall = 0, stall = 0;
    for (int s = Math.Max(first, 0); s <= lastSecond && s < okPerSecond.Length; s++)
    {
        stall = okPerSecond[s] == 0 ? stall + 1 : 0;
        longestStall = Math.Max(longestStall, stall);
    }

    // La carga sigue tras curar los fallos (chaos.ps1 cura antes del final): sin llamadas Ok en los ultimos 10 s el cluster no se recupero.
    int recovered = okPerSecond.Skip(Math.Max(0, lastSecond - 9)).Take(10).Sum();
    bool passed = mismatches.Count == 0 && sum == 0 && audited == accounts && failed == 0 && recovered > 0;
    var result = new
    {
        passed,
        seconds,
        workers,
        accounts,
        seed,
        transfers = Interlocked.Read(ref transfers),
        legsOk = Interlocked.Read(ref ok),
        abandoned = Interlocked.Read(ref abandoned),
        failed = Interlocked.Read(ref failed),
        failures,
        audited,
        auditSeconds = Math.Round(auditClock.Elapsed.TotalSeconds, 1),
        sumOfBalances = sum,
        mismatches,
        okInLast10s = recovered,
        longestStallSeconds = longestStall,
        latencyMs = new { p50 = Percentile(0.50), p99 = Percentile(0.99), p999 = Percentile(0.999), max = all.Length == 0 ? 0 : all[^1] },
        okPerSecond = okPerSecond.Take(lastSecond + 1).ToArray(),
    };
    string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
    await File.WriteAllTextAsync(report, json);
    Console.WriteLine((passed ? "PASS " : "FAIL ") + $"transfers={result.transfers} legsOk={result.legsOk} abandoned={result.abandoned} failed={result.failed} "
        + $"mismatches={mismatches.Count} sum={sum} stall={longestStall}s p99={result.latencyMs.p99:F1}ms max={result.latencyMs.max:F0}ms");
    foreach (string mismatch in mismatches.Take(20)) Console.WriteLine("  " + mismatch);
    return passed ? 0 : 1;
}

// Lectura final: un [Durable] por cuenta, ordenado tras todas las legs de este cliente en esa clave (las abandonadas incluidas).
static async Task<(List<string> Mismatches, long Sum, long Audited)> AuditAsync(Func<int, CancellationToken, Task<LedgerAudit>> read, Expected[] expected,
    ConcurrentDictionary<string, int> failures, int callTimeoutMs)
{
    var mismatches = new List<string>();
    long sum = 0, audited = 0;
    for (int account = 0; account < expected.Length; account++)
    {
        LedgerAudit? audit = null;
        for (int attempt = 0; attempt < 5 && audit is null; attempt++)
        {
            using var timeout = new CancellationTokenSource(callTimeoutMs);
            try { audit = await read(account, timeout.Token); }
            catch (Exception e) { failures.AddOrUpdate("audit " + e.GetType().Name, 1, static (_, n) => n + 1); }
        }

        if (audit is null)
        {
            mismatches.Add($"account {account}: no audit");
            continue;
        }

        audited++;
        sum += audit.Balance;
        Expected want = expected[account];
        if (audit.Balance != want.Balance || audit.Count != want.Count || audit.Fold != want.Fold)
            mismatches.Add($"account {account}: balance {audit.Balance} (want {want.Balance}), legs {audit.Count} (want {want.Count}, "
                + $"{(audit.Count > want.Count ? "duplicated" : audit.Count < want.Count ? "lost" : "same count")}), fold {(audit.Fold == want.Fold ? "ok" : "differs")}");
    }

    return (mismatches, sum, audited);
}

// Prueba 4 (carga con forma de pasarela): pagos a ritmo fijo en lazo abierto (la latencia cuenta desde la hora prevista de cada pago, asi
// que una parada no se esconde por omision coordinada). Cada pago es un cargo a un cliente al azar y un abono a uno de los comercios
// calientes, los dos [Durable]; al final, la misma auditoria que el caos.
static async Task<int> LoadAsync(string certs, int seconds, int rate, int customers, int hot, int seed, string report)
{
    await using GrainsClient grains = GrainsClient.Create(Cluster.Options(null, null), Cluster.Load(certs, "client"), Cluster.Load(certs, "ca"));
    await using var link = new ChaosLink { Grains = grains };
    var ledger = link.LedgerAccount;
    const int CallTimeoutMs = 60_000;

    var expected = Enumerable.Range(0, customers + hot).Select(_ => new Expected()).ToArray();
    var failures = new ConcurrentDictionary<string, int>();
    // Los primeros WarmSeconds (cluster eligiendo lideres, JIT, conexiones) se emiten y se auditan pero no se miden: una pasarela no arranca
    // con su cluster.
    const int WarmSeconds = 10;
    int warm = rate * WarmSeconds, total = warm + rate * seconds, inFlight = 0, peakInFlight = 0;
    var latency = new float[total];
    Array.Fill(latency, float.NaN);
    long paid = 0, abandoned = 0, failed = 0;
    var rng = new Random(seed);
    long start = Stopwatch.GetTimestamp();
    Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} load start (measured from +{WarmSeconds} s)");
    // Pausas de GC del propio driver y el mayor hueco de su bucle de emision, por segundo de hora prevista: un pico de latencia que coincide
    // con uno de los dos es del medidor (o de la maquina), no del cluster.
    var driverPauseMs = new double[WarmSeconds + seconds + 1];
    var driverGapMs = new double[WarmSeconds + seconds + 1];
    double lastPause = GC.GetTotalPauseDuration().TotalMilliseconds, lastLoop = 0;
    int lastSecond = 0;

    for (int issued = 0; issued < total; await Task.Delay(1))
    {
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        if ((int)elapsed < driverGapMs.Length) driverGapMs[(int)elapsed] = Math.Max(driverGapMs[(int)elapsed], (elapsed - lastLoop) * 1000);
        lastLoop = elapsed;
        if ((int)elapsed != lastSecond && lastSecond < driverPauseMs.Length)
        {
            double pause = GC.GetTotalPauseDuration().TotalMilliseconds;
            driverPauseMs[lastSecond] = pause - lastPause;
            (lastPause, lastSecond) = (pause, (int)elapsed);
        }

        int due = (int)Math.Min(total, elapsed * rate);
        for (; issued < due; issued++) _ = Pay(issued, rng.Next(customers), customers + rng.Next(hot), rng.Next(1, 1000));
    }

    while (Volatile.Read(ref inFlight) > 0 && Stopwatch.GetElapsedTime(start).TotalSeconds < WarmSeconds + seconds + CallTimeoutMs / 1000 * 2 + 10) await Task.Delay(50);
    (List<string> mismatches, long sum, long audited) = await AuditAsync(async (a, t) => await ledger.AuditAsync(a, t), expected, failures, CallTimeoutMs);

    float Percentile(float[] sorted, double p) => sorted.Length == 0 ? float.NaN : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
    float[] Measured(int from, int count)
    {
        float[] window = [.. latency.Skip(warm + from).Take(count).Where(static l => !float.IsNaN(l))];
        Array.Sort(window);
        return window;
    }

    float[] done = Measured(0, rate * seconds);
    // p99 y maximo de cada segundo de hora prevista: cuanto dura el efecto de una caida y si los picos son periodicos.
    var bySecond = Enumerable.Range(0, seconds).Select(s => Measured(s * rate, rate)).Select((w, s) => new
    {
        p99 = MathF.Round(Percentile(w, 0.99), 1),
        max = w.Length == 0 ? 0 : MathF.Round(w[^1], 1),
        driverGcMs = Math.Round(driverPauseMs[WarmSeconds + s]),
        driverGapMs = Math.Round(driverGapMs[WarmSeconds + s]),
    }).ToArray();

    bool passed = mismatches.Count == 0 && sum == 0 && audited == expected.Length && failed == 0 && paid == total;
    var result = new
    {
        passed,
        seconds,
        rate,
        customers,
        hot,
        seed,
        payments = total,
        paid,
        abandoned,
        failed,
        failures,
        peakInFlight,
        audited,
        sumOfBalances = sum,
        mismatches,
        latencyMs = new { p50 = Percentile(done, 0.50), p99 = Percentile(done, 0.99), p999 = Percentile(done, 0.999), max = done.Length == 0 ? 0 : done[^1] },
        secondsWithP99Over20ms = bySecond.Count(s => s.p99 > 20),
        failovers = grains.Failovers,
        hostsLost = grains.HostsLost,
        driverGc = new { gen2 = GC.CollectionCount(2), pauseMs = Math.Round(GC.GetTotalPauseDuration().TotalMilliseconds) },
        bySecond,
    };
    string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
    await File.WriteAllTextAsync(report, json);
    Console.WriteLine((passed ? "PASS " : "FAIL ") + $"rate={rate}/s payments={total} paid={paid} abandoned={abandoned} failed={failed} mismatches={mismatches.Count} "
        + $"sum={sum} p50={result.latencyMs.p50:F2}ms p99={result.latencyMs.p99:F2}ms p999={result.latencyMs.p999:F1}ms max={result.latencyMs.max:F0}ms peakInFlight={peakInFlight} "
        + $"failovers={grains.Failovers}");
    foreach (string mismatch in mismatches.Take(20)) Console.WriteLine("  " + mismatch);
    return passed ? 0 : 1;

    async Task Pay(int n, int customer, int merchant, long amount)
    {
        long due = start + (long)((double)n / rate * Stopwatch.Frequency);
        int now = Interlocked.Increment(ref inFlight);
        for (int peak = Volatile.Read(ref peakInFlight); now > peak && Interlocked.CompareExchange(ref peakInFlight, now, peak) != peak; peak = Volatile.Read(ref peakInFlight)) { }
        try
        {
            if (await Leg(customer, n + 1L, -amount) && await Leg(merchant, n + 1L, amount))
            {
                latency[n] = (float)Stopwatch.GetElapsedTime(due).TotalMilliseconds;
                Interlocked.Increment(ref paid);
            }
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    async Task<bool> Leg(int account, long transfer, long delta)
    {
        expected[account].Add(transfer, delta);
        using var timeout = new CancellationTokenSource(CallTimeoutMs);
        try
        {
            await ledger.ApplyAsync(account, transfer, delta, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Interlocked.Increment(ref abandoned);
        }
        catch (Exception e)
        {
            Interlocked.Increment(ref failed);
            failures.AddOrUpdate(e.GetType().Name + ": " + e.Message, 1, static (_, n) => n + 1);
        }

        return false;
    }
}

namespace LiteSpeedLink.Grains.Chaos
{
    static class Cluster
    {
        public const int Hosts = 3, RaftPort = 5000, LslPort = 6000;

#if CHAOS_SYNC
        public const string Durability = "LocalLogSync";
#else
        public const string Durability = "LocalLog";
#endif

        // CHAOS_IP_PREFIX (por defecto la red de chaos.ps1): "127.0.0." para probar el arnes en local sin contenedores.
        public static string Ip(int i) => (Environment.GetEnvironmentVariable("CHAOS_IP_PREFIX") ?? "10.77.0.") + (11 + i);

        public static GrainsOptions Options(int? self, string? data) => new()
        {
            Epoch = 1,
            Self = self,
            StatePath = data is null ? null : Path.Combine(data, "raft.state"),
            Hosts = [.. Enumerable.Range(0, Hosts).Select(i => new GrainsHostEntry { Address = $"{Ip(i)}:{RaftPort}" })],
        };

        public static X509Certificate2 Load(string dir, string name) => X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(dir, name + ".pfx"), "");
    }

    // Lo emitido para una cuenta: saldo, legs y pliegue esperados.
    sealed class Expected
    {
        public long Balance, Count;
        public ulong Fold;

        public void Add(long transfer, long delta)
        {
            lock (this)
            {
                Balance += delta;
                Count++;
                Fold += LedgerAccount.Mix(transfer, delta);
            }
        }
    }

#if CHAOS_SYNC
    [Grain(Replicas = 3, Partitions = 16, Durability = GrainDurability.LocalLogSync)]
#else
    [Grain(Replicas = 3, Partitions = 16)]
#endif
    public interface ILedgerAccount : IServiceUnit
    {
        [Durable] ValueTask<long> Apply([GrainKey] int account, long transfer, long delta);

        [Durable] ValueTask<LedgerAudit> Audit([GrainKey] int account);
    }

    [MemoryPackable]
    public sealed partial class LedgerState
    {
        public long Balance { get; set; }

        public long Count { get; set; }

        public ulong Fold { get; set; }

        public byte[]? Pad { get; set; }
    }

    [MemoryPackable]
    public sealed partial record LedgerAudit(long Balance, long Count, ulong Fold);

    public sealed class LedgerAccount : Grain<LedgerState>, ILedgerAccount
    {
        // splitmix64 de (transferencia, lado): una leg repetida o perdida cambia la suma.
        public static ulong Mix(long transfer, long delta)
        {
            ulong z = (ulong)transfer * 2 + (delta < 0 ? 0UL : 1UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        static readonly int PadBytes = int.TryParse(Environment.GetEnvironmentVariable("LEDGER_PAD_BYTES"), out int pad) ? pad : 0;

        public ValueTask<long> Apply(int account, long transfer, long delta)
        {
            if (PadBytes > 0) State.Pad ??= new byte[PadBytes];
            State.Balance += delta;
            State.Count++;
            State.Fold += Mix(transfer, delta);
            return new(State.Balance);
        }

        public ValueTask<LedgerAudit> Audit(int account) => new(new LedgerAudit(State.Balance, State.Count, State.Fold));
    }

    [ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider(exportTransients: true), Transient<ILedgerAccount, LedgerAccount>]
    public partial class ChaosHost
    {
        internal static GrainsSetup? Next;
        internal static ChaosHost? Last;

        private partial GrainsSetup ConfigureGrains()
        {
            Last = this;
            return Next ?? throw new InvalidOperationException("No setup for this start.");
        }
    }

    [ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ILedgerAccount>, ServiceProvider]
    public sealed partial class ChaosLink;
}
