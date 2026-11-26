using BenchmarkDotNet.Running;
using LiteSpeedLink.Benchmarks;
using LiteSpeedLink.Benchmarks.Orleans;

// --check: solo arranca, valida cada fila una vez y sale. --fast: arnes rapido (asignaciones fiables, tiempos no). El resto va a BenchmarkDotNet.
if (args.Contains("--check"))
{
    var b = new OrleansComparisonBenchmarks();
    await b.Setup();
    await b.Cleanup();
    Console.WriteLine("OK: every row returns the expected result.");
    return 0;
}

var rest = args.Where(a => a != "--fast").ToArray();
BenchmarkSwitcher.FromTypes([typeof(OrleansComparisonBenchmarks)])
    .Run(rest.Length == 0 ? ["--filter", "*"] : rest, args.Contains("--fast") ? HarnessConfig.Fast : HarnessConfig.Instance);
return 0;
