using BenchmarkDotNet.Running;
using LiteSpeedLink.Benchmarks;
using LiteSpeedLink.Benchmarks.Orleans;

// --check: solo arranca, valida cada fila una vez y sale. --fast: arnes rapido (asignaciones fiables, tiempos no).
// --failover [runs] [lsl]: tiempo de failover LSL replicado frente a Orleans de 2 silos, por defecto y afinado (mediana; 5 por defecto;
// lsl: solo LSL). --silo: proceso hijo de --failover.
// --alloc [calls]: tipos que mas asignan en Lsl_Input (muestreo de GCAllocationTick).
// --idle [seconds]: cluster replicado de las filas con 1024 particiones vivas y sin carga (elementos de trabajo y CPU por segundo).
// --probe [rounds]: filas LSL replicadas fuera de BDN (us y B por llamada, mediana; 9 por defecto) para medir antes y despues de un cambio.
// --parity-failover [runs] [series...]: failover de la paridad A-F (FailoverScenario.Parity.cs); --parity-silo, --parity-lsl-host y
// --parity-replicated-host: sus procesos hijos. --check-parity: como --check, solo la paridad.
// --launches N: el job de HarnessConfig con N procesos por fila (el mismo a los dos lados) y columna de mediana (filas E).
// El resto va a BenchmarkDotNet.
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

if (args.Length > 0 && args[0] == "--idle")
{
    await Probe.IdleAsync(args.Length > 1 ? int.Parse(args[1]) : 10);
    return 0;
}

if (args.Length > 0 && args[0] == "--probe")
{
    await Probe.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 9);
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
BenchmarkSwitcher.FromTypes([typeof(OrleansComparisonBenchmarks), typeof(ReplicatedComparisonBenchmarks), typeof(ParityA_OneHost), typeof(ParityB_OneHostMtls),
        typeof(ParityC_ThreeHosts), typeof(ParityD_ThreeHostsMtls), typeof(ParityE_Redis), typeof(ParityE_Postgres)])
    .Run(rest.Length == 0 ? ["--filter", "*"] : rest, args.Contains("--fast") ? HarnessConfig.Fast : launches > 1 ? HarnessConfig.WithLaunches(launches) : HarnessConfig.Instance);
return 0;
