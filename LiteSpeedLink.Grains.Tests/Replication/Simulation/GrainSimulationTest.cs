using System.Diagnostics;

using FluentAssertions;

using Xunit.Abstractions;

namespace LiteSpeedLink.Grains.Tests;

public class GrainSimulationTest(ITestOutputHelper output)
{
    // RAFT_SIM_SEEDS amplia la barrida (p. ej. 3000) sin tocar el codigo.
    static int SeedCount() =>
        int.TryParse(Environment.GetEnvironmentVariable("RAFT_SIM_SEEDS"), out int seeds) && seeds > 0 ? seeds : 300;

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void GrainSafetyHoldsAcrossSeeds(int voters)
    {
        int seeds = SeedCount();
        var results = RunSeeds(seeds, seed => new GrainSimulationSettings(voters, seed));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();

        // El limite declarado (repeticion mas vieja que DedupRetentionMs) solo puede darse con la retencion corta.
        results.Where((r, k) => r.StatedLimit > 0 && !new GrainSimulationSettings(voters, k + 1).ShortRetention).Should().BeEmpty();

        // La barrida ejercita los caminos que los invariantes vigilan; con pocas semillas (RAFT_SIM_SEEDS) puede no llegar.
        if (seeds < 300)
        {
            return;
        }
        results.Sum(r => r.Rebaselines).Should().BePositive("expired pairs resume from the ClientAck baseline");
        results.Sum(r => r.Confirms).Should().BePositive();
        results.Sum(r => r.GapRetries).Should().BePositive();
        results.Sum(r => r.Pendings).Should().BePositive();
        results.Sum(r => r.Timeouts).Should().BePositive();
        results.Sum(r => r.FailedCalls).Should().BePositive();
        results.Sum(r => r.DurableReplies).Should().BePositive();
        results.Sum(r => r.SnapshotsInstalled).Should().BePositive();
        results.Sum(r => r.SubEvents).Should().BePositive("subscribers receive events");
        results.Sum(r => r.SubRewinds).Should().BePositive("tentative subscribers are rewound after failover");
        results.Sum(r => r.SubOverflows).Should().BePositive("small subscriber buffers overflow and resume");
        results.Sum(r => r.SubLosts).Should().BePositive("a resume beyond a small event window is Lost, never a silent gap");
        results.Sum(r => r.LogReplays).Should().BePositive("Log units materialize their state by replaying the logged calls");
        results.Sum(r => r.FloorResumes).Should().BePositive("capped sessions forget idle keys and resume them above the seq floor");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void GrainLivenessAfterHealing(int voters)
    {
        var results = RunSeeds(50, seed => new GrainSimulationSettings(voters, seed, DurationMs: 60_000, FaultsUntilMs: 40_000, LoadUntilMs: 45_000));
        results.Where(r => r.Failure is not null).Select(r => r.Failure).Take(5).Should().BeEmpty();
        results.Where(r => r.LivenessFailure is not null).Select(r => r.LivenessFailure).Take(5).Should().BeEmpty();
        results.Where((r, k) => r.StatedLimit > 0 && !new GrainSimulationSettings(voters, k + 1).ShortRetention).Should().BeEmpty();
    }

    [Fact]
    public void GrainSeedsAreReproducible()
    {
        var first = new GrainSimulation(new GrainSimulationSettings(5, 7)).Run();
        var second = new GrainSimulation(new GrainSimulationSettings(5, 7)).Run();
        var other = new GrainSimulation(new GrainSimulationSettings(5, 8)).Run();

        first.Failure.Should().BeNull();
        second.Should().Be(first);
        other.TraceHash.Should().NotBe(first.TraceHash);
    }

    GrainSimulationResult[] RunSeeds(int seeds, Func<int, GrainSimulationSettings> settings)
    {
        var watch = Stopwatch.StartNew();
        var results = new GrainSimulationResult[seeds];
        SeedRunner.For(seeds, k => results[k] = new GrainSimulation(settings(k + 1)).Run());
        output.WriteLine(
            $"{seeds} seeds in {watch.Elapsed.TotalSeconds:F1} s: events {results.Sum(r => r.Events)}, calls {results.Sum(r => r.Calls)}, "
            + $"entries {results.Sum(r => r.Entries)}, replays {results.Sum(r => r.Replays)}, confirms {results.Sum(r => r.Confirms)}, "
            + $"timeouts {results.Sum(r => r.Timeouts)}, rebaselines {results.Sum(r => r.Rebaselines)}, gap retries "
            + $"{results.Sum(r => r.GapRetries)}, pendings {results.Sum(r => r.Pendings)}, failed calls {results.Sum(r => r.FailedCalls)}, "
            + $"durable replies {results.Sum(r => r.DurableReplies)}, restarts {results.Sum(r => r.Restarts)} (durable "
            + $"{results.Sum(r => r.DurableRestarts)}), async snapshots {results.Sum(r => r.AsyncSnapshots)} (dropped {results.Sum(r => r.AsyncSnapshotsDropped)}), snapshots installed "
            + $"{results.Sum(r => r.SnapshotsInstalled)}, min calls per seed {results.Min(r => r.Calls)}; stated limit "
            + $"{results.Sum(r => r.StatedLimit)} in {results.Count(r => r.StatedLimit > 0)} seeds (expired result "
            + $"{results.Sum(r => r.ExpiredResults)}), first: "
            + $"{results.FirstOrDefault(r => r.StatedLimitEvidence is not null)?.StatedLimitEvidence ?? "none"}; subscriptions: events "
            + $"{results.Sum(r => r.SubEvents)}, rewinds {results.Sum(r => r.SubRewinds)}, lost {results.Sum(r => r.SubLosts)}, overflows "
            + $"{results.Sum(r => r.SubOverflows)}, (re)subscriptions {results.Sum(r => r.SubResumes)}; log replays {results.Sum(r => r.LogReplays)}; "
            + $"floor resumes {results.Sum(r => r.FloorResumes)}");
        return results;
    }
}
