using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftLeaseTest
{
    static readonly RaftOptions Options = new();

    // Fin del lease (spec 6.3) de una ronda enviada en t0 y confirmada por mayoria.
    static long LeaseEndFor(long t0) =>
        (long)(t0 + Options.ElectionTimeoutMinMs * (1 - Options.MaxDrift) / (1 + Options.MaxDrift) - Options.LeaseMarginMs);

    // Nodo 1 elegido lider del termino 1 exactamente en `now`: su ronda de eleccion sale en `now`.
    static RaftNode LeaderAt(long now, int size = 3)
    {
        var voters = new int[size];
        for (int i = 0; i < size; i++)
        {
            voters[i] = i + 1;
        }

        // El plazo se sortea en [min, max): construido max - 1 ms antes, vence como tarde en `now`.
        var node = new RaftNode(1, voters, Options, new Random(42), default, new RaftLog(), now - Options.ElectionTimeoutMaxMs + 1, incarnation: 1);
        node.Tick(now);
        for (int id = 2; id < 2 + size / 2; id++)
        {
            node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = id, To = 1, Term = 1 }, now);
        }

        for (int id = 2; id < 2 + size / 2; id++)
        {
            node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = id, To = 1, Term = 1 }, now);
        }

        node.Role.Should().Be(RaftRole.Leader);
        return node;
    }

    // Drena los mensajes del lider y devuelve la ronda del ultimo envio.
    static long SentRound(RaftNode leader)
    {
        var messages = new List<RaftMessage>();
        leader.TakeMessages(messages);
        long round = 0;
        foreach (var message in messages)
        {
            if (message.Type is RaftMessageType.Append or RaftMessageType.Snapshot)
            {
                round = Math.Max(round, message.Round);
            }
        }

        return round;
    }

    static void Ack(RaftNode leader, int from, long round, long now) =>
        leader.Step(new RaftMessage
        {
            Type = RaftMessageType.AppendResponse,
            From = from,
            To = leader.Id,
            Term = leader.Term,
            Index = leader.Log.LastIndex,
            Round = round,
        }, now);

    [Fact]
    public void NoLeaseBeforeMajorityAck()
    {
        // Elegido antes de LeaseEndFor(0): si el relleno de la eleccion (ronda 0) contara como confirmacion, daria lease.
        var leader = LeaderAt(500, size: 5);
        long round = SentRound(leader);
        leader.HasLease(500).Should().BeFalse();

        leader.Tick(500 + Options.HeartbeatIntervalMs);
        SentRound(leader).Should().BeGreaterThan(round);
        leader.HasLease(700).Should().BeFalse(because: "unacknowledged rounds give no lease");

        Ack(leader, 2, round, 750);
        leader.HasLease(750).Should().BeFalse(because: "two of five is not a majority");

        Ack(leader, 3, round, 760);
        leader.HasLease(760).Should().BeTrue();
        leader.LeaseEnd.Should().Be(LeaseEndFor(500));
    }

    [Fact]
    public void LeaseMeasuredFromSendTime()
    {
        var leader = LeaderAt(1000);
        long round = SentRound(leader);

        Ack(leader, 2, round, 1900);

        leader.LeaseEnd.Should().Be((long)(1000 + 1000 * 0.99 / 1.01 - 50));
        leader.HasLease(1900).Should().BeTrue();
        leader.HasLease(leader.LeaseEnd - 1).Should().BeTrue();
        leader.HasLease(leader.LeaseEnd).Should().BeFalse();

        // Otra confirmacion de la misma ronda, mas tarde, no alarga el lease: cuenta el envio, no la llegada.
        Ack(leader, 3, round, 1920);
        leader.LeaseEnd.Should().Be(LeaseEndFor(1000));
    }

    [Fact]
    public void LeaseExpiresDuringAPause()
    {
        var leader = LeaderAt(1000);
        Ack(leader, 2, SentRound(leader), 1000);
        leader.Tick(1000 + Options.HeartbeatIntervalMs);
        long beforePause = SentRound(leader);
        Ack(leader, 2, beforePause, 1210);
        leader.HasLease(1210).Should().BeTrue();

        // Sin ticks durante 2000 ms; una respuesta retrasada de la ronda anterior a la pausa llega al reanudar.
        long resume = 1200 + 2000;
        Ack(leader, 3, beforePause, resume);

        leader.Role.Should().Be(RaftRole.Leader, because: "a paused leader emits no rounds, so CheckQuorum keeps it");
        leader.HasLease(resume).Should().BeFalse();

        leader.Tick(resume);
        long next = SentRound(leader);
        leader.HasLease(resume).Should().BeFalse(because: "the new round is not acknowledged yet");

        Ack(leader, 2, next, resume + 100);
        leader.HasLease(resume + 100).Should().BeTrue();
        leader.LeaseEnd.Should().Be(LeaseEndFor(resume));
    }

    [Fact]
    public void DeposedLeaderHasNoLease()
    {
        var leader = LeaderAt(1000);
        Ack(leader, 2, SentRound(leader), 1000);
        leader.HasLease(1100).Should().BeTrue();

        leader.Step(new RaftMessage { Type = RaftMessageType.Append, From = 2, To = 1, Term = leader.Term + 1 }, 1100);

        leader.Role.Should().Be(RaftRole.Follower);
        leader.HasLease(1100).Should().BeFalse();
        leader.LeaseEnd.Should().Be(long.MinValue);
    }

    [Fact]
    public void NoOtherLeaderWhileLeaseIsValid()
    {
        var cluster = new RaftTestCluster();
        cluster.Run(5000);
        var leader = cluster.Leader!;
        long before = leader.LeaseEnd;
        long isolatedAt = 0, leaseEnd = 0, otherLeaderAt = 0;

        // Relojes perfectos: todos los nodos leen cluster.Now, el tiempo real. Se aisla al lider justo tras una ronda confirmada.
        cluster.Run(5000, () =>
        {
            if (isolatedAt == 0)
            {
                if (leader.LeaseEnd > before)
                {
                    leader.HasLease(cluster.Now).Should().BeTrue();
                    cluster.Isolated.Add(leader.Id);
                    isolatedAt = cluster.Now;
                    leaseEnd = leader.LeaseEnd;
                }

                return;
            }

            foreach (var node in cluster.Nodes)
            {
                if (node != leader && node.Role == RaftRole.Leader)
                {
                    otherLeaderAt = otherLeaderAt == 0 ? cluster.Now : otherLeaderAt;
                    leader.HasLease(cluster.Now).Should().BeFalse();
                }
            }
        });

        isolatedAt.Should().BePositive();
        otherLeaderAt.Should().BePositive(because: "the remaining two elect a new leader");
        otherLeaderAt.Should().BeGreaterThanOrEqualTo(leaseEnd);
    }
}
