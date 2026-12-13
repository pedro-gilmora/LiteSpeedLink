using BenchmarkDotNet.Running;
using LiteSpeedLink.Benchmarks;
using LiteSpeedLink.Benchmarks.Orleans;

// --check: solo arranca, valida cada fila una vez y sale. --fast: arnes rapido (asignaciones fiables, tiempos no).
// --failover [runs] [lsl]: tiempo de failover LSL replicado frente a Orleans de 2 silos, por defecto y afinado (mediana; 5 por defecto;
// lsl: solo LSL). --silo: proceso hijo de --failover.
// --alloc [calls]: tipos que mas asignan en Lsl_Input (muestreo de GCAllocationTick).
// --alloc-stream [calls]: lo mismo para publicar y entregar un evento.
// --alloc-placed [calls]: lo mismo para la llamada colocada de la paridad D (PLACED_TIMEOUT_MS fija su plazo, -1 sin plazo; HOST_SILENCE_MS la
// vigilancia de silencio del cliente, 0 la desactiva).
// --probe-freeze [ms]: host medio abierto: suspende el host replicado que mas lidera esos ms bajo carga (Windows) y mide la recuperacion.
// --probe-split [rounds] [pinned] [latency]: hosts replicados y silo en procesos hijos. Con latency: PROBE_BURSTS rafagas por fila,
// PROBE_AGAIN=N repite N veces la fila final de Input y PROBE_FULLGC=1 imprime la memoria viva de cada host tras un GC completo (fugas).
// --idle [seconds]: cluster replicado de las filas con 1024 particiones vivas y sin carga (elementos de trabajo y CPU por segundo).
// --probe [rounds]: filas LSL replicadas fuera de BDN (us y B por llamada, mediana; 9 por defecto) para medir antes y despues de un cambio.
// --probe-stream [rounds]: latencia y asignaciones de publicar y entregar un evento a un suscriptor.
// --probe-latency [bursts]: p50/p90/p99/p99.9 de cada llamada con 1 y 100 en vuelo (replicadas y paridad D), LSL y Orleans.
// --check-stream: comprueba la fila de publicacion y entrega de eventos sin ejecutar BenchmarkDotNet.
// --parity-failover [runs] [series...]: failover de la paridad A-F (FailoverScenario.Parity.cs); --parity-silo, --parity-lsl-host y
// --parity-replicated-host: sus procesos hijos. --check-parity: como --check, solo la paridad.
// --launches N: el job de HarnessConfig con N procesos por fila (el mismo a los dos lados) y columna de mediana (filas E).
// El resto va a BenchmarkDotNet.
if (args.Contains("--check-stream"))
{
    var streams = new StreamPublicationBenchmarks();
    await streams.Setup();
    try
    {
        for (int i = 0; i < 3; i++) await streams.Lsl_Publish();
        Console.WriteLine("OK: stream publication.");
    }
    finally
    {
        await streams.Cleanup();
    }
    return 0;
}

if (args.Contains("--check") || args.Contains("--check-parity"))
{
    foreach (ParityBenchmarks p in new ParityBenchmarks[] { new ParityA_OneHost(), new ParityB_OneHostMtls(), new ParityC_ThreeHosts(), new ParityD_ThreeHostsMtls(), new ParityE_Redis(), new ParityE_Postgres() })
    {
        await p.CheckAsync();
        Console.WriteLine($"OK: {p.GetType().Name}");
    }

    if (args.Contains("--check-parity")) return 0;
    var b = new OrleansComparisonBenchmarks();
    await b.Setup();
    await b.Cleanup();
    var r = new ReplicatedComparisonBenchmarks();
    await r.Setup();
    await r.Cleanup();
    Console.WriteLine("OK: every row returns the expected result.");
    return 0;
}

if (args is ["--silo", var siloPort, var gatewayPort, var primaryPort, ..])
{
    await FailoverScenario.RunSiloAsync(int.Parse(siloPort), int.Parse(gatewayPort), int.Parse(primaryPort), args.Contains("tuned"));
    return 0;
}

