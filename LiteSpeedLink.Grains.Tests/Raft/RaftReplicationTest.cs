using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftReplicationTest
{
    static readonly int[] Voters = { 1, 2, 3 };

    static RaftNode ElectLeader(RaftTestCluster cluster)
    {
        cluster.Run(5000);
        return cluster.Leader ?? throw new InvalidOperationException("No leader elected");
    }

    static RaftNode Follower(RaftTestCluster cluster, RaftNode leader, int skip = 0) =>
        cluster.Nodes.Where(n => n.Id != leader.Id).Skip(skip).First();

    static byte[] Payloads(IEnumerable<RaftEntry> entries) =>
        entries.Where(e => e.Kind == RaftEntryKind.Normal).Select(e => e.Data.Span[0]).ToArray();

    static List<RaftEntry> Entries(RaftLog log)
    {
        var entries = new List<RaftEntry>();
        log.Slice(log.FirstIndex, (int)(log.LastIndex - log.FirstIndex + 1), entries);
        return entries;
    }

    static List<RaftMessage> Take(RaftNode node)
    {
        var messages = new List<RaftMessage>();
        node.TakeMessages(messages);
        return messages;
    }

    [Fact]
    public void ProposalsCommitOnMajority()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);

        for (byte i = 0; i < 10; i++)
        {
            leader.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(1000);

        var expected = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        foreach (var committed in cluster.Committed)
        {
            committed.Select(e => e.Index).Should().Equal(Enumerable.Range(1, committed.Count).Select(i => (long)i));
            Payloads(committed).Should().Equal(expected);
            int noop = committed.FindIndex(e => e.Kind == RaftEntryKind.Noop && e.Term == leader.Term);
            noop.Should().BeGreaterThanOrEqualTo(0).And.BeLessThan(committed.FindIndex(e => e.Kind == RaftEntryKind.Normal));
        }

        cluster.Nodes.Should().OnlyContain(n => n.CommitIndex == leader.Log.LastIndex);
    }

    [Fact]
    public void CommitRequiresCurrentTermEntry()
    {
        // Figura 8: el indice 2 es de un lider del termino 2 que cayo antes de comprometerlo.
        var log = new RaftLog();
        log.Append(0, 0, new RaftEntry[] { new(1, 1, RaftEntryKind.Normal, new byte[] { 1 }), new(2, 2, RaftEntryKind.Normal, new byte[] { 2 }) });
        var node = new RaftNode(1, Voters, new RaftOptions(), new Random(42), new HardState(2, 0), log, 0);
        long now = 2000;

        node.Tick(now);
        Take(node).Should().OnlyContain(m => m.Type == RaftMessageType.PreVote);
        node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 2, To = 1, Term = 3 }, now);
        Take(node).Should().OnlyContain(m => m.Type == RaftMessageType.Vote);
        node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 2, To = 1, Term = 3 }, now);
        node.Role.Should().Be(RaftRole.Leader);
        node.Log.LastIndex.Should().Be(3, because: "the new leader appends its no-op");
        Take(node);

        // El nodo 2 confirma el indice 2: una mayoria lo tiene, pero es de un termino anterior.
        node.Step(new RaftMessage { Type = RaftMessageType.AppendResponse, From = 2, To = 1, Term = 3, Index = 2 }, now);
        node.CommitIndex.Should().Be(0);

        node.Step(new RaftMessage { Type = RaftMessageType.AppendResponse, From = 2, To = 1, Term = 3, Index = 3 }, now);
        node.CommitIndex.Should().Be(3, because: "committing the current-term no-op commits the earlier entries too");

        var committed = new List<RaftEntry>();
        node.TakeCommitted(committed);
        committed.Select(e => e.Term).Should().Equal(1L, 2L, 3L);
    }

    [Fact]
    public void ConflictingSuffixIsTruncated()
    {
        var cluster = new RaftTestCluster();
        var a = ElectLeader(cluster);

        cluster.Isolated.Add(a.Id);
        for (byte i = 0xA1; i <= 0xA3; i++)
        {
            a.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(5000);

        a.Role.Should().NotBe(RaftRole.Leader);
        var b = cluster.Leader!;
        b.Should().NotBeSameAs(a);
        b.Propose(new byte[] { 0xB1 }, cluster.Now).Should().BeTrue();
        b.Propose(new byte[] { 0xB2 }, cluster.Now).Should().BeTrue();
        cluster.Run(1000);
        b.CommitIndex.Should().Be(b.Log.LastIndex);

        cluster.Isolated.Clear();
        cluster.Run(3000);

        cluster.Leader.Should().BeSameAs(b);
        Entries(a.Log).Select(e => (e.Term, e.Index, e.Kind, Data: e.Data.ToArray()))
            .Should().BeEquivalentTo(Entries(b.Log).Select(e => (e.Term, e.Index, e.Kind, Data: e.Data.ToArray())), o => o.WithStrictOrdering());
        a.CommitIndex.Should().Be(b.CommitIndex);
        Payloads(cluster.Committed[a.Id - 1]).Should().Equal(0xB1, 0xB2);
    }

    [Fact]
    public void StaleAppendResponseIsIgnored()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var follower = Follower(cluster, leader);
        var captured = new List<RaftMessage>();

        // Se retienen todas las respuestas al lider; las del seguidor elegido se guardan para entregarlas desordenadas.
        cluster.Drop = m =>
        {
            if (m.Type != RaftMessageType.AppendResponse || m.To != leader.Id)
            {
                return false;
            }

            if (m.From == follower.Id && !m.Reject)
            {
                captured.Add(m);
            }

            return true;
        };
        for (byte i = 0; i < 3; i++)
        {
            leader.Propose(new[] { i }, cluster.Now);
        }

        cluster.Run(300);
        cluster.Drop = null;

        var newest = captured.MaxBy(m => m.Index)!;
        var oldest = captured.MinBy(m => m.Index)!;
        oldest.Index.Should().BeLessThan(newest.Index);

        cluster.Deliver(newest);
        long match = leader.MatchIndexOf(follower.Id);
        long commit = leader.CommitIndex;
        match.Should().Be(newest.Index);
        commit.Should().Be(newest.Index);

        cluster.Deliver(oldest);
        leader.MatchIndexOf(follower.Id).Should().Be(match);
        leader.CommitIndex.Should().Be(commit);
    }

    [Fact]
    public void LaggingFollowerGetsASnapshot()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var lagging = Follower(cluster, leader);
        bool sawSnapshot = false;

        cluster.Isolated.Add(lagging.Id);
        for (byte i = 0; i < 50; i++)
        {
            leader.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(1000);
        leader.AppliedIndex.Should().BeGreaterThanOrEqualTo(50);
        leader.Compact(40, new byte[] { 40 });
        leader.Log.FirstIndex.Should().Be(41);

        cluster.Drop = m =>
        {
            sawSnapshot |= m.Type == RaftMessageType.Snapshot && m.To == lagging.Id;
            return false;
        };
        cluster.Isolated.Clear();
        cluster.Run(1000);

        sawSnapshot.Should().BeTrue();
        var installed = cluster.Installed[lagging.Id - 1].Should().ContainSingle().Subject;
        installed.LastIndex.Should().Be(40);
        installed.Data.ToArray().Should().Equal(40);

        lagging.CommitIndex.Should().Be(leader.CommitIndex);
        lagging.Log.FirstIndex.Should().Be(41);
        var after = cluster.Committed[lagging.Id - 1].SkipWhile(e => e.Index <= 40).Select(e => e.Index);
        after.Should().Equal(Enumerable.Range(41, (int)(leader.CommitIndex - 40)).Select(i => (long)i));
    }

    [Fact]
    public void RecoveringNodeCatchesUpAndVotesAgain()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        int c = Follower(cluster, leader).Id;
        int b = Follower(cluster, leader, skip: 1).Id;
        for (byte i = 0; i < 5; i++)
        {
            leader.Propose(new[] { i }, cluster.Now);
        }

        cluster.Run(1000);

        var restarted = cluster.Restart(c);
        restarted.Recovering.Should().BeTrue();
        cluster.Run(1000);

        restarted.Recovering.Should().BeFalse();
        restarted.Log.LastIndex.Should().Be(leader.Log.LastIndex);
        Payloads(cluster.Committed[c - 1]).Should().Equal(0, 1, 2, 3, 4);

        // Sin el lider y con C congelado, solo B hace campana: necesita el voto de C.
        bool granted = false;
        cluster.Drop = m =>
        {
            granted |= m.Type == RaftMessageType.VoteResponse && m.From == c && m.To == b && !m.Reject;
            return false;
        };
        cluster.Isolated.Add(leader.Id);
        cluster.Frozen.Add(c);
        cluster.Run(5000);

        granted.Should().BeTrue();
        cluster[b].Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void MajorityRecoveringStaysUnavailable()
    {
        var cluster = new RaftTestCluster();
        var a = ElectLeader(cluster);
        for (byte i = 0; i < 3; i++)
        {
            a.Propose(new[] { i }, cluster.Now);
        }

        cluster.Run(1000);
        long term = a.Term;
        int b = Follower(cluster, a).Id;
        int c = Follower(cluster, a, skip: 1).Id;

        // A cae (pausado y sin red) mientras B y C reinician sin memoria.
        cluster.Isolated.Add(a.Id);
        cluster.Frozen.Add(a.Id);
        cluster.Restart(b);
        cluster.Restart(c);
        cluster.Run(10_000, () =>
        {
            foreach (int id in new[] { b, c })
            {
                cluster[id].Role.Should().Be(RaftRole.Follower);
                cluster[id].Term.Should().Be(term);
            }
        });

        cluster[b].Recovering.Should().BeTrue();
        cluster[c].Recovering.Should().BeTrue();
        cluster.Committed[b - 1].Should().BeEmpty();
        cluster.Committed[c - 1].Should().BeEmpty();

        cluster.Isolated.Clear();
        cluster.Frozen.Clear();
        cluster.Run(1000);

        a.Role.Should().Be(RaftRole.Leader);
        cluster[b].Recovering.Should().BeFalse();
        cluster[c].Recovering.Should().BeFalse();

        a.Propose(new byte[] { 0x42 }, cluster.Now).Should().BeTrue();
        cluster.Run(1000);

        foreach (var committed in cluster.Committed)
        {
            Payloads(committed).Should().Equal(0, 1, 2, 0x42);
        }
    }
}
