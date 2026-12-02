using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// [ReadOnly(MaxStalenessMs)] (spec 6.12): frescura de lo aplicado medida con el reloj propio de cada nodo.
public class RaftStaleReadTest
{
    static (RaftTestCluster Cluster, RaftNode Leader, RaftNode Follower) Elected()
    {
        var cluster = new RaftTestCluster();
        cluster.Run(5000);
        var leader = cluster.Leader!;
        leader.Propose(new byte[] { 1 }, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(3 * cluster.Options.HeartbeatIntervalMs);
        return (cluster, leader, cluster.Nodes.First(n => n != leader));
    }

    [Fact]
    public void FollowerServesWithinTheWindowAfterLosingItsLeader()
    {
        var (cluster, leader, follower) = Elected();
        int beat = cluster.Options.HeartbeatIntervalMs;
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), 0).Should().BeFalse("a follower never serves a linearizable read");
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), 2 * beat).Should().BeTrue("in sync with the latest heartbeat");
        leader.CanServeStaleRead(cluster.LocalNow(leader.Id), 0).Should().BeTrue("a leader with a lease is fresh");

        cluster.Isolated.Add(follower.Id);
        cluster.Run(1500);
        long now = cluster.LocalNow(follower.Id);
        follower.CanServeStaleRead(now, 2 * beat).Should().BeFalse("cut off for longer than the window");
        follower.CanServeStaleRead(now, 10_000).Should().BeTrue("still within a wide window, even without a leader");
    }

    [Fact]
    public void DelayedAppendDoesNotRefreshAFollower()
    {
        var (cluster, leader, follower) = Elected();
        var old = new RaftMessage { Type = RaftMessageType.Append, From = leader.Id, To = follower.Id, Term = leader.Term, Round = 1, Commit = 0 };
        cluster.Isolated.Add(follower.Id);
        cluster.Run(1500);
        follower.Step(old, cluster.LocalNow(follower.Id));
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), 2 * cluster.Options.HeartbeatIntervalMs).Should().BeFalse("an old round says nothing about now");
    }

    [Fact]
    public void OnlyALeasedAppendRefreshesAFollower()
    {
        var (cluster, leader, follower) = Elected();
        int window = 2 * cluster.Options.HeartbeatIntervalMs;
        cluster.Isolated.Add(follower.Id);
        cluster.Run(1500);

        follower.Step(Beat(leader.Id, follower, leader.Term, round: 1000, leased: false), cluster.LocalNow(follower.Id));
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), window).Should().BeFalse("a deposed or paused leader sends without its lease");

        follower.Step(Beat(leader.Id, follower, leader.Term, round: 1001, leased: true), cluster.LocalNow(follower.Id));
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), window).Should().BeTrue("a leased beat with a current-term commit is everything committed");
    }

    [Fact]
    public void NewLeaderWithALaggingCommitDoesNotRefresh()
    {
        var (cluster, leader, follower) = Elected();
        cluster.Isolated.Add(follower.Id);
        cluster.Run(1500);

        // El lider de un termino nuevo, antes de comprometer su no-op, solo conoce el commit del termino anterior.
        int other = cluster.Nodes.First(n => n != leader && n != follower).Id;
        follower.Step(Beat(other, follower, leader.Term + 1, round: 1, leased: true), cluster.LocalNow(follower.Id));
        follower.Term.Should().Be(leader.Term + 1);
        follower.CanServeStaleRead(cluster.LocalNow(follower.Id), 2 * cluster.Options.HeartbeatIntervalMs).Should().BeFalse("its commit may trail the old leader's");
    }

    static RaftMessage Beat(int from, RaftNode to, long term, long round, bool leased)
    {
        to.Log.TryTerm(to.Log.LastIndex, out long lastTerm).Should().BeTrue();
        return new RaftMessage
        {
            Type = RaftMessageType.Append, From = from, To = to.Id, Term = term, Round = round, Leased = leased,
            Index = to.Log.LastIndex, LogTerm = lastTerm, Commit = to.CommitIndex,
        };
    }

    [Fact]
    public void RecoveringReplicaRefusesReads()
    {
        var (cluster, _, follower) = Elected();
        var restarted = cluster.Restart(follower.Id);
        restarted.Recovering.Should().BeTrue();
        restarted.CanServeStaleRead(cluster.LocalNow(restarted.Id), int.MaxValue).Should().BeFalse();
    }
}
