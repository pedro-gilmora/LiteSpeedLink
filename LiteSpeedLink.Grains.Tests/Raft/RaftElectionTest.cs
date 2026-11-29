using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftElectionTest
{
    static readonly int[] Voters = { 1, 2, 3 };

    static RaftLog LogOf(params long[] terms)
    {
        var log = new RaftLog();
        var entries = new RaftEntry[terms.Length];
        for (int i = 0; i < terms.Length; i++)
        {
            entries[i] = new RaftEntry(terms[i], i + 1, RaftEntryKind.Normal, default);
        }

        log.Append(0, 0, entries);
        return log;
    }

    static RaftNode Single(HardState hardState = default, RaftLog? log = null) =>
        new(1, Voters, new RaftOptions(), new Random(42), hardState, log ?? new RaftLog(), 0, incarnation: 1);

    static List<RaftMessage> Take(RaftNode node)
    {
        var messages = new List<RaftMessage>();
        node.TakeMessages(messages);
        return messages;
    }

    static RaftNode ElectLeader(RaftTestCluster cluster)
    {
        cluster.Run(5000);
        return cluster.Leader ?? throw new InvalidOperationException("No leader elected");
    }

    [Fact]
    public void SingleLeaderIsElected()
    {
        var cluster = new RaftTestCluster();
        var leaders = new Dictionary<long, int>();

        cluster.Run(5000, () =>
        {
            foreach (var node in cluster.Nodes)
            {
                if (node.Role == RaftRole.Leader && !leaders.TryAdd(node.Term, node.Id))
                {
                    leaders[node.Term].Should().Be(node.Id, because: "at most one leader per term");
                }
            }
        });

        cluster.Nodes.Count(n => n.Role == RaftRole.Leader).Should().Be(1);
        var leader = cluster.Leader!;
        cluster.Nodes.Should().OnlyContain(n => n.Term == leader.Term && n.Leader == leader.Id);
        leader.Log.LastTerm.Should().Be(leader.Term, because: "a new leader appends a no-op in its term");
    }

    [Fact]
    public void PreVoteDoesNotBumpTermOfIsolatedNode()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        long term = leader.Term;
        var isolated = cluster.Nodes.First(n => n.Role != RaftRole.Leader);
        bool campaigned = false;

        cluster.Isolated.Add(isolated.Id);
        cluster.Run(10_000, () => campaigned |= isolated.Role == RaftRole.PreCandidate);

        campaigned.Should().BeTrue();
        isolated.Term.Should().Be(term);
        leader.Role.Should().Be(RaftRole.Leader);

        cluster.Isolated.Clear();
        cluster.Run(3000);

        cluster.Leader.Should().BeSameAs(leader);
        leader.Term.Should().Be(term);
        isolated.Term.Should().Be(term);
        isolated.Role.Should().Be(RaftRole.Follower);
        isolated.Leader.Should().Be(leader.Id);
    }

    [Theory]
    [InlineData(new[] { 1 }, 200, 256, 50, 4096)]
    [InlineData(new[] { 1, 2 }, 200, 256, 50, 4096)]
    [InlineData(new[] { 1, 2, 3, 4 }, 200, 256, 50, 4096)]
    [InlineData(new[] { 1, 2, 2 }, 200, 256, 50, 4096)]
    [InlineData(new[] { 1, 0, 3 }, 200, 256, 50, 4096)]
    [InlineData(new[] { 1, 2, 3 }, 0, 256, 50, 4096)]
    [InlineData(new[] { 1, 2, 3 }, 1000, 256, 50, 4096)]
    [InlineData(new[] { 1, 2, 3 }, 200, 0, 50, 4096)]
    [InlineData(new[] { 1, 2, 3 }, 200, 256, 1000, 4096)]
    [InlineData(new[] { 1, 2, 3 }, 200, 256, 50, 0)]
    public void InvalidGroupOrOptionsAreRejected(int[] voters, int heartbeatMs, int maxEntries, int leaseMarginMs, int maxUncommitted)
    {
        var options = new RaftOptions
        {
            HeartbeatIntervalMs = heartbeatMs, MaxEntriesPerAppend = maxEntries, LeaseMarginMs = leaseMarginMs, MaxUncommittedEntries = maxUncommitted,
        };

        var act = () => new RaftNode(1, voters, options, new Random(42), default, new RaftLog(), 0, incarnation: 1);

        act.Should().ThrowExactly<ArgumentException>();
    }

    [Fact]
    public void VotesAreBoundToOneCandidatePerTerm()
    {
        var node = Single();

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 5 }, 0);
        Take(node).Should().ContainSingle().Which.Should().Match<RaftMessage>(
            m => m.Type == RaftMessageType.VoteResponse && m.To == 2 && m.Term == 5 && !m.Reject);

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 3, To = 1, Term = 5 }, 0);
        Take(node).Should().ContainSingle().Which.Should().Match<RaftMessage>(
            m => m.Type == RaftMessageType.VoteResponse && m.To == 3 && m.Reject);

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 5 }, 0);
        Take(node).Should().ContainSingle().Which.Reject.Should().BeFalse(because: "a repeated request from the same candidate is granted again");

        node.HardState.Should().Be(new HardState(5, 2));
    }

    [Theory]
    [InlineData(1, 9, false)]
    [InlineData(2, 2, false)]
    [InlineData(2, 3, true)]
    [InlineData(3, 1, true)]
    public void VoteRequiresUpToDateLog(long logTerm, long index, bool granted)
    {
        var node = Single(new HardState(2, 0), LogOf(1, 1, 2));
        long now = new RaftOptions().ElectionTimeoutMinMs;

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 3, LogTerm = logTerm, Index = index }, now);

        Take(node).Should().ContainSingle().Which.Reject.Should().Be(!granted);
        node.HardState.Should().Be(new HardState(3, granted ? 2 : 0));
    }

    [Fact]
    public void StaleLogCandidateLosesElection()
    {
        var cluster = new RaftTestCluster(
            log: id => id == 3 ? LogOf(1) : LogOf(1, 1, 2),
            hardState: _ => new HardState(2, 0));
        var stale = cluster[3];
        bool campaigned = false;

        // Los pre-votos se rechazan dentro del mismo bombeo: se observa el mensaje, no el rol.
        cluster.Drop = m =>
        {
            campaigned |= m.Type == RaftMessageType.PreVote && m.From == stale.Id;
            return false;
        };
        cluster.Frozen.UnionWith(new[] { 1, 2 });
        cluster.Run(3000, () => stale.Role.Should().NotBe(RaftRole.Candidate).And.NotBe(RaftRole.Leader));

        campaigned.Should().BeTrue();
        cluster.Nodes.Should().OnlyContain(n => n.Term == 2, because: "rejected pre-votes leave every term untouched");

        cluster.Frozen.Clear();
        cluster.Run(5000, () => stale.Role.Should().NotBe(RaftRole.Leader));

        var leader = cluster.Leader!;
        leader.Id.Should().BeOneOf(1, 2);
        stale.Leader.Should().Be(leader.Id);
    }

    [Fact]
    public void LeaderStepsDownWithoutQuorum()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        long term = leader.Term;

        cluster.Isolated.Add(leader.Id);
        cluster.Run(cluster.Options.ElectionTimeoutMinMs - cluster.Options.HeartbeatIntervalMs);

        leader.Role.Should().Be(RaftRole.Leader, because: "the last acknowledgement is still within ElectionTimeoutMinMs");

        cluster.Run(cluster.Options.HeartbeatIntervalMs + RaftTestCluster.TickMs);

        leader.Role.Should().Be(RaftRole.Follower);
        leader.Term.Should().Be(term);
    }

    [Fact]
    public void NewLeaderWithoutAcksStepsDownByRoundK()
    {
        var options = new RaftOptions();
        long k = options.ElectionTimeoutMinMs / options.HeartbeatIntervalMs;
        var node = Single();
        long now = options.ElectionTimeoutMaxMs;

        node.Tick(now);
        node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 2, To = 1, Term = 1 }, now);
        node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 2, To = 1, Term = 1 }, now);
        node.Role.Should().Be(RaftRole.Leader);
        long electedAt = now;

        // Ninguna ronda se confirma: la ronda K (contando la de la eleccion) lo retira.
        while (node.Role == RaftRole.Leader && now < electedAt + 10_000)
        {
            now += RaftTestCluster.TickMs;
            node.Tick(now);
        }

        now.Should().Be(electedAt + (k - 1) * options.HeartbeatIntervalMs);
        node.Term.Should().Be(1);
    }

    [Fact]
    public void CheckQuorumHoldsWithCoarseTicks()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        long term = leader.Term;
        var options = cluster.Options;
        long rounds = options.ElectionTimeoutMinMs / options.HeartbeatIntervalMs;
        long isolatedAt = cluster.Now;
        long steppedDownAt = 0;

        // Con ticks de 250 ms cada tick supera HeartbeatIntervalMs: el lider no debe confundirlo con una pausa.
        cluster.Isolated.Add(leader.Id);
        cluster.Run(5000, () =>
        {
            if (steppedDownAt == 0 && leader.Role != RaftRole.Leader)
            {
                steppedDownAt = cluster.Now;
            }
        }, tickMs: 250);

        steppedDownAt.Should().BeGreaterThan(isolatedAt + options.ElectionTimeoutMinMs - options.HeartbeatIntervalMs)
            .And.BeLessThanOrEqualTo(isolatedAt + (rounds + 2) * options.HeartbeatIntervalMs);
        leader.Term.Should().Be(term);
    }

    [Fact]
    public void FollowerIgnoresVotesWhileLeaderIsAlive()
    {
        var node = Single();
        node.Step(new RaftMessage { Type = RaftMessageType.Append, From = 2, To = 1, Term = 1 }, 0);
        Take(node);
        node.Leader.Should().Be(2);

        node.Step(new RaftMessage { Type = RaftMessageType.PreVote, From = 3, To = 1, Term = 2 }, 500);
        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 3, To = 1, Term = 2 }, 999);

        Take(node).Should().BeEmpty();
        node.Term.Should().Be(1);
        node.HardState.VotedFor.Should().Be(0);
        node.HardStateChanged.Should().BeFalse();

        // Pasado ElectionTimeoutMinMs desde el ultimo contacto, el voto se concede.
        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 3, To = 1, Term = 2 }, 1000);

        Take(node).Should().ContainSingle().Which.Reject.Should().BeFalse();
        node.HardState.Should().Be(new HardState(2, 3));
    }

    [Fact]
    public void RecoveringNodeDoesNotVote()
    {
        var node = Single(new HardState(3, 1));
        node.Recovering.Should().BeTrue();

        // Tras la stickiness de reinicio, el rechazo se debe solo a Recovering.
        long now = new RaftOptions().ElectionTimeoutMinMs;
        node.Step(new RaftMessage { Type = RaftMessageType.PreVote, From = 2, To = 1, Term = 4, LogTerm = 3, Index = 10 }, now);
        Take(node).Should().ContainSingle().Which.Should().Match<RaftMessage>(
            m => m.Type == RaftMessageType.PreVoteResponse && m.Reject);

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 4, LogTerm = 3, Index = 10 }, now);
        Take(node).Should().ContainSingle().Which.Should().Match<RaftMessage>(
            m => m.Type == RaftMessageType.VoteResponse && m.Reject);
        node.HardState.VotedFor.Should().NotBe(2);

        for (long end = now + 10_000; now <= end; now += RaftTestCluster.TickMs)
        {
            node.Tick(now);
            Take(node).Should().BeEmpty();
            node.Role.Should().Be(RaftRole.Follower);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void LeaderUnreachableCampaignsAtStickinessEndByRank(int rank)
    {
        // Timeout maximo enorme: el plazo normal (contacto + [min, max)) queda muy por detras del adelantado.
        var options = new RaftOptions { ElectionTimeoutMaxMs = 1_000_000 };
        var node = new RaftNode(1, Voters, options, new Random(42), default, new RaftLog(), 0, incarnation: 1);
        node.Step(new RaftMessage { Type = RaftMessageType.Append, From = 2, To = 1, Term = 1 }, 100);
        Take(node);
        long stickinessEnd = 100 + options.ElectionTimeoutMinMs;
        long expected = stickinessEnd + rank * options.HeartbeatIntervalMs / 2;

        // Otro lider, o un aviso antes de la stickiness: el plazo nunca cae antes de su fin.
        node.LeaderUnreachable(3, 150, rank);
        node.NextDeadline.Should().BeGreaterThan(expected, "a hint about another node is ignored");
        node.LeaderUnreachable(2, 150, rank);
        node.NextDeadline.Should().Be(expected);

        node.Tick(expected - 1);
        node.Role.Should().Be(RaftRole.Follower);
        Take(node).Should().BeEmpty();
        node.Tick(expected);
        node.Role.Should().Be(RaftRole.PreCandidate);
        Take(node).Should().OnlyContain(m => m.Type == RaftMessageType.PreVote);
    }

    [Fact]
    public void LeaderUnreachableIsUndoneByTheNextContact()
    {
        var node = Single();
        node.Step(new RaftMessage { Type = RaftMessageType.Append, From = 2, To = 1, Term = 1 }, 0);
        node.LeaderUnreachable(2, 10, 0);
        long hinted = node.NextDeadline;

        // Un aviso falso: el lider sigue vivo y su siguiente latido reinicia el plazo normal.
        node.Step(new RaftMessage { Type = RaftMessageType.Append, From = 2, To = 1, Term = 1 }, 200);
        node.NextDeadline.Should().BeGreaterThanOrEqualTo(200 + new RaftOptions().ElectionTimeoutMinMs).And.BeGreaterThan(hinted);

        // Ni un nodo en Recovering ni un no seguidor cambian su plazo.
        var recovering = Single(new HardState(3, 1));
        long before = recovering.NextDeadline;
        recovering.LeaderUnreachable(2, 0, 0);
        recovering.NextDeadline.Should().Be(before);
    }

    [Fact]
    public void HardStateChangesOnVote()
    {
        var node = Single();

        node.Step(new RaftMessage { Type = RaftMessageType.Vote, From = 2, To = 1, Term = 1 }, 0);

        node.HardStateChanged.Should().BeTrue();
        node.HardState.Should().Be(new HardState(1, 2));
        Take(node).Should().ContainSingle().Which.Reject.Should().BeFalse();
        node.HardStateChanged.Should().BeFalse(because: "TakeMessages clears it");
    }
}
