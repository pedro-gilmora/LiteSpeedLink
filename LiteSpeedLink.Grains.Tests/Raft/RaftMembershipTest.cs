using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// P4a: cambios de membresia de un servidor con aprendices (tesis de Ongaro, 4.1).
public class RaftMembershipTest
{
    static RaftNode Elect(RaftTestCluster cluster)
    {
        cluster.Run(3000);
        return cluster.Leader ?? throw new InvalidOperationException("No leader.");
    }

    static void Change(RaftTestCluster cluster, RaftNode leader, RaftConfig next)
    {
        leader.ProposeConfig(next, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Run(500);
        leader.ConfigIndex.Should().BeLessThanOrEqualTo(leader.CommitIndex, "the change commits");
    }

    static int[] Without(IEnumerable<int> ids, int id) => ids.Where(i => i != id).ToArray();

    [Fact]
    public void LearnerReceivesTheLogButNeverCountsForCommit()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var leader = Elect(cluster);
        cluster[4].Term.Should().Be(0, "a node outside the configuration neither campaigns nor hears from the leader");

        Change(cluster, leader, new RaftConfig(0, [1, 2, 3], [4]));
        cluster[4].Config.IsLearner(4).Should().BeTrue();
        cluster[4].IsVoter.Should().BeFalse();
        cluster[4].CommitIndex.Should().Be(leader.CommitIndex);

        foreach (int id in Without([1, 2, 3], leader.Id)) cluster.Isolated.Add(id);
        long commit = leader.CommitIndex;
        leader.Propose(new byte[] { 9 }, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Run(100);
        cluster[4].Log.LastIndex.Should().Be(leader.Log.LastIndex);
        leader.CommitIndex.Should().Be(commit, "the leader plus a learner are no majority of 3 voters");
    }

    [Fact]
    public void AddPromoteAndRemoveReplacesAVoter()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var leader = Elect(cluster);
        int victim = Without([1, 2, 3], leader.Id)[0];

        Change(cluster, leader, new RaftConfig(1, [1, 2, 3], [4]));
        Change(cluster, leader, new RaftConfig(1, [1, 2, 3, 4]));
        Change(cluster, leader, new RaftConfig(1, Without([1, 2, 3, 4], victim)));
        leader.Config.Voters.Should().BeEquivalentTo(Without([1, 2, 3, 4], victim));
        cluster[victim].Config.IsMember(victim).Should().BeFalse("the leader keeps a removed member informed until it knows");
        cluster[victim].CommitIndex.Should().BeGreaterThanOrEqualTo(cluster[victim].ConfigIndex, "it knows its removal is committed");

        cluster.Isolated.Add(victim);
        long term = cluster[victim].Term;
        leader.Propose(new byte[] { 7 }, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Run(3000);
        cluster[4].CommitIndex.Should().Be(leader.Log.LastIndex, "the new voter completes the majority");
        cluster[victim].Term.Should().Be(term, "a removed voter that knows it never campaigns");
    }

    [Fact]
    public void LeaderRemovingItselfStepsDownOnceTheChangeCommits()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var old = Elect(cluster);

        Change(cluster, old, new RaftConfig(0, [1, 2, 3], [4]));
        Change(cluster, old, new RaftConfig(0, [1, 2, 3, 4]));
        old.ProposeConfig(new RaftConfig(0, Without([1, 2, 3, 4], old.Id)), cluster.LocalNow(old.Id)).Should().BeTrue();
        cluster.Run(3000);

        old.Role.Should().Be(RaftRole.Follower);
        old.IsVoter.Should().BeFalse();
        var leader = cluster.Leader!;
        leader.Id.Should().NotBe(old.Id);
        leader.Config.IsMember(old.Id).Should().BeFalse();
        leader.Propose(new byte[] { 1 }, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Run(500);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex);
    }