switch (args.FirstOrDefault())
{
    case "--parity-silo":
        await OrleansParityCluster.RunSiloAsync(args);
        return 0;
    case "--parity-lsl-host":
        await LslParityCluster.RunHostAsync(args);
        return 0;
    case "--parity-replicated-host":
        await FailoverScenario.RunReplicatedHostAsync(args);
        return 0;
    case "--parity-failover":
        await FailoverScenario.RunParityAsync(args.Length > 1 && int.TryParse(args[1], out int runs) ? runs : 5, [.. args.Skip(1).Where(a => !int.TryParse(a, out _))]);
        return 0;
}

if (args.Length > 0 && args[0] == "--alloc")
{
    await Probe.AllocAsync(args.Length > 1 ? int.Parse(args[1]) : 50_000);
    return 0;
}

if (args.Length > 0 && args[0] == "--alloc-placed")
{
    await Probe.PlacedAllocAsync(args.Length > 1 ? int.Parse(args[1]) : 50_000);
    return 0;
}

if (args.Length > 0 && args[0] == "--alloc-stream")
{
    await Probe.StreamAllocAsync(args.Length > 1 ? int.Parse(args[1]) : 50_000);
    return 0;
}

if (args.Length > 0 && args[0] == "--idle")
{
    await Probe.IdleAsync(args.Length > 1 ? int.Parse(args[1]) : 10);
    return 0;
}

// --only <fila>: las sondas solo miden (y montan, si pueden) esa fila.
int onlyAt = Array.IndexOf(args, "--only");
if (onlyAt > 0) Probe.Only = args[onlyAt + 1];

if (args.Length > 0 && args[0] == "--probe-parity")
{
    await Probe.ParityAsync(args.Length > 1 ? int.Parse(args[1]) : 9);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-split")
{
    Probe.SplitLatency = args.Contains("latency");
    await Probe.SplitAsync(args.Length > 1 && int.TryParse(args[1], out int splitRounds) ? splitRounds : 9, args.Contains("pinned"));
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-freeze")
{
    await Probe.FreezeAsync(args.Length > 1 ? int.Parse(args[1]) : 8000);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-router")
{
    await Probe.RouterAsync(args.Length > 1 ? int.Parse(args[1]) : 9);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-unary")
{
    await Probe.UnaryAsync(args.Length > 1 ? int.Parse(args[1]) : 9);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-latency")
{
    await Probe.LatencyAsync(args.Length > 1 && int.TryParse(args[1], out int latencyBursts) ? latencyBursts : 1000);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe")
{
    await Probe.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 9, orleans: args.Contains("--orleans"));
    return 0;
}

if (args.Length > 0 && args[0] == "--probe-stream")
{
    await Probe.StreamAsync(args.Length > 1 ? int.Parse(args[1]) : 9);
    return 0;
}

if (args.Length > 0 && args[0] == "--failover")
{
    await FailoverScenario.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 5, lslOnly: args.Contains("lsl"));
    return 0;
}

if (args.Length > 0 && args[0] == "--handoff")
{
    await FailoverScenario.RunHandoffAsync(args.Length > 1 ? int.Parse(args[1]) : 5);
    return 0;
}

int launchesAt = Array.IndexOf(args, "--launches");
int launches = launchesAt >= 0 ? int.Parse(args[launchesAt + 1]) : 1;
var rest = args.Where((a, i) => a != "--fast" && (launchesAt < 0 || (i != launchesAt && i != launchesAt + 1))).ToArray();
BenchmarkSwitcher.FromTypes([typeof(OrleansComparisonBenchmarks), typeof(ReplicatedComparisonBenchmarks), typeof(StreamPublicationBenchmarks), typeof(ParityA_OneHost), typeof(ParityB_OneHostMtls),
        typeof(ParityC_ThreeHosts), typeof(ParityD_ThreeHostsMtls), typeof(ParityE_Redis), typeof(ParityE_Postgres)])
    .Run(rest.Length == 0 ? ["--filter", "*"] : rest, args.Contains("--fast") ? HarnessConfig.Fast : launches > 1 ? HarnessConfig.WithLaunches(launches) : HarnessConfig.Instance);
return 0;
