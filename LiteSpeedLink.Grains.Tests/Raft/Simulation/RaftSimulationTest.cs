using System.Diagnostics;

using FluentAssertions;

using Xunit.Abstractions;

namespace LiteSpeedLink.Grains.Tests;

public class RaftSimulationTest(ITestOutputHelper output)
{
    // RAFT_SIM_SEEDS amplia la barrida (p. ej. 3000) sin tocar el codigo.
    static int SeedCount() =>
        int.TryParse(Environment.GetEnvironmentVariable("RAFT_SIM_SEEDS"), out int seeds) && seeds > 0 ? seeds : 300;

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void SafetyHoldsAcrossSeeds(int voters)
    {
        var results = RunSeeds(SeedCount(), seed => new RaftSimulationSettings(voters, seed));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();
        results.Sum(r => r.Unreachable).Should().BeGreaterThan(0, "the leader-unreachable hook must be exercised");
        results.Sum(r => r.TimeoutNow).Should().BeGreaterThan(0, "leadership transfers must be exercised");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void LivenessAfterHealing(int voters)
    {
        var results = RunSeeds(50, seed => new RaftSimulationSettings(voters, seed, DurationMs: 60_000, FaultsUntilMs: 40_000));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();
        results.Where(r => r.LivenessFailure is not null).Select(r => r.LivenessFailure).Take(5).Should().BeEmpty();
    }

    // P4a: 3 votantes de arranque en 5 nodos; el lider cambia la membresia al azar entre los fallos.
    [Fact]
    public void MembershipChangesKeepSafetyAcrossSeeds()
    {
        var results = RunSeeds(SeedCount(), seed => new RaftSimulationSettings(3, seed, Pool: 5));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();
        results.Sum(r => r.ConfigChanges).Should().BeGreaterThan(results.Length * 2, "membership changes must be exercised");
    }

    [Fact]
    public void MembershipChangesKeepLivenessAfterHealing()
    {
        var results = RunSeeds(300, seed => new RaftSimulationSettings(3, seed, DurationMs: 60_000, FaultsUntilMs: 40_000, Pool: 5));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();
        results.Where(r => r.LivenessFailure is not null).Select(r => r.LivenessFailure).Take(5).Should().BeEmpty();
    }

    [Fact]
    public void SeedsAreReproducible()
    {
        var first = new RaftSimulation(new RaftSimulationSettings(5, 7)).Run();
        var second = new RaftSimulation(new RaftSimulationSettings(5, 7)).Run();
        var other = new RaftSimulation(new RaftSimulationSettings(5, 8)).Run();

        first.Failure.Should().BeNull();
        second.Should().Be(first);
        other.TraceHash.Should().NotBe(first.TraceHash);
    }

    RaftSimulationResult[] RunSeeds(int seeds, Func<int, RaftSimulationSettings> settings)
    {
        var watch = Stopwatch.StartNew();
        var results = new RaftSimulationResult[seeds];

        // Cada semilla es independiente y determinista: se reparten entre nucleos sin afectar a la reproducibilidad.
        SeedRunner.For(seeds, k => results[k] = new RaftSimulation(settings(k + 1)).Run());
        output.WriteLine(
            $"{seeds} seeds in {watch.Elapsed.TotalSeconds:F1} s: events {results.Sum(r => r.Events)}, leaders {results.Sum(r => r.Leaders)}, "
            + $"committed {results.Sum(r => r.Committed)}, restarts {results.Sum(r => r.Restarts)} (durable {results.Sum(r => r.DurableRestarts)}), snapshots installed "
            + $"{results.Sum(r => r.SnapshotsInstalled)}, leader-unreachable hooks {results.Sum(r => r.Unreachable)}, TimeoutNow handled {results.Sum(r => r.TimeoutNow)}, config changes {results.Sum(r => r.ConfigChanges)}, min committed per seed {results.Min(r => r.Committed)}");
        return results;
    }
}
