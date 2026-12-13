using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// Transferencia de liderazgo (spec 6.8): TimeoutNow, voto de transferencia ligado al lider seguido y lease soltado antes.
public class RaftLeaderTransferTest
{
    static readonly byte[] Data = [1, 2, 3];

    // Cluster de 3 con lider elegido; devuelve lider, destino y el tercero.
    static (RaftTestCluster Cluster, RaftNode Leader, RaftNode Target, RaftNode Other) Elected()
    {
        var cluster = new RaftTestCluster();
        cluster.Run(5000);
        var leader = cluster.Leader!;
        var followers = cluster.Nodes.Where(n => n != leader).ToArray();
        return (cluster, leader, followers[0], followers[1]);
    }

    static long LeaseSpan(RaftOptions o) => (long)(o.ElectionTimeoutMinMs * (1 - o.MaxDrift) / (1 + o.MaxDrift) - o.LeaseMarginMs);

    // Revision: un par caido conserva su match, que en una particion quieta empata con el de uno vivo. No puede ser destino.
    [Fact]
    public void TransferSkipsAPeerThatStoppedAnswering()
    {
        var (cluster, leader, target, other) = Elected();
        cluster.Isolated.Add(target.Id);
        cluster.Run(4 * cluster.Options.HeartbeatIntervalMs);
        leader.MatchIndexOf(target.Id).Should().Be(leader.MatchIndexOf(other.Id), "an idle partition: the dead peer's match still ties");

        leader.PeerActive(target.Id).Should().BeFalse();
        leader.PeerActive(other.Id).Should().BeTrue();
        leader.TransferLeadership(target.Id, cluster.Now).Should().BeFalse();
        leader.TransferLeadership(0, cluster.Now).Should().BeTrue();
        leader.TransferTarget.Should().Be(other.Id);
    }

    // Revision: el destino vuelve como aprendiz (reinicio) a mitad de la transferencia: nunca aceptara el TimeoutNow, asi que se aborta
    // con su primera respuesta, no tras ElectionTimeoutMinMs.
    [Fact]
    public void TransferAbortsWhenTheTargetRestarts()
    {
        var (cluster, leader, target, _) = Elected();
        cluster.Drop = m => m.Type == RaftMessageType.TimeoutNow;
        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);

        cluster.Restart(target.Id);
        long restartedAt = cluster.Now;
        cluster.Run(3 * cluster.Options.HeartbeatIntervalMs);