    [Fact]
    public void OnlyOneSingleServerChangeAtATime()
    {
        var cluster = new RaftTestCluster(size: 5, voters: 3);
        var leader = Elect(cluster);
        long now = cluster.LocalNow(leader.Id);

        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4, 5]), now).Should().BeFalse("two servers at once");
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3, 4]), now).Should().BeFalse("a voter must be a learner first");
        leader.ProposeConfig(new RaftConfig(0, Without([1, 2, 3], leader.Id)), now).Should().BeFalse("fewer than 3 voters");

        foreach (int id in Without([1, 2, 3], leader.Id)) cluster.Isolated.Add(id);
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4]), now).Should().BeTrue();
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4, 5]), now).Should().BeFalse("the previous change is not committed");
    }

    // Arreglo publicado del fallo de los cambios de un servidor: sin un entry de su termino comprometido, el lider nuevo no cambia nada (un
    // cambio sin comprometer de un lider anterior y el suyo podrian juntar mayorias disjuntas).
    [Fact]
    public void NewLeaderChangesNothingBeforeCommittingInItsTerm()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var old = Elect(cluster);
        int next = Without([1, 2, 3], old.Id)[0];
        cluster.Drop = m => m.Type == RaftMessageType.AppendResponse;
        old.TransferLeadership(next, cluster.LocalNow(old.Id)).Should().BeTrue();
        cluster.Run(100);

        var leader = cluster[next];
        leader.Role.Should().Be(RaftRole.Leader);
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4]), cluster.LocalNow(next)).Should().BeFalse("its no-op is not committed");
        cluster.Drop = null;
        cluster.Run(500);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex);
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4]), cluster.LocalNow(next)).Should().BeTrue();
    }

    [Fact]
    public void OnlyACaughtUpLearnerIsPromoted()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var leader = Elect(cluster);
        cluster.Isolated.Add(4);
        Change(cluster, leader, new RaftConfig(0, [1, 2, 3], [4]));
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3, 4]), cluster.LocalNow(leader.Id)).Should().BeFalse("the learner has nothing yet");

        cluster.Isolated.Clear();
        cluster.Run(500);
        leader.ProposeConfig(new RaftConfig(0, [1, 2, 3, 4]), cluster.LocalNow(leader.Id)).Should().BeTrue();
    }

    // Un Config sin comprometer que el lider siguiente sobrescribe deja de regir: el nodo vuelve a la configuracion anterior.
    [Fact]
    public void TruncatedConfigurationIsRolledBack()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var old = Elect(cluster);
        cluster.Isolated.Add(old.Id);
        old.ProposeConfig(new RaftConfig(0, [1, 2, 3], [4]), cluster.LocalNow(old.Id)).Should().BeTrue();
        old.Config.IsMember(4).Should().BeTrue();

        cluster.Run(3000);
        var leader = cluster.Leader!;
        leader.Id.Should().NotBe(old.Id);
        leader.Propose(new byte[] { 1 }, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Isolated.Clear();
        cluster.Run(1000);

        old.Role.Should().Be(RaftRole.Follower);
        old.Log.LastIndex.Should().Be(leader.Log.LastIndex);
        old.Config.IsMember(4).Should().BeFalse();
        old.ConfigIndex.Should().Be(0);
    }

    // La configuracion compactada viaja en la cabecera del snapshot: quien lo instala, y quien reinicia con el, la conoce.
    [Fact]
    public void SnapshotCarriesTheConfiguration()
    {
        var cluster = new RaftTestCluster(size: 4, voters: 3);
        var leader = Elect(cluster);
        int lagging = Without([1, 2, 3], leader.Id)[0];
        cluster.Isolated.Add(lagging);
        Change(cluster, leader, new RaftConfig(2, [1, 2, 3], [4]));
        Change(cluster, leader, new RaftConfig(2, [1, 2, 3, 4]));

        for (byte i = 0; i < 20; i++) leader.Propose(new[] { i }, cluster.LocalNow(leader.Id)).Should().BeTrue();
        cluster.Run(500);
        long index = leader.AppliedIndex;
        leader.Compact(index, (byte[])[.. leader.SnapshotHeader(index), 42]);
        cluster[lagging].Config.IsVoter(4).Should().BeFalse("it missed the changes");

        cluster.Isolated.Clear();
        cluster.Run(1000);
        cluster.Installed[lagging - 1].Should().ContainSingle().Which.Data.ToArray().Should().Equal(new byte[] { 42 });
        cluster[lagging].Config.IsVoter(4).Should().BeTrue();
        cluster[lagging].Config.Epoch.Should().Be(2);

        var restarted = cluster.Restart(lagging, cluster[lagging].Log);
        restarted.Config.IsVoter(4).Should().BeTrue("the configuration is read back from the stored snapshot");
    }
}
