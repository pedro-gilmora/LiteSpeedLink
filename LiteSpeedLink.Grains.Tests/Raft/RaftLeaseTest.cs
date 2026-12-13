using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

public class RaftLeaseTest
{
    static readonly RaftOptions Options = new();

    // Fin del lease (spec 6.3) de una ronda enviada en t0 y confirmada por mayoria.
    static long LeaseEndFor(long t0) =>
        (long)(t0 + Options.ElectionTimeoutMinMs * (1 - Options.MaxDrift) / (1 + Options.MaxDrift) - Options.LeaseMarginMs);

    // Log con un entry por termino dado.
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

    // Nodo 1 elegido lider del termino `term` exactamente en `now`: su ronda de eleccion sale en `now`. Con term > 1 arranca con
    // estado duro y un entry del termino anterior (no queda en Recovering), como una encarnacion nueva tras un reinicio.
    static RaftNode LeaderAt(long now, int size = 3, long term = 1)
    {
        var voters = new int[size];
        for (int i = 0; i < size; i++)
        {
            voters[i] = i + 1;
        }

        // El plazo se sortea en [min, max): construido max - 1 ms antes, vence como tarde en `now`.
        var node = new RaftNode(
            1, voters, Options, new Random(42), new HardState(term - 1, 0), term > 1 ? LogOf(term - 1) : new RaftLog(),
            now - Options.ElectionTimeoutMaxMs + 1, incarnation: 1);
        node.Tick(now);
        for (int id = 2; id < 2 + size / 2; id++)
        {
            node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = id, To = 1, Term = term }, now);
        }

        for (int id = 2; id < 2 + size / 2; id++)
        {
            node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = id, To = 1, Term = term }, now);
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

    static void Ack(RaftNode leader, int from, long round, long now, RaftMessageType type = RaftMessageType.AppendResponse, bool reject = false) =>
        leader.Step(new RaftMessage
        {
            Type = type,
            From = from,
            To = leader.Id,
            Term = leader.Term,
            Index = leader.Log.LastIndex,
            Reject = reject,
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

        // Una lectura por lease espera ademas a aplicar el commit (el no-op de este termino).
        leader.CommitIndex.Should().Be(1);
        leader.CanServeLeaseRead(1920).Should().BeFalse(because: "the committed no-op is not applied yet");
        leader.TakeCommitted(new List<RaftEntry>());
        leader.CanServeLeaseRead(1920).Should().BeTrue();
    }

    [Theory]
    [InlineData(RaftMessageType.SnapshotResponse, false)]
    [InlineData(RaftMessageType.AppendResponse, true)]
    public void SnapshotAndRejectAcksCountForTheLease(RaftMessageType type, bool reject)
    {
        var leader = LeaderAt(1000);
        Ack(leader, 2, SentRound(leader), 1100, type, reject);
        leader.LeaseEnd.Should().Be(LeaseEndFor(1000));
    }

    [Fact]
    public void StaleIncarnationRejectDoesNotExtendLease()
    {
        var options = Options;
        long k = options.ElectionTimeoutMinMs / options.HeartbeatIntervalMs;

        // Nueva encarnacion del nodo 1, lider del termino 2 con rondas desde 0.
        var leader = LeaderAt(1000, term: 2);
        long electedAt = 1000;
        SentRound(leader);

        // Un Append retrasado de la encarnacion anterior (termino 1, ronda 500) llega a un nodo real del termino 2.
        var peer = new RaftNode(2, new[] { 1, 2, 3 }, options, new Random(7), new HardState(2, 1), LogOf(1), 1000, incarnation: 1);
        peer.Step(new RaftMessage { Type = RaftMessageType.Append, From = 1, To = 2, Term = 1, Round = 500 }, 1000);
        var replies = new List<RaftMessage>();
        peer.TakeMessages(replies);
        var reply = replies.Should().ContainSingle().Which;
        reply.Should().Match<RaftMessage>(m => m.Type == RaftMessageType.AppendResponse && m.Term == 2 && m.Reject && m.Round == 0);

        // Mismo termino que el lider nuevo: ni la respuesta real ni la forma previa al arreglo (ronda alta) cuentan como confirmacion.
        leader.Step(reply, 1000);
        reply.Round = 500;
        leader.Step(reply, 1000);
        leader.HasLease(1000).Should().BeFalse();

        // Aislado, se retira por CheckQuorum en la ronda K (contando la de la eleccion), sin lease en ningun momento.
        long now = electedAt;
        while (leader.Role == RaftRole.Leader && now < electedAt + 10_000)
        {
            now += RaftTestCluster.TickMs;
            leader.Tick(now);
            leader.HasLease(now).Should().BeFalse();
        }

        now.Should().Be(electedAt + (k - 1) * options.HeartbeatIntervalMs);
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

        // Sin mas confirmaciones, CheckQuorum lo retira y borra el lease.
        for (long now = resume + 100; leader.Role == RaftRole.Leader && now < resume + 10_000; now += RaftTestCluster.TickMs)
        {
            leader.Tick(now);
        }

        leader.Role.Should().Be(RaftRole.Follower);
        leader.LeaseEnd.Should().Be(long.MinValue);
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

    // Prueba de humo con relojes perfectos y entrega inmediata; la comprobacion real es el invariante 5 de la simulacion (Tarea 5).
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