        leader.Role.Should().Be(RaftRole.Leader);
        leader.TransferTarget.Should().Be(0);
        (cluster.Now - restartedAt).Should().BeLessThan(cluster.Options.ElectionTimeoutMinMs);
        leader.Propose(Data, cluster.Now).Should().BeTrue();
    }

    sealed class DiskJournal : IRaftLogJournal
    {
        public void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries) { }

        public void Restored(RaftSnapshot snapshot) { }
    }

    // P3b: el destino se reinicia con su log (LocalLog) y recibe el TimeoutNow antes de ningun Append de su nueva encarnacion (aun no conoce
    // al lider). Es del lider de su termino: hace campana y gana, en vez de ignorarlo y dejar que la transferencia aborte.
    [Fact]
    public void RestartedTargetWithItsLogTakesTheTimeoutNow()
    {
        var (cluster, leader, target, _) = Elected();
        leader.Propose(Data, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(2 * cluster.Options.HeartbeatIntervalMs);

        var slice = new List<RaftEntry>();
        target.Log.Slice(1, (int)target.Log.LastIndex, slice);
        var disk = new RaftLog();
        disk.Append(0, 0, [.. slice]);
        disk.Journal = new DiskJournal();
        var restarted = cluster.Restart(target.Id, disk);
        restarted.Recovering.Should().BeFalse();
        restarted.Leader.Should().Be(0);

        long term = leader.Term;
        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);

        restarted.Role.Should().Be(RaftRole.Leader);
        restarted.Term.Should().Be(term + 1);
        leader.Leader.Should().Be(restarted.Id);
    }

    [Fact]
    public void TransferMovesLeadershipToTheTarget()
    {
        var (cluster, leader, target, other) = Elected();
        long term = leader.Term;
        var sent = new List<RaftMessageType>();
        cluster.Drop = m =>
        {
            sent.Add(m.Type);
            return false;
        };

        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        leader.TransferTarget.Should().Be(target.Id);
        cluster.Drain(leader.Id);
        cluster.Run(cluster.Options.HeartbeatIntervalMs);

        target.Role.Should().Be(RaftRole.Leader);
        target.Term.Should().Be(term + 1);
        leader.Role.Should().Be(RaftRole.Follower);
        leader.Leader.Should().Be(target.Id);
        leader.TransferTarget.Should().Be(0);
        other.Leader.Should().Be(target.Id);
        sent.Should().Contain(RaftMessageType.TimeoutNow).And.NotContain(RaftMessageType.PreVote);
    }

    [Fact]
    public void TransferWaitsForTheTargetToCatchUp()
    {
        var (cluster, leader, target, _) = Elected();
        cluster.Isolated.Add(target.Id);
        for (int i = 0; i < 20; i++)
        {
            leader.Propose(Data, cluster.Now).Should().BeTrue();
            cluster.Drain(leader.Id);
        }

        cluster.Run(cluster.Options.HeartbeatIntervalMs);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex);
        cluster.Isolated.Remove(target.Id);

        // Un latido mas sin Appends al destino: atrasado, no recibe TimeoutNow.
        bool blockAppends = true;
        int timeoutNows = 0;
        long targetLastAtTimeoutNow = -1, leaderLastAtTimeoutNow = -1, matchAtTimeoutNow = -1;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.TimeoutNow)
            {
                timeoutNows++;
                targetLastAtTimeoutNow = target.Log.LastIndex;
                leaderLastAtTimeoutNow = leader.Log.LastIndex;
                matchAtTimeoutNow = leader.MatchIndexOf(target.Id);
            }

            return blockAppends && m.To == target.Id && m.Type == RaftMessageType.Append;
        };

        leader.MatchIndexOf(target.Id).Should().BeLessThan(leader.Log.LastIndex);
        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(cluster.Options.HeartbeatIntervalMs);
        timeoutNows.Should().Be(0);
        leader.Role.Should().Be(RaftRole.Leader);

        blockAppends = false;
        cluster.Run(cluster.Options.HeartbeatIntervalMs);

        timeoutNows.Should().Be(1);
        matchAtTimeoutNow.Should().Be(leaderLastAtTimeoutNow);
        targetLastAtTimeoutNow.Should().Be(leaderLastAtTimeoutNow);
        target.Role.Should().Be(RaftRole.Leader);
    }

    [Fact]
    public void LeaderGivesUpItsLeaseAndRefusesProposalsWhileTransferring()
    {
        var (cluster, leader, target, _) = Elected();
        leader.HasLease(cluster.Now).Should().BeTrue();
        cluster.Drop = m => m.Type == RaftMessageType.TimeoutNow;

        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();

        leader.HasLease(cluster.Now).Should().BeFalse();
        leader.Propose(Data, cluster.Now).Should().BeFalse();
        leader.TransferLeadership(0, cluster.Now).Should().BeFalse(because: "a transfer is already running");

        // Las rondas confirmadas durante la transferencia no devuelven el lease.
        cluster.Drain(leader.Id);
        cluster.Run(cluster.Options.HeartbeatIntervalMs * 2);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.HasLease(cluster.Now).Should().BeFalse();
    }

    [Fact]
    public void AbortedTransferResumesWithAFreshLease()
    {
        var (cluster, leader, target, _) = Elected();
        var options = cluster.Options;
        cluster.Drop = m => m.Type == RaftMessageType.TimeoutNow;
        long start = cluster.Now;
        leader.TransferLeadership(target.Id, start).Should().BeTrue();
        cluster.Drain(leader.Id);

        long abortedAt = 0;
        cluster.Run(options.ElectionTimeoutMinMs + options.HeartbeatIntervalMs, () =>
        {
            if (abortedAt == 0 && leader.TransferTarget == 0)
            {
                abortedAt = cluster.Now;
                leader.HasLease(cluster.Now).Should().BeFalse();
            }
        });

        abortedAt.Should().BeGreaterThanOrEqualTo(start + options.ElectionTimeoutMinMs);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.TransferTarget.Should().Be(0);
        leader.Propose(Data, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);

        long leaseAt = 0;
        cluster.Run(options.ElectionTimeoutMinMs, () =>
        {
            if (leaseAt == 0 && leader.HasLease(cluster.Now))
            {
                leaseAt = cluster.Now;
            }
        });

        leaseAt.Should().BePositive();
        leader.Role.Should().Be(RaftRole.Leader);

        // El lease se mide desde el envio de su ronda: una ronda anterior al aborto daria un fin anterior a este.
        leader.LeaseEnd.Should().BeGreaterThanOrEqualTo(abortedAt + LeaseSpan(options));
    }

    [Fact]
    public void StaleTransferVoteDoesNotBypassANewLeader()
    {
        var (cluster, leader, target, other) = Elected();
        long term = leader.Term;
        RaftMessage? held = null;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.Vote && m.TransferFrom != 0 && m.To == other.Id && held is null)
            {
                held = m;
                return true;
            }

            return false;
        };

        // Primera transferencia: el destino gana con el voto del lider; el de `other` queda retenido.
        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(cluster.Options.HeartbeatIntervalMs);
        target.Role.Should().Be(RaftRole.Leader);
        held.Should().NotBeNull();
        held!.TransferFrom.Should().Be(leader.Id);

        // Segunda: el liderazgo vuelve al lider original en un termino posterior, con `other` siguiendole.
        target.TransferLeadership(leader.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(target.Id);
        cluster.Run(cluster.Options.ElectionTimeoutMinMs);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.Term.Should().Be(term + 2);
        other.Leader.Should().Be(leader.Id);
        leader.HasLease(cluster.Now).Should().BeTrue();

        // El voto retenido (TransferFrom = el lider que `other` sigue ahora) es de un termino viejo: no cambia nada.
        long otherTerm = other.Term;
        cluster.Deliver(held);
        other.Term.Should().Be(otherTerm);
        other.Leader.Should().Be(leader.Id);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.HasLease(cluster.Now).Should().BeTrue();
    }

    [Fact]
    public void DelayedTransferAfterAbortDoesNotBypassTheFreshLease()
    {
        var (cluster, leader, target, other) = Elected();
        var options = cluster.Options;
        RaftMessage? held = null;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.TimeoutNow)
            {
                held ??= m;
                return true;
            }

            return false;
        };

        leader.TransferLeadership(target.Id, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(options.ElectionTimeoutMinMs * 2 + options.HeartbeatIntervalMs);
        held.Should().NotBeNull();
        leader.TransferTarget.Should().Be(0);
        leader.HasLease(cluster.Now).Should().BeTrue();
        long term = leader.Term;

        // El TimeoutNow atrasado llega tras el aborto: el destino ya vio rondas posteriores y no hace campana.
        cluster.Drop = null;
        cluster.Deliver(held!);
        target.Role.Should().Be(RaftRole.Follower);
        target.Term.Should().Be(term);

        // Su voto de transferencia, si hubiera salido, tampoco salta la stickiness de quien dio el lease nuevo.
        cluster.Deliver(new RaftMessage
        {
            Type = RaftMessageType.Vote, From = target.Id, To = other.Id, Term = term + 1, LogTerm = target.Log.LastTerm,
            Index = target.Log.LastIndex, TransferFrom = leader.Id, Round = held!.Round,
        });
        other.Term.Should().Be(term);
        other.Leader.Should().Be(leader.Id);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.HasLease(cluster.Now).Should().BeTrue();
    }

    [Fact]
    public void TimeoutNowFromANonLeaderIsIgnored()
    {
        var (cluster, leader, target, other) = Elected();
        long term = other.Term;

        // De un par que no es el lider, y del lider pero de un termino anterior.
        other.Step(new RaftMessage { Type = RaftMessageType.TimeoutNow, From = target.Id, To = other.Id, Term = term, TransferFrom = target.Id }, cluster.Now);
        other.Step(new RaftMessage { Type = RaftMessageType.TimeoutNow, From = leader.Id, To = other.Id, Term = term - 1, TransferFrom = leader.Id }, cluster.Now);

        other.Role.Should().Be(RaftRole.Follower);
        other.Term.Should().Be(term);
        other.Leader.Should().Be(leader.Id);
        var messages = new List<RaftMessage>();
        other.TakeMessages(messages);
        messages.Should().BeEmpty();
    }

    [Fact]
    public void TransferRefusedWhenNotPossible()
    {
        var (cluster, leader, target, _) = Elected();
        target.TransferLeadership(0, cluster.Now).Should().BeFalse(because: "only the leader transfers");
        leader.TransferLeadership(leader.Id, cluster.Now).Should().BeFalse(because: "the target cannot be itself");
        leader.TransferLeadership(99, cluster.Now).Should().BeFalse(because: "the target must be a voter");
        leader.TransferTarget.Should().Be(0);
        leader.HasLease(cluster.Now).Should().BeTrue();
    }
}
