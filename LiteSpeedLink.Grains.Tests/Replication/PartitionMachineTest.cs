using System.Buffers.Binary;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

public class PartitionMachineTest
{
    [Fact]
    public void InputRepliesBeforeCommitDurableAfter()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();

        var input = c.Admit(l, client: 1, key: 1, seq: 1);
        input.Kind.Should().Be(AdmissionKind.Execute);
        c.Record(l, input.Ticket, state: [1]).Should().BeTrue();
        c.Drain(l);
        var inputReply = c.PublicationsOf(l, input.Ticket).Should().ContainSingle().Subject;
        inputReply.Status.Should().Be(CallStatus.Ok);
        inputReply.Watermark.Should().Be(0);
        c[l].State.Watermark(1, 1).Should().Be(0);

        var durable = c.Admit(l, client: 2, key: 1, seq: 1, durable: true);
        c.Record(l, durable.Ticket, state: [2], result: [42]).Should().BeTrue();
        c[l].Flush(c.Now(l));
        c[l].Node.CommitIndex.Should().BeLessThan(c[l].Node.Log.LastIndex);
        c.PublicationsOf(l, durable.Ticket).Should().BeEmpty();

        c.Drain(l);
        var durableReply = c.PublicationsOf(l, durable.Ticket).Should().ContainSingle().Subject;
        durableReply.Status.Should().Be(CallStatus.Ok);
        durableReply.Result.ToArray().Should().Equal(42);
        durableReply.Watermark.Should().Be(1);
        c[l].State.Watermark(1, 1).Should().Be(1);
    }

    // Handoff (spec 6.8): lo admitido sigue y publica bajo el lease; lo nuevo responde Electing con el destino; la transferencia sale al
    // quedar todo asentado.
    [Fact]
    public void HandoffStopsAdmittingAndTransfersOnceSettled()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        int target = c.Raft.Nodes.First(n => n.Id != l).Id;
        var sent = new List<RaftMessageType>();
        c.Raft.Drop = m =>
        {
            if (m.From == l)
            {
                sent.Add(m.Type);
            }

            return false;
        };

        var running = c.Admit(l, client: 1, key: 1, seq: 1, durable: true);
        running.Kind.Should().Be(AdmissionKind.Execute);
        c[l].BeginHandoff(target, c.Now(l));
        c[l].HandingOff.Should().BeTrue();

        var refused = c.Admit(l, client: 2, key: 2, seq: 1);
        refused.Kind.Should().Be(AdmissionKind.Rejected);
        refused.Status.Should().Be(CallStatus.Electing);
        refused.LeaderHint.Should().Be(target);
        refused.RetryAfterMs.Should().Be(c[l].ElectingRetryMs);

        c.Drain(l);
        c.Run(c.Raft.Options.HeartbeatIntervalMs);
        sent.Should().NotContain(RaftMessageType.TimeoutNow, "a call is still running");
        c[l].Node.TransferTarget.Should().Be(0);
        c[l].Node.HasLease(c.Now(l)).Should().BeTrue();

        c.Record(l, running.Ticket, state: [1], result: [7]).Should().BeTrue();
        c.Flush(l);
        var reply = c.PublicationsOf(l, running.Ticket).Should().ContainSingle().Subject;
        reply.Status.Should().Be(CallStatus.Ok);
        reply.Result.ToArray().Should().Equal(7);

        c.Drain(l);
        sent.Should().Contain(RaftMessageType.TimeoutNow);
        c.Run(c.Raft.Options.HeartbeatIntervalMs);
        c.Raft[target].Role.Should().Be(RaftRole.Leader);
        c[l].Node.Role.Should().Be(RaftRole.Follower);
        c[l].HandingOff.Should().BeFalse();
        c[target].State.Watermark(1, 1).Should().Be(1, "the committed call is on the target");
    }

    [Fact]
    public void CoalescesStateOncePerKeyPerFlush()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        for (int seq = 1; seq <= 5; seq++)
        {
            c.Record(l, c.Admit(l, 1, 1, seq, ack: seq - 1).Ticket, state: [(byte)seq]).Should().BeTrue();
        }

        for (int seq = 1; seq <= 2; seq++)
        {
            c.Record(l, c.Admit(l, 2, 2, seq).Ticket, state: [(byte)(10 + seq)]).Should().BeTrue();
        }

        long before = c[l].Node.Log.LastIndex;
        c[l].Flush(c.Now(l));
        (c[l].Node.Log.LastIndex - before).Should().Be(2);

        c.Drain(l);
        c.Run(500);
        foreach (var machine in c.Machines)
        {
            machine.State.TryGetState(1, out var state1).Should().BeTrue();
            state1.ToArray().Should().Equal(5);
            machine.State.TryGetState(2, out var state2).Should().BeTrue();
            state2.ToArray().Should().Equal(12);
            machine.State.Watermark(1, 1).Should().Be(5);
            machine.State.Watermark(2, 2).Should().Be(2);
        }
    }

    [Fact]
    public void DuplicateReturnsStoredOutcome()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var first = c.Admit(l, 1, 1, 1, durable: true);
        c.Record(l, first.Ticket, state: [1], result: [7]).Should().BeTrue();
        c.Flush(l);
        c.PublicationsOf(l, first.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Ok);

        var replay = c.Admit(l, 1, 1, 1, durable: true);
        replay.Kind.Should().Be(AdmissionKind.Duplicate);
        replay.Status.Should().Be(CallStatus.Ok);
        replay.Result.ToArray().Should().Equal(7);
        replay.Watermark.Should().Be(1);
    }

    [Fact]
    public void InFlightDuplicateIsPending()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        int heartbeat = c.Raft.Options.HeartbeatIntervalMs;

        var first = c.Admit(l, 1, 1, 1);
        first.Kind.Should().Be(AdmissionKind.Execute);
        AssertPending(c.Admit(l, 1, 1, 1), heartbeat);

        c.Record(l, first.Ticket, state: [1]).Should().BeTrue();
        AssertPending(c.Admit(l, 1, 1, 1), heartbeat);

        c[l].Flush(c.Now(l));
        AssertPending(c.Admit(l, 1, 1, 1), heartbeat);

        c.Drain(l);
        c.Admit(l, 1, 1, 1).Kind.Should().Be(AdmissionKind.Duplicate);
        c[l].State.Watermark(1, 1).Should().Be(1);
    }

    static void AssertPending(Admission admission, int heartbeat)
    {
        admission.Kind.Should().Be(AdmissionKind.Rejected);
        admission.Status.Should().Be(CallStatus.Pending);
        admission.RetryAfterMs.Should().Be(heartbeat);
    }

    // Spec 6.9: los eventos de una llamada que fallo se quedan con sus mutaciones (spec 6.1), en el mismo entry, en todas las replicas;
    // en orden de llamadas dentro del lote.
    [Fact]
    public void EventsOfAFailedHandlerAreKept()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1], events: [[0xA1]]).Should().BeTrue();
        c.Record(l, c.Admit(l, 2, 1, 1).Ticket, state: [2], result: [0xEE], failed: true, events: [[0xB1], [0xB2]]).Should().BeTrue();
        c.Flush(l);
        c.Run(200);

        foreach (var node in c.Raft.Nodes)
        {
            var events = new List<StreamEvent>();
            c[node.Id].State.EventsAfter(1, 0, 0, events).Should().BeTrue();
            events.Select(e => (e.Position.Ordinal, e.Data.Span[0])).Should().Equal((0, (byte)0xA1), (1, (byte)0xB1), (2, (byte)0xB2));
            events.Select(e => e.Position.Index).Distinct().Should().ContainSingle();
        }
    }

    [Fact]
    public void FailedInputPublishesAfterCommit()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var ok = c.Admit(l, 1, 1, 1);
        var failed = c.Admit(l, 2, 1, 1);
        c.Record(l, ok.Ticket, state: [1]).Should().BeTrue();
        c.Record(l, failed.Ticket, result: [0xEE], failed: true).Should().BeTrue();

        // Sin seguidores no hay commit: el Ok del input sale (solo acuse), el fallo espera a su entry aplicado.
        foreach (var node in c.Raft.Nodes.Where(n => n.Id != l))
        {
            c.Raft.Isolated.Add(node.Id);
        }

        c.Flush(l);
        c[l].Node.CommitIndex.Should().BeLessThan(c[l].Node.Log.LastIndex);
        c.PublicationsOf(l, ok.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Ok);
        c.PublicationsOf(l, failed.Ticket).Should().BeEmpty();

        c.Raft.Isolated.Clear();
        c.Run(200);
        var reply = c.PublicationsOf(l, failed.Ticket).Should().ContainSingle().Subject;
        reply.Status.Should().Be(CallStatus.Failed);
        reply.Result.ToArray().Should().Equal(0xEE);
        reply.Watermark.Should().Be(1);
    }

    [Fact]
    public void FlushReplicatesWholeBatchInOneRound()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        for (long key = 1; key <= 3; key++)
        {
            c.Record(l, c.Admit(l, 1, key, 1).Ticket, state: [(byte)key]).Should().BeTrue();
        }

        var appends = new List<RaftMessage>();
        c.Raft.Drop = m =>
        {
            if (m.Type == RaftMessageType.Append && m.Entries.Length > 0)
            {
                appends.Add(m);
            }

            return false;
        };
        c.Flush(l);

        foreach (var follower in c.Raft.Nodes.Where(n => n.Id != l))
        {
            appends.First(m => m.To == follower.Id).Entries.Should().HaveCount(3);
        }

        c[l].Node.CommitIndex.Should().Be(c[l].Node.Log.LastIndex);
    }

    [Fact]
    public void StagedKeyIsReflushedByAdvance()
    {
        var c = new PartitionTestCluster(raftOptions: new RaftOptions { MaxUncommittedEntries = 1 });
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1]).Should().BeTrue();
        c[l].Flush(c.Now(l));
        var durable = c.Admit(l, 1, 2, 1, durable: true);
        c.Record(l, durable.Ticket, state: [2], result: [7]).Should().BeTrue();
        c[l].Flush(c.Now(l));
        long staged = c[l].Node.Log.LastIndex;

        // Sin otro Flush: el commit del primer entry deja sitio y Advance propone la clave 2.
        c.Run(500);
        c[l].Node.Log.LastIndex.Should().BeGreaterThan(staged);
        var reply = c.PublicationsOf(l, durable.Ticket).Should().ContainSingle().Subject;
        reply.Status.Should().Be(CallStatus.Ok);
        reply.Result.ToArray().Should().Equal(7);
        foreach (var machine in c.Machines)
        {
            machine.State.Watermark(1, 2).Should().Be(1);
        }
    }

    [Fact]
    public void FenceWithKnownLeaderPublishesNotLeaderHint()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        var open = c.Admit(a, 1, 1, 1);
        open.Kind.Should().Be(AdmissionKind.Execute);

        // a ni hace tick ni oye la eleccion: sigue siendo lider hasta que le llega el latido de b, con el lider ya conocido.
        c.Raft.Frozen.Add(a);
        c.Raft.Isolated.Add(a);
        int b = c.WaitForReadyLeader(except: a);
        c[a].Node.Role.Should().Be(RaftRole.Leader);
        c.Raft.Isolated.Remove(a);
        c.Run(200);

        c[a].Node.Leader.Should().Be(b);
        var fenced = c.PublicationsOf(a, open.Ticket).Should().ContainSingle().Subject;
        fenced.Status.Should().Be(CallStatus.NotLeader);
        fenced.LeaderHint.Should().Be(b);
        fenced.Watermark.Should().Be(0);
        fenced.RetryAfterMs.Should().Be(0);
    }

    [Fact]
    public void StagedKeyIsProposedExactlyOnceAfterPushback()
    {
        var c = new PartitionTestCluster(raftOptions: new RaftOptions { MaxUncommittedEntries = 1 });
        int l = c.WaitForReadyLeader();
        var node = c[l].Node;
        int heartbeat = c.Raft.Options.HeartbeatIntervalMs;

        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1]).Should().BeTrue();
        c[l].Flush(c.Now(l));
        long afterFirst = node.Log.LastIndex;

        // Con un entry sin comprometer Propose se niega: la clave 2 sigue preparada.
        var first = c.Admit(l, 1, 2, 1, durable: true);
        c.Record(l, first.Ticket, state: [21], result: [1]).Should().BeTrue();
        c[l].Flush(c.Now(l));
        node.Log.LastIndex.Should().Be(afterFirst);

        AssertPending(c.Admit(l, 1, 2, 1, durable: true), heartbeat);
        var second = c.Admit(l, 1, 2, 2, durable: true);
        second.Kind.Should().Be(AdmissionKind.Execute);
        c.Record(l, second.Ticket, state: [22], result: [2]).Should().BeTrue();

        // El commit del primer entry deja sitio: Advance propone la clave 2 una sola vez y otro Flush no la repite.
        c.Drain(l);
        node.Log.LastIndex.Should().Be(afterFirst + 1);
        c[l].Flush(c.Now(l));
        node.Log.LastIndex.Should().Be(afterFirst + 1);

        var proposed = new List<RaftEntry>();
        node.Log.Slice(afterFirst + 1, 1, proposed);
        var entry = KeyEntryCodec<long, LongCodec>.Read(proposed[0].Data);
        entry.Key.Should().Be(2);
        entry.State.ToArray().Should().Equal(22);
        entry.Calls.ToArray().Select(call => call.Seq).Should().Equal(1, 2);

        c.Drain(l);
        c.Run(500);
        foreach (var machine in c.Machines)
        {
            machine.State.Watermark(1, 2).Should().Be(2);
            machine.State.TryGetOutcome(1, 2, 1, out _, out var result1).Should().BeTrue();
            result1.ToArray().Should().Equal(1);
            machine.State.TryGetOutcome(1, 2, 2, out _, out var result2).Should().BeTrue();
            result2.ToArray().Should().Equal(2);
        }

        c.PublicationsOf(l, first.Ticket).Should().ContainSingle().Which.Watermark.Should().Be(2);
        c.PublicationsOf(l, second.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Ok);
    }

    [Fact]
    public void UnflushedDurableIsDroppedOnLeadershipLoss()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        var durable = c.Admit(a, 1, 1, 1, durable: true);
        c.Record(a, durable.Ticket, state: [1], result: [1]).Should().BeTrue();

        c.Raft.Isolated.Add(a);
        int b = c.WaitForReadyLeader(except: a);
        c[a].Node.Role.Should().NotBe(RaftRole.Leader);
        c.PublicationsOf(a, durable.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Electing);

        // a vuelve a ser lider: lo preparado antes del cercado no se propone.
        c.Raft.Isolated.Remove(a);
        c.Run(500);
        int other = 6 - a - b;
        c.Raft.Isolated.Add(b);
        c.Raft.Frozen.Add(other);
        c.WaitForReadyLeader(except: b).Should().Be(a);
        long last = c[a].Node.Log.LastIndex;
        c[a].Flush(c.Now(a));
        c[a].Node.Log.LastIndex.Should().Be(last);

        c.Raft.Isolated.Remove(b);
        c.Raft.Frozen.Remove(other);
        c.Run(1000);
        foreach (var machine in c.Machines)
        {
            machine.State.TryGetWatermark(1, 1, out _).Should().BeFalse();
            machine.State.TryGetState(1, out _).Should().BeFalse();
        }

        c.PublicationsOf(a, durable.Ticket).Should().ContainSingle();
    }

    [Fact]
    public void UnknownPairUsesClientAckBaseline()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();

        var execute = c.Admit(l, 1, 1, 5, ack: 4);
        execute.Kind.Should().Be(AdmissionKind.Execute);
        c.Admit(l, 2, 1, 4, ack: 4).Status.Should().Be(CallStatus.Retry);
        c.Admit(l, 2, 1, 2, ack: 4).Status.Should().Be(CallStatus.Retry);
        c.Admit(l, 3, 1, 7, ack: 4).Kind.Should().Be(AdmissionKind.Parked);

        c.Record(l, execute.Ticket, state: [5]).Should().BeTrue();
        c.Flush(l);
        c[l].State.Watermark(1, 1).Should().Be(5);
    }

    // Simulacion de grains, voters=3 seeds 95 y 2474 (liveness): el registro expira, la repeticion vieja del seq 2 (ack 1) lo recrea
    // en 2 y el seq 8 llega con ack 7. Si la frontera no sube al ack, el seq 8 espera un seq 3 que el cliente no repetira; una
    // llamada aparcada mantiene vivo el par del lider con su frontera vieja y el ciclo Parked/Retry/Pending no acaba.
    [Fact]
    public void KnownPairBelowAckExecutesFromAck()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var replay = c.Admit(l, 1, 1, 2, ack: 1);
        c.Record(l, replay.Ticket, state: [2]).Should().BeTrue();
        c.Flush(l);
        c[l].State.Watermark(1, 1).Should().Be(2);
        c.Admit(l, 1, 1, 5, ack: 1).Kind.Should().Be(AdmissionKind.Parked);

        var next = c.Admit(l, 1, 1, 8, ack: 7);
        next.Kind.Should().Be(AdmissionKind.Execute);
        c.Record(l, next.Ticket, state: [8]).Should().BeTrue();
        c.Flush(l);
        c.Run(500);
        c.Machines.Should().OnlyContain(m => m.State.Watermark(1, 1) == 8);
    }

    [Fact]
    public void HeldOkIsPublishedWhenLeaseIsRegainedInSameTerm()
    {
        // Lease de ~480 ms: caduca antes de que CheckQuorum (5 rondas, 1000 ms) retire al lider.
        var c = new PartitionTestCluster(raftOptions: new RaftOptions { LeaseMarginMs = 500 });
        int l = c.WaitForReadyLeader();
        var machine = c[l];
        long term = machine.Node.Term;
        long epoch = machine.ActivationEpoch;
        var input = c.Admit(l, 1, 1, 1);
        input.Kind.Should().Be(AdmissionKind.Execute);

        c.Raft.Drop = m => m.Type == RaftMessageType.AppendResponse && m.To == l;
        for (int waited = 0; machine.Node.HasLease(c.Now(l)) && waited < 2000; waited += RaftTestCluster.TickMs)
        {
            c.Run(RaftTestCluster.TickMs);
        }

        machine.Node.HasLease(c.Now(l)).Should().BeFalse();
        machine.Node.Role.Should().Be(RaftRole.Leader);
        c.Record(l, input.Ticket, state: [1]).Should().BeTrue();
        c.Run(RaftTestCluster.TickMs);
        c.PublicationsOf(l, input.Ticket).Should().BeEmpty();

        c.Raft.Drop = null;
        for (int waited = 0; !machine.Node.HasLease(c.Now(l)) && waited < 2000; waited += RaftTestCluster.TickMs)
        {
            c.Run(RaftTestCluster.TickMs);
        }

        machine.Node.Term.Should().Be(term);
        machine.ActivationEpoch.Should().Be(epoch);
        c.PublicationsOf(l, input.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Ok);
    }

    [Fact]
    public void GapParksThenReleases()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();

        var second = c.Admit(l, 1, 1, 2);
        second.Kind.Should().Be(AdmissionKind.Parked);
        second.Ticket.Should().BePositive();
        AssertPending(c.Admit(l, 1, 1, 2), c.Raft.Options.HeartbeatIntervalMs);

        var first = c.Admit(l, 1, 1, 1);
        first.Kind.Should().Be(AdmissionKind.Execute);
        var released = new List<Admission>();
        c[l].TakeReleased(released);
        released.Should().BeEmpty();

        c.Record(l, first.Ticket, state: [1]).Should().BeTrue();
        c[l].TakeReleased(released);
        released.Should().ContainSingle();
        released[0].Kind.Should().Be(AdmissionKind.Execute);
        released[0].Ticket.Should().Be(second.Ticket);

        c.Record(l, second.Ticket, state: [2]).Should().BeTrue();
        c.Flush(l);
        c[l].State.Watermark(1, 1).Should().Be(2);
        c[l].State.TryGetState(1, out var state).Should().BeTrue();
        state.ToArray().Should().Equal(2);
    }

    // P3e (spec 6.1): una unidad Log replica las llamadas (operacion, reloj de la admision, args) y cada replica materializa el mismo estado,
    // tambien una reiniciada que se pone al dia.
    [Fact]
    public void LogCallsReplicateAndMaterializeOnEveryReplica()
    {
        LogReplayer<long> fold = (key, state, found, calls) =>
        {
            long value = found ? BinaryPrimitives.ReadInt64LittleEndian(state.Span) : key;
            foreach (LoggedCall call in calls) value = value * 31 + call.Op * 7 + call.Args.Span[0] + call.Clock;
            var bytes = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            return bytes;
        };
        var c = new PartitionTestCluster(replayer: fold);
        int l = c.WaitForReadyLeader();
        Admission first = c.Admit(l, 1, 4, 1);
        c[l].RecordLog(first.Ticket, op: 2, args: new byte[] { 5 }, result: default, failed: false, c.Now(l)).Should().BeTrue();
        Admission second = c.Admit(l, 1, 4, 2, ack: 1);
        c[l].RecordLog(second.Ticket, op: 3, args: new byte[] { 6 }, result: default, failed: false, c.Now(l)).Should().BeTrue();
        c.Flush(l);
        c.Run(300);

        long expected = (4 * 31 + 2 * 7 + 5 + first.Timestamp) * 31 + 3 * 7 + 6 + second.Timestamp;
        second.Timestamp.Should().BeGreaterThanOrEqualTo(first.Timestamp);
        foreach (PartitionMachine<long, LongCodec> machine in c.Machines)
        {
            machine.State.Watermark(1, 4).Should().Be(2);
            machine.State.TryGetState(4, out ReadOnlyMemory<byte> state).Should().BeTrue();
            BinaryPrimitives.ReadInt64LittleEndian(state.Span).Should().Be(expected);
        }
    }

    [Fact]
    public void GapTimesOutWithRetry()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var parked = c.Admit(l, 1, 1, 3);
        parked.Kind.Should().Be(AdmissionKind.Parked);

        c.Run(c.Options.GapWaitMs - RaftTestCluster.TickMs);
        c.PublicationsOf(l, parked.Ticket).Should().BeEmpty();

        c.Run(RaftTestCluster.TickMs);
        var retry = c.PublicationsOf(l, parked.Ticket).Should().ContainSingle().Subject;
        retry.Status.Should().Be(CallStatus.Retry);
        retry.Watermark.Should().Be(0);
        c.Record(l, parked.Ticket, state: [3]).Should().BeFalse();
    }

    // Aparcar tiene tope por particion (MaxParked): un cliente que manda seqs con hueco a proposito no llena la particion de aparcados, que
    // se recorrian en cada admision y en cada Advance. Pasado el tope responde Pending, como un duplicado (el cliente lo reenvia tras un
    // latido). Un aparcado que expira deja sitio y su seq se puede aparcar otra vez.
    [Fact]
    public void ParkingIsBoundedPerPartition()
    {
        var c = new PartitionTestCluster(new PartitionOptions { MaxParked = 2 });
        int l = c.WaitForReadyLeader();
        c.Admit(l, 1, 1, 3).Kind.Should().Be(AdmissionKind.Parked);
        c.Admit(l, 2, 1, 5).Kind.Should().Be(AdmissionKind.Parked);
        AssertPending(c.Admit(l, 3, 1, 2), c.Raft.Options.HeartbeatIntervalMs);
        c.Admit(l, 3, 1, 1).Kind.Should().Be(AdmissionKind.Execute, "a call in order is never refused by the cap");

        c.Run(c.Options.GapWaitMs + RaftTestCluster.TickMs);
        c.Admit(l, 1, 1, 3).Kind.Should().Be(AdmissionKind.Parked);
        c.Admit(l, 2, 1, 5).Kind.Should().Be(AdmissionKind.Parked);
    }

    [Fact]
    public void HandlerFailureConsumesSeq()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        byte[] boom = "boom"u8.ToArray();

        var first = c.Admit(l, 1, 1, 1, durable: true);
        c.Record(l, first.Ticket, result: boom, failed: true).Should().BeTrue();
        c.Flush(l);
        var reply = c.PublicationsOf(l, first.Ticket).Should().ContainSingle().Subject;
        reply.Status.Should().Be(CallStatus.Failed);
        reply.Result.ToArray().Should().Equal(boom);
        reply.Watermark.Should().Be(1);
        c[l].State.TryGetState(1, out _).Should().BeFalse();

        var replay = c.Admit(l, 1, 1, 1, durable: true);
        replay.Kind.Should().Be(AdmissionKind.Duplicate);
        replay.Status.Should().Be(CallStatus.Failed);
        replay.Result.ToArray().Should().Equal(boom);

        c.Admit(l, 1, 1, 2, durable: true).Kind.Should().Be(AdmissionKind.Execute);
    }

    [Fact]
    public void LostLeadershipNeverPublishesOk()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var machine = c[l];
        long epoch = machine.ActivationEpoch;

        var input = c.Admit(l, 1, 1, 1);
        c.Record(l, input.Ticket, state: [1]).Should().BeTrue();

        // Aislado antes de drenar la publicacion; el primer drenaje ya cae fuera del lease.
        c.Raft.Isolated.Add(l);
        int jump = (int)(machine.Node.LeaseEnd - c.Now(l));
        jump.Should().BePositive();
        c.Run(jump, tickMs: jump);
        machine.Node.Role.Should().Be(RaftRole.Leader);
        machine.Node.HasLease(c.Now(l)).Should().BeFalse();
        c.PublicationsOf(l, input.Ticket).Should().BeEmpty();

        c.Run(3000);
        machine.Node.Role.Should().NotBe(RaftRole.Leader);

        // Aislado no conoce lider: el cercado publica Electing tras un latido, como Admit.
        var fenced = c.PublicationsOf(l, input.Ticket).Should().ContainSingle().Subject;
        fenced.Status.Should().Be(CallStatus.Electing);
        fenced.RetryAfterMs.Should().Be(c.Raft.Options.HeartbeatIntervalMs / 4);
        c.Admit(l, 1, 1, 2).RetryAfterMs.Should().Be(c.Raft.Options.HeartbeatIntervalMs / 4);
        machine.ActivationEpoch.Should().Be(epoch + 1);
    }

    [Fact]
    public void StaleTicketCannotRecord()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        long term = c[a].Node.Term;
        var ticket = c.Admit(a, 1, 1, 1);
        ticket.Kind.Should().Be(AdmissionKind.Execute);
        ticket.StartTerm.Should().Be(term);

        c.Raft.Isolated.Add(a);
        int b = c.WaitForReadyLeader(except: a);
        c.Raft.Isolated.Remove(a);
        c.Run(500);

        // Solo `a` puede hacer campana: b aislado, el tercero congelado (sigue votando).
        int other = 6 - a - b;
        c.Raft.Isolated.Add(b);
        c.Raft.Frozen.Add(other);
        c.WaitForReadyLeader(except: b).Should().Be(a);
        c[a].Node.Term.Should().BeGreaterThanOrEqualTo(term + 2);

        c.Record(a, ticket.Ticket, state: [1]).Should().BeFalse();
        c.Drain(a);
        c.PublicationsOf(a, ticket.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Electing);
        c[a].ActivationEpoch.Should().BePositive();
    }

    [Fact]
    public void ReelectedLeaderFencesWithElectingSelf()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        long term = c[a].Node.Term;
        var open = c.Admit(a, 1, 1, 1);
        open.Kind.Should().Be(AdmissionKind.Execute);

        // La maquina de `a` no observa nada hasta que `a` vuelve a ser lider en un termino nuevo: el cercado ve hint = si mismo.
        Action<RaftNode> apply = c.Raft.Apply!;
        c.Raft.Apply = node => { if (node.Id != a) apply(node); };
        c.Raft.Isolated.Add(a);
        int b = c.WaitForReadyLeader(except: a);
        c.Raft.Isolated.Remove(a);
        c.Run(500);
        int other = 6 - a - b;
        c.Raft.Isolated.Add(b);
        c.Raft.Frozen.Add(other);
        for (int waited = 0; !(c[a].Node.Role == RaftRole.Leader && c[a].Node.Term > term) && waited < 20_000; waited += RaftTestCluster.TickMs)
            c.Run(RaftTestCluster.TickMs);
        c[a].Node.Role.Should().Be(RaftRole.Leader);
        c[a].Node.Term.Should().BeGreaterThan(term);

        c.Raft.Apply = apply;
        c.Drain(a);
        var fenced = c.PublicationsOf(a, open.Ticket).Should().ContainSingle().Subject;
        fenced.Status.Should().Be(CallStatus.Electing);
        fenced.LeaderHint.Should().Be(a);
        fenced.RetryAfterMs.Should().Be(c.Raft.Options.HeartbeatIntervalMs / 4);
    }

    [Fact]
    public void NewLeaderAnswersElectingUntilReady()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        var first = c.Admit(a, 1, 1, 1, durable: true);
        c.Record(a, first.Ticket, state: [1], result: [5]).Should().BeTrue();
        c.Flush(a);
        c[a].State.Watermark(1, 1).Should().Be(1);

        // Sin AppendResponse el no-op del lider nuevo no se compromete.
        c.Raft.Isolated.Add(a);
        c.Raft.Drop = m => m.Type == RaftMessageType.AppendResponse;
        int b = 0;
        for (int waited = 0; b == 0 && waited < 10_000; waited += RaftTestCluster.TickMs)
        {
            c.Run(RaftTestCluster.TickMs);
            b = c.Raft.Nodes.FirstOrDefault(n => n.Id != a && n.Role == RaftRole.Leader)?.Id ?? 0;
        }

        b.Should().NotBe(0);
        c[b].Node.CommitIndex.Should().BeLessThan(c[b].Node.Log.LastIndex);
        var early = c.Admit(b, 1, 1, 2);
        early.Kind.Should().Be(AdmissionKind.Rejected);
        early.Status.Should().Be(CallStatus.Electing);
        early.RetryAfterMs.Should().Be(c.Raft.Options.HeartbeatIntervalMs / 4);
        early.LeaderHint.Should().Be(b, "el lider pendiente de la lectura por lease se anuncia a si mismo");

        c.Raft.Drop = null;
        int ready = c.WaitForReadyLeader(except: a);
        c.Admit(ready, 1, 1, 2).Kind.Should().Be(AdmissionKind.Execute);
        var duplicate = c.Admit(ready, 1, 1, 1, durable: true);
        duplicate.Kind.Should().Be(AdmissionKind.Duplicate);
        duplicate.Result.ToArray().Should().Equal(5);

        int follower = 6 - a - ready;
        var redirect = c.Admit(follower, 1, 1, 2);
        redirect.Kind.Should().Be(AdmissionKind.Rejected);
        redirect.Status.Should().Be(CallStatus.NotLeader);
        redirect.LeaderHint.Should().Be(ready);
    }

    [Fact]
    public void ReplayOfCarriedOverEntryIsDeduplicated()
    {
        var c = new PartitionTestCluster();
        int a = c.WaitForReadyLeader();
        int b = a % 3 + 1;
        int lagging = 6 - a - b;
        int runs = 0;

        var original = c.Admit(a, 1, 1, 1, durable: true);
        if (original.Kind == AdmissionKind.Execute) runs++;
        c.Record(a, original.Ticket, state: [1], result: [9]).Should().BeTrue();

        // El entry llega a b pero no a lagging, y a no se entera del ack de b: queda sin comprometer en a.
        c.Raft.Drop = m => (m.From == a && m.To == lagging) || (m.From == b && m.To == a && m.Type == RaftMessageType.AppendResponse);
        c.Flush(a);
        c[a].Node.CommitIndex.Should().BeLessThan(c[a].Node.Log.LastIndex);
        c[b].Node.Log.LastIndex.Should().Be(c[a].Node.Log.LastIndex);
        c[lagging].Node.Log.LastIndex.Should().BeLessThan(c[a].Node.Log.LastIndex);

        c.Raft.Isolated.Add(a);
        c.Raft.Drop = null;
        c.WaitForReadyLeader(except: a).Should().Be(b);

        var replay = c.Admit(b, 1, 1, 1, durable: true);
        if (replay.Kind == AdmissionKind.Execute) runs++;
        replay.Kind.Should().Be(AdmissionKind.Duplicate);
        replay.Status.Should().Be(CallStatus.Ok);
        replay.Result.ToArray().Should().Equal(9);
        replay.Watermark.Should().Be(1);
        runs.Should().Be(1);

        c[a].Node.Role.Should().NotBe(RaftRole.Leader);
        c.PublicationsOf(a, original.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Electing);
    }

    sealed class CountingSource : IStagedStateSource<long>
    {
        public int Calls;
        public byte Next = 0xA0;
        public long ThrowFor = -1;

        public ReadOnlyMemory<byte> Serialize(long key)
        {
            if (key == ThrowFor) throw new InvalidDataException("serialize");
            Calls++;
            return new byte[] { (byte)key, Next++ };
        }

        public void Discard(long key) => throw new InvalidOperationException("No entry of these tests exceeds MaxEntryBytes.");
    }

    // La clave big serializa bigBytes; las demas, 8 bytes.
    sealed class SizedSource(long big, int bigBytes) : IStagedStateSource<long>
    {
        public readonly List<long> Discarded = new();

        public ReadOnlyMemory<byte> Serialize(long key) => new byte[key == big ? bigBytes : 8];

        public void Discard(long key) => Discarded.Add(key);
    }

    // S1: un entry mayor que una trama de par atascaba la particion (RaftLog.Slice siempre manda al menos uno). Solo falla el lote de su
    // clave: un entry de solo registros fallidos (sin estado, eventos ni args) hace avanzar sus seqs por el commit normal.
    [Fact]
    public void AnEntryOverTheLimitFailsOnlyItsBatch()
    {
        const long a = 1, b = 2;
        var source = new SizedSource(a, PartitionMachine<long, LongCodec>.MaxEntryBytes + 1);
        var c = new PartitionTestCluster(source: source);
        int l = c.WaitForReadyLeader();
        var node = c[l].Node;
        var input = c.Admit(l, 1, a, 1);
        var durable = c.Admit(l, 2, a, 1, durable: true);
        var other = c.Admit(l, 1, b, 1, durable: true);
        c[l].Record(input.Ticket, default, false, c.Now(l), new ReadOnlyMemory<byte>[] { new byte[] { 7 } }).Should().BeTrue();
        c[l].Record(durable.Ticket, default, false, c.Now(l)).Should().BeTrue();
        c[l].Record(other.Ticket, default, false, c.Now(l)).Should().BeTrue();
        long before = node.Log.LastIndex;
        c[l].Flush(c.Now(l));

        // El log crece en el entry de B y el de solo registros de A, que no lleva estado.
        var entries = new List<RaftEntry>();
        node.Log.Slice(before + 1, (int)(node.Log.LastIndex - before), entries);
        entries.Should().HaveCount(2);
        KeyEntry<long> rejected = KeyEntryCodec<long, LongCodec>.Read(entries[0].Data);
        rejected.Key.Should().Be(a);
        rejected.HasState.Should().BeFalse();
        rejected.Events.IsEmpty.Should().BeTrue();
        rejected.Calls.ToArray().Should().HaveCount(2).And.OnlyContain(call => call.Failed);
        KeyEntryCodec<long, LongCodec>.Read(entries[1].Data).Key.Should().Be(b);
        source.Discarded.Should().Equal(a);

        c.Drain(l);
        foreach (long ticket in new[] { input.Ticket, durable.Ticket })
        {
            Publication failed = c.PublicationsOf(l, ticket).Should().ContainSingle().Subject;
            failed.Status.Should().Be(CallStatus.Failed);
            System.Text.Encoding.UTF8.GetString(failed.Result.Span).Should().Contain("exceeds");
        }

        c.PublicationsOf(l, other.Ticket).Should().ContainSingle().Which.Status.Should().Be(CallStatus.Ok);
        c[l].State.TryGetState(a, out _).Should().BeFalse();
        c[l].State.TryGetState(b, out var stateB).Should().BeTrue();
        stateB.Length.Should().Be(8);

        // La siguiente llamada de A, con el ack del cliente tras su Failed, se admite sin aparcar.
        c.Admit(l, 1, a, 2, ack: 1).Kind.Should().Be(AdmissionKind.Execute);
        c[l].NextDeadline.Should().Be(long.MaxValue, "nothing is parked");
    }

    // S1 (revision): un Propose negado (MaxUncommittedEntries) cortaba el Flush antes de comprobar los lotes siguientes. En una unidad Log el
    // siguiente handler de una clave arranca sin esperar a que su lote se proponga, asi que el lote enorme se rechazaba despues, con otra llamada
    // ya corrida sobre la activacion descartada (y grabada en el lote rechazado: se reaplicaba como operacion 0 sin args). Ahora se rechaza en
    // el mismo Flush, y una llamada que aun se grabe en el lote rechazado falla con el mismo motivo.
    [Fact]
    public void AnOversizeLogBatchBehindARefusedProposeIsRejectedInTheSameFlush()
    {
        LogReplayer<long> fold = (key, state, found, calls) => new byte[8];
        var source = new SizedSource(-1, 0);
        var c = new PartitionTestCluster(raftOptions: new RaftOptions { MaxUncommittedEntries = 1 }, source: source, replayer: fold);
        int l = c.WaitForReadyLeader();

        // La clave 1 ocupa el unico entry sin comprometer; la 2 queda detras de la negativa y la 3, enorme, tras ella.
        c[l].RecordLog(c.Admit(l, 1, 1, 1).Ticket, op: 1, args: new byte[] { 1 }, result: default, failed: false, c.Now(l)).Should().BeTrue();
        c[l].Flush(c.Now(l));
        c[l].RecordLog(c.Admit(l, 1, 2, 1).Ticket, op: 1, args: new byte[] { 2 }, result: default, failed: false, c.Now(l)).Should().BeTrue();
        var big = c.Admit(l, 1, 3, 1, durable: true);
        c[l].RecordLog(big.Ticket, op: 1, args: new byte[PartitionMachine<long, LongCodec>.MaxEntryBytes], result: default, failed: false, c.Now(l))
            .Should().BeTrue();
        c[l].Flush(c.Now(l));
        source.Discarded.Should().Equal(3);

        // Defensa: una llamada de la clave 3 que aun se grabase en el lote rechazado (el host no la arranca hasta asentarse el descarte).
        var late = c.Admit(l, 1, 3, 2);
        late.Kind.Should().Be(AdmissionKind.Execute);
        c[l].RecordLog(late.Ticket, op: 1, args: new byte[] { 9 }, result: default, failed: false, c.Now(l)).Should().BeTrue();

        c.Run(1000);
        foreach (long ticket in new[] { big.Ticket, late.Ticket })
        {
            Publication failed = c.PublicationsOf(l, ticket).Should().ContainSingle().Subject;
            failed.Status.Should().Be(CallStatus.Failed);
            System.Text.Encoding.UTF8.GetString(failed.Result.Span).Should().Contain("exceeds");
        }

        foreach (PartitionMachine<long, LongCodec> machine in c.Machines)
        {
            machine.State.TryGetState(2, out _).Should().BeTrue();
            machine.State.TryGetState(3, out _).Should().BeFalse("no call of key 3 is replayed");
        }
    }

    // MEM-4: un entry grande puntual no deja su capacidad en el writer de la maquina (vive lo que la replica): el siguiente uso pequeno la suelta.
    [Fact]
    public void AOneOffLargeEntryReleasesTheWriter()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: new byte[1024 * 1024]).Should().BeTrue();
        c.Flush(l);

        for (long seq = 2; seq <= 11; seq++)
        {
            c.Record(l, c.Admit(l, 1, 1, seq, ack: seq - 1).Ticket, state: new byte[100]).Should().BeTrue();
            c.Flush(l);
        }

        var writer = (System.Buffers.ArrayBufferWriter<byte>)typeof(PartitionMachine<long, LongCodec>)
            .GetField("_writer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(c[l])!;
        writer.Capacity.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    // Revision MEM-4: un grain grande y otro pequeno en cada Flush no reasignan el writer en cada Flush (se decide una vez por Flush con su
    // mayor entry; decidido por entry, el pequeno lo soltaba y el grande lo volvia a pedir al LOH).
    [Fact]
    public void AFlushThatMixesALargeAndASmallEntryKeepsTheWriter()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var field = typeof(PartitionMachine<long, LongCodec>).GetField("_writer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        object? kept = null;

        for (long seq = 1; seq <= 5; seq++)
        {
            c.Record(l, c.Admit(l, 1, 1, seq, ack: seq - 1).Ticket, state: new byte[200 * 1024]).Should().BeTrue();
            c.Record(l, c.Admit(l, 1, 2, seq, ack: seq - 1).Ticket, state: new byte[1024]).Should().BeTrue();
            c.Flush(l);

            object writer = field.GetValue(c[l])!;
            if (seq > 1) writer.Should().BeSameAs(kept, "flush {0} had a 200 KB entry", seq);
            kept = writer;
        }
    }

    [Fact]
    public void RecordWithSourceSerializesOncePerFlush()
    {
        var source = new CountingSource();
        var c = new PartitionTestCluster(raftOptions: new RaftOptions { MaxUncommittedEntries = 1 }, source: source);
        int l = c.WaitForReadyLeader();
        var node = c[l].Node;
        for (int seq = 1; seq <= 5; seq++)
        {
            c[l].Record(c.Admit(l, 1, 1, seq, ack: seq - 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        }

        source.Calls.Should().Be(0);
        c[l].Flush(c.Now(l));
        source.Calls.Should().Be(1);
        long afterFirst = node.Log.LastIndex;

        // Explicito y luego fuente en la misma clave: gana el ultimo, la fuente.
        c.Record(l, c.Admit(l, 1, 2, 1).Ticket, state: [9]).Should().BeTrue();
        c[l].Record(c.Admit(l, 1, 2, 2, ack: 1).Ticket, default, false, c.Now(l)).Should().BeTrue();

        // Propose se niega (un entry sin comprometer): la clave 2 queda serializada y preparada; Advance la propone sin
        // volver a serializar.
        c[l].Flush(c.Now(l));
        source.Calls.Should().Be(2);
        node.Log.LastIndex.Should().Be(afterFirst);
        c.Drain(l);
        node.Log.LastIndex.Should().Be(afterFirst + 1);
        source.Calls.Should().Be(2);
        c.Run(500);

        // Un Record de fuente sobre una clave ya devuelta por Propose la vuelve a marcar: el re-Flush de Advance la serializa de nuevo.
        c[l].Record(c.Admit(l, 1, 3, 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        c[l].Flush(c.Now(l));
        long afterThird = node.Log.LastIndex;
        c[l].Record(c.Admit(l, 1, 4, 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        c[l].Flush(c.Now(l));
        node.Log.LastIndex.Should().Be(afterThird);
        source.Calls.Should().Be(4);
        c[l].Record(c.Admit(l, 1, 4, 2, ack: 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        c.Drain(l);
        node.Log.LastIndex.Should().Be(afterThird + 1);
        source.Calls.Should().Be(5);
        c.Run(500);

        // Fuente y luego explicito: gana el explicito (una marca pegajosa serializaria).
        c[l].Record(c.Admit(l, 1, 5, 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        c.Record(l, c.Admit(l, 1, 5, 2, ack: 1).Ticket, state: [55]).Should().BeTrue();
        c.Flush(l);
        source.Calls.Should().Be(5);
        c.Run(500);

        // Un fallo conserva sus mutaciones: tambien marca la clave.
        c[l].Record(c.Admit(l, 1, 6, 1).Ticket, new byte[] { 0xEE }, true, c.Now(l)).Should().BeTrue();
        c.Flush(l);
        source.Calls.Should().Be(6);

        c.Run(500);
        source.Calls.Should().Be(6);
        foreach (var machine in c.Machines)
        {
            machine.State.TryGetState(1, out var state1).Should().BeTrue();
            state1.ToArray().Should().Equal(1, 0xA0);
            machine.State.TryGetState(2, out var state2).Should().BeTrue();
            state2.ToArray().Should().Equal(2, 0xA1);
            machine.State.TryGetState(3, out var state3).Should().BeTrue();
            state3.ToArray().Should().Equal(3, 0xA2);
            machine.State.TryGetState(4, out var state4).Should().BeTrue();
            state4.ToArray().Should().Equal(4, 0xA4);
            machine.State.TryGetState(5, out var state5).Should().BeTrue();
            state5.ToArray().Should().Equal(55);
            machine.State.TryGetState(6, out var state6).Should().BeTrue();
            state6.ToArray().Should().Equal(6, 0xA5);
            machine.State.Watermark(1, 1).Should().Be(5);
            machine.State.Watermark(1, 2).Should().Be(2);
            machine.State.Watermark(1, 4).Should().Be(2);
            machine.State.TryGetOutcome(1, 6, 1, out bool failed, out _).Should().BeTrue();
            failed.Should().BeTrue();
        }
    }

    [Fact]
    public void SerializeFaultLeavesFlushConsistent()
    {
        var source = new CountingSource { ThrowFor = 2 };
        var c = new PartitionTestCluster(source: source);
        int l = c.WaitForReadyLeader();
        var node = c[l].Node;
        c[l].Record(c.Admit(l, 1, 1, 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        c[l].Record(c.Admit(l, 1, 2, 1).Ticket, default, false, c.Now(l)).Should().BeTrue();
        long before = node.Log.LastIndex;

        c[l].Invoking(m => m.Flush(c.Now(l))).Should().Throw<InvalidDataException>();
        node.Log.LastIndex.Should().Be(before + 1);

        // La clave 1 ya propuesta no se repite; la 2 sigue preparada y marcada.
        source.ThrowFor = -1;
        c.Flush(l);
        node.Log.LastIndex.Should().Be(before + 2);
        c.Run(500);
        foreach (var machine in c.Machines)
        {
            machine.State.TryGetState(1, out var state1).Should().BeTrue();
            state1.ToArray().Should().Equal(1, 0xA0);
            machine.State.TryGetState(2, out var state2).Should().BeTrue();
            state2.ToArray().Should().Equal(2, 0xA1);
        }
    }

    [Fact]
    public void RecordWithoutSourceThrows()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var admission = c.Admit(l, 1, 1, 1);
        c[l].Invoking(m => m.Record(admission.Ticket, default, false, c.Now(l))).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ExpiredDurableDuplicateIsDistinguishable()
    {
        var c = new PartitionTestCluster(new PartitionOptions { DedupRetentionMs = 1000 });
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1, durable: true).Ticket, state: [1], result: [7]).Should().BeTrue();
        c.Record(l, c.Admit(l, 2, 2, 1).Ticket, state: [2]).Should().BeTrue();
        c.Flush(l);

        // Un entry de otro par, pasada la retencion, barre ambos registros.
        c.Run(1500);
        c.Record(l, c.Admit(l, 3, 3, 1).Ticket, state: [3]).Should().BeTrue();
        c.Flush(l);
        c[l].State.TryGetWatermark(1, 1, out _).Should().BeFalse();
        c[l].State.TryGetWatermark(2, 2, out _).Should().BeFalse();

        // Una repeticion vieja recrea cada par desde su ack; la del seq 1 ya no tiene resultado guardado.
        c.Record(l, c.Admit(l, 1, 1, 2, ack: 1, durable: true).Ticket, state: [1], result: [8]).Should().BeTrue();
        c.Record(l, c.Admit(l, 2, 2, 2, ack: 1).Ticket, state: [2]).Should().BeTrue();
        c.Flush(l);

        var durable = c.Admit(l, 1, 1, 1, durable: true);
        durable.Kind.Should().Be(AdmissionKind.Duplicate);
        durable.Status.Should().Be(CallStatus.Expired);
        durable.Result.IsEmpty.Should().BeTrue();
        durable.Watermark.Should().Be(2);

        var input = c.Admit(l, 2, 2, 1);
        input.Kind.Should().Be(AdmissionKind.Duplicate);
        input.Status.Should().Be(CallStatus.Ok);
        input.Result.IsEmpty.Should().BeTrue();

        c.Admit(l, 1, 1, 2, ack: 1, durable: true).Result.ToArray().Should().Equal(8);
    }

    // Tope de resultados guardados: la repeticion de un seq cuyo resultado se tiro responde Expired, tambien un fallo de un input
    // (sin el tope repetiria Failed; un Ok vacio mentiria).
    [Fact]
    public void DroppedOutcomeReplayIsExpired()
    {
        var c = new PartitionTestCluster(new PartitionOptions { MaxStoredOutcomes = 2 });
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1], result: [9], failed: true).Should().BeTrue();
        c.Record(l, c.Admit(l, 1, 1, 2, durable: true).Ticket, state: [2], result: [2]).Should().BeTrue();
        c.Flush(l);
        c.Record(l, c.Admit(l, 1, 1, 3, durable: true).Ticket, state: [3], result: [3]).Should().BeTrue();
        c.Flush(l);

        var failed = c.Admit(l, 1, 1, 1);
        failed.Kind.Should().Be(AdmissionKind.Duplicate);
        failed.Status.Should().Be(CallStatus.Expired);
        var kept = c.Admit(l, 1, 1, 2, durable: true);
        kept.Status.Should().Be(CallStatus.Ok);
        kept.Result.ToArray().Should().Equal(2);
    }

    // Lo que la replica no puede desalojar: claves preparadas sin proponer o con entries propuestos sin aplicar.
    [Fact]
    public void UnsettledKeysAreStagedOrUncommitted()
    {
        var c = new PartitionTestCluster();
        int l = c.WaitForReadyLeader();
        var unsettled = new HashSet<long>();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1]).Should().BeTrue();
        c[l].CollectUnsettled(unsettled);
        unsettled.Should().Equal(1);

        // Propuesto sin drenar: sin mayoria aun, sigue sin asentar.
        unsettled.Clear();
        c[l].Flush(c.Now(l));
        c[l].CollectUnsettled(unsettled);
        unsettled.Should().Equal(1);

        unsettled.Clear();
        c.Drain(l);
        c[l].State.TryGetState(1, out _).Should().BeTrue();
        c[l].CollectUnsettled(unsettled);
        unsettled.Should().BeEmpty();
    }

    [Fact]
    public void SnapshotCostIsAmortizedByBytes()
    {
        var c = new PartitionTestCluster(new PartitionOptions { SnapshotEveryEntries = 10 });
        int l = c.WaitForReadyLeader();
        var node = c[l].Node;
        var entries = new List<RaftEntry>();
        long seq = 0;

        // Entrada pequena sobre la clave 2; devuelve los bytes que anadio al log.
        long Tiny()
        {
            long before = node.Log.LastIndex;
            seq++;
            c.Record(l, c.Admit(l, 1, 2, seq, ack: seq - 1).Ticket, state: new byte[16]).Should().BeTrue();
            c[l].Flush(c.Now(l));
            entries.Clear();
            node.Log.Slice(before + 1, (int)(node.Log.LastIndex - before), entries);
            long bytes = 0;
            foreach (var entry in entries) bytes += entry.Data.Length;
            c.Drain(l);
            return bytes;
        }

        c.Record(l, c.Admit(l, 9, 1, 1).Ticket, state: new byte[64 * 1024]).Should().BeTrue();
        c.Flush(l);
        while (node.Log.Snapshot is null) Tiny();

        // Primer snapshot (sin uno previo, por SnapshotEveryEntries): contiene el estado de 64 KB.
        RaftSnapshot first = node.Log.Snapshot!;
        first.Data.Length.Should().BeGreaterThan(64 * 1024);

        // Maquina nueva sobre el mismo nodo (reinicio con el log conservado): el tamano del ultimo snapshot sale del log; sin eso
        // compactaria a las 10 entradas.
        node.AppliedIndex.Should().Be(first.LastIndex);
        c.Machines[l - 1] = new PartitionMachine<long, LongCodec>(node, c.Options);

        long since = 0, last = 0;
        int count = 0;
        while (node.Log.Snapshot == first)
        {
            last = Tiny();
            since += last;
            count++;
        }

        // Compacta en el primer entry que lleva los bytes aplicados a >= el ultimo snapshot, no a las 10 entradas.
        count.Should().BeGreaterThan(10 * 10);
        since.Should().BeGreaterThanOrEqualTo(first.Data.Length);
        (since - last).Should().BeLessThan(first.Data.Length);
    }

    [Fact]
    public void SnapshotMinBytesTriggersBeforeEntryCount()
    {
        var c = new PartitionTestCluster(new PartitionOptions { SnapshotEveryEntries = 1000, SnapshotMinBytes = 4096 });
        int l = c.WaitForReadyLeader();
        c.Record(l, c.Admit(l, 1, 1, 1).Ticket, state: [1]).Should().BeTrue();
        c.Flush(l);
        c[l].Node.Log.Snapshot.Should().BeNull();

        c.Record(l, c.Admit(l, 1, 2, 1).Ticket, state: new byte[8192]).Should().BeTrue();
        c.Flush(l);
        c[l].Node.Log.Snapshot.Should().NotBeNull();
    }

    [Fact]
    public void CompactsEverySnapshotInterval()
    {
        // Regla por bytes: el snapshot (decenas de bytes) es menor que lo que registran 10 entries, asi que SnapshotEveryEntries
        // sigue marcando cada compactacion; SnapshotCostIsAmortizedByBytes cubre el caso contrario.
        var c = new PartitionTestCluster(new PartitionOptions { SnapshotEveryEntries = 10 });
        int a = c.WaitForReadyLeader();
        int lagging = a % 3 + 1;
        c.Raft.Isolated.Add(lagging);

        // Solo antes de la compactacion: el rezagado solo puede conocerlo por el snapshot.
        var early = c.Admit(a, 2, 2, 1, durable: true);
        c.Record(a, early.Ticket, state: [77], result: [1]).Should().BeTrue();
        c.Flush(a);

        for (int seq = 1; seq <= 24; seq++)
        {
            var admission = c.Admit(a, 1, 1, seq, ack: seq - 1);
            admission.Kind.Should().Be(AdmissionKind.Execute);
            c.Record(a, admission.Ticket, state: [(byte)seq]).Should().BeTrue();
            c.Flush(a);
        }

        c[a].Node.Log.FirstIndex.Should().BeGreaterThan(c[lagging].Node.Log.LastIndex + 1);

        c.Raft.Isolated.Remove(lagging);
        c.Run(3000);
        var leader = c[a].State;
        var caughtUp = c[lagging].State;
        c[lagging].Node.AppliedIndex.Should().Be(c[a].Node.AppliedIndex);
        caughtUp.Watermark(1, 1).Should().Be(24);
        caughtUp.TryGetState(1, out var state).Should().BeTrue();
        state.ToArray().Should().Equal(24);
        caughtUp.Watermark(2, 2).Should().Be(1);
        caughtUp.TryGetOutcome(2, 2, 1, out _, out var result).Should().BeTrue();
        result.ToArray().Should().Equal(1);
        caughtUp.TryGetState(2, out var early2).Should().BeTrue();
        early2.ToArray().Should().Equal(77);
        caughtUp.LastTimestamp.Should().Be(leader.LastTimestamp);
        caughtUp.DedupCount.Should().Be(leader.DedupCount);
        caughtUp.KeyCount.Should().Be(leader.KeyCount);
    }

    [Fact]
    public void LeaderChangeDoesNotJumpEntryTime()
    {
        var c = new PartitionTestCluster(clockOffset: id => (id - 1) * 5_000_000L);
        int a = c.WaitForReadyLeader();
        for (int seq = 1; seq <= 3; seq++)
        {
            c.Record(a, c.Admit(a, 1, 1, seq, ack: seq - 1).Ticket, state: [(byte)seq]).Should().BeTrue();
            c.Flush(a);
            c.Run(400);
        }

        long last = c[a].State.LastTimestamp;
        last.Should().BeInRange(800, 5_000);

        c.Raft.Isolated.Add(a);
        int b = c.WaitForReadyLeader(except: a);
        c[b].State.LastTimestamp.Should().Be(last);

        long bound = last + c.Raft.Options.ElectionTimeoutMaxMs * 4L;
        var admission = c.Admit(b, 2, 1, 1);
        admission.Kind.Should().Be(AdmissionKind.Execute);
        admission.Timestamp.Should().BeGreaterThanOrEqualTo(last).And.BeLessThan(bound);

        c.Record(b, admission.Ticket, state: [9]).Should().BeTrue();
        c.Flush(b);
        c[b].State.LastTimestamp.Should().BeGreaterThanOrEqualTo(admission.Timestamp).And.BeLessThan(bound);
    }
}
