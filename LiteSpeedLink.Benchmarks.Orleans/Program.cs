using BenchmarkDotNet.Running;
using LiteSpeedLink.Benchmarks;
using LiteSpeedLink.Benchmarks.Orleans;

// --check: solo arranca, valida cada fila una vez y sale. --fast: arnes rapido (asignaciones fiables, tiempos no).
// --failover [runs] [lsl]: tiempo de failover LSL replicado frente a Orleans de 2 silos, por defecto y afinado (mediana; 5 por defecto;
// lsl: solo LSL). --silo: proceso hijo de --failover.
// --probe [rounds]: filas LSL replicadas fuera de BDN (us y B por llamada, mediana; 9 por defecto) para medir antes y despues de un cambio.
// El resto va a BenchmarkDotNet.
if (args.Contains("--check"))
{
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

var rest = args.Where(a => a != "--fast").ToArray();
BenchmarkSwitcher.FromTypes([typeof(OrleansComparisonBenchmarks), typeof(ReplicatedComparisonBenchmarks)])
    .Run(rest.Length == 0 ? ["--filter", "*"] : rest, args.Contains("--fast") ? HarnessConfig.Fast : HarnessConfig.Instance);
return 0;
