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
        var node = new RaftNode(1, Voters, new RaftOptions(), new Random(42), new HardState(2, 0), log, 0, incarnation: 1);
        long now = 2000;

        node.Tick(now);
        Take(node).Should().OnlyContain(m => m.Type == RaftMessageType.PreVote);
        node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 2, To = 1, Term = 3 }, now);
        Take(node).Should().OnlyContain(m => m.Type == RaftMessageType.Vote);
        node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 2, To = 1, Term = 3 }, now);
        node.Role.Should().Be(RaftRole.Leader);
        node.Log.LastIndex.Should().Be(3, because: "the new leader appends its no-op");
        long round = Take(node).First(m => m.Type == RaftMessageType.Append).Round;

        // El nodo 2 confirma el indice 2: una mayoria lo tiene, pero es de un termino anterior.
        node.Step(new RaftMessage { Type = RaftMessageType.AppendResponse, From = 2, To = 1, Term = 3, Index = 2, Round = round }, now);
        node.CommitIndex.Should().Be(0);

        node.Step(new RaftMessage { Type = RaftMessageType.AppendResponse, From = 2, To = 1, Term = 3, Index = 3, Round = round }, now);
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

    // Lider depuesto (a) con 40 entries sin comprometer de su termino; b compromete 40 del suyo con c y luego cae, y c gana la eleccion
    // con a ya de vuelta: c empieza a sondear a a desde su ultimo indice, justo encima del sufijo en conflicto. La pista del rechazo
    // (findConflictByTerm a los dos lados) salta todo el termino en conflicto en un rechazo; antes retrocedia un entry por ida y vuelta.
    [Fact]
    public void DeposedLeaderSuffixIsSkippedByTerm()
    {
        var cluster = new RaftTestCluster();
        var a = ElectLeader(cluster);

        cluster.Isolated.Add(a.Id);
        for (int i = 0; i < 40; i++)
        {
            a.Propose(new[] { (byte)i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(5000);
        var b = cluster.Leader!;
        b.Should().NotBeSameAs(a);
        var c = cluster.Nodes.Single(n => n.Id != a.Id && n.Id != b.Id);
        for (int i = 0; i < 40; i++)
        {
            b.Propose(new[] { (byte)(0x80 + i) }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(1000);
        b.CommitIndex.Should().Be(b.Log.LastIndex);

        int rejects = 0;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.AppendResponse && m.Reject && m.From == a.Id)
            {
                rejects++;
            }

            return false;
        };
        cluster.Isolated.Clear();
        cluster.Isolated.Add(b.Id);
        cluster.Run(5000);

        cluster.Leader.Should().BeSameAs(c);
        rejects.Should().BeInRange(1, 2);
        Entries(a.Log).Select(e => (e.Term, e.Index)).Should().Equal(Entries(c.Log).Select(e => (e.Term, e.Index)));
        a.CommitIndex.Should().Be(c.CommitIndex);
    }

    [Theory]
    [InlineData(9, 3, 9)]
    [InlineData(9, 2, 6)]
    [InlineData(9, 1, 3)]
    [InlineData(5, 0, 0)]
    [InlineData(20, 2, 6)]
    public void FindConflictByTermStopsAtTheLastIndexOfALowerOrEqualTerm(long index, long term, long expected)
    {
        // Terminos por indice: 1-3 -> 1, 4-6 -> 2, 7-9 -> 3.
        var log = new RaftLog();
        log.Append(0, 0, Enumerable.Range(1, 9).Select(i => new RaftEntry((i + 2) / 3, i, RaftEntryKind.Normal, default)).ToArray());

        log.FindConflictByTerm(index, term).Should().Be(expected);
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

        // Un rechazo obsoleto (de un prev que el lider ya no envia) no baja match ni provoca reenvios.
        int resent = 0;
        cluster.Drop = m =>
        {
            resent += m.From == leader.Id && m.To == follower.Id && m.Type is RaftMessageType.Append or RaftMessageType.Snapshot ? 1 : 0;
            return false;
        };
        var staleReject = new RaftMessage
        {
            Type = RaftMessageType.AppendResponse,
            From = follower.Id,
            To = leader.Id,
            Term = leader.Term,
            Reject = true,
            Index = oldest.Index,
            RejectHint = 0,
            Round = oldest.Round,
        };
        cluster.Deliver(staleReject);
        cluster.Deliver(staleReject);

        resent.Should().Be(0);
        leader.MatchIndexOf(follower.Id).Should().Be(match);
        leader.CommitIndex.Should().Be(commit);
    }

    [Fact]
    public void RestartedPeerStaleMatchIsNotCounted()
    {
        var node = new RaftNode(1, new[] { 1, 2, 3, 4, 5 }, new RaftOptions(), new Random(42), default, new RaftLog(), 0, incarnation: 1);
        long now = 2000;

        void Respond(int from, long index, long round, bool reject = false, long hint = 0, RaftMessageType type = RaftMessageType.AppendResponse) =>
            node.Step(new RaftMessage { Type = type, From = from, To = 1, Term = 1, Index = index, Round = round, Reject = reject, RejectHint = hint }, now);

        node.Tick(now);
        node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 2, To = 1, Term = 1 }, now);
        node.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 3, To = 1, Term = 1 }, now);
        node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 2, To = 1, Term = 1 }, now);
        node.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 3, To = 1, Term = 1 }, now);
        node.Role.Should().Be(RaftRole.Leader);
        long round = Take(node).First(m => m.Type == RaftMessageType.Append).Round;

        Respond(2, 1, round);
        Respond(3, 1, round);
        node.CommitIndex.Should().Be(1);
        node.TakeCommitted(new List<RaftEntry>());
        for (byte i = 2; i <= 10; i++)
        {
            node.Propose(new[] { i }, now);
        }

        // El par 2 confirma el 10 y cae sin que nadie mas lo tenga.
        Respond(2, 10, round);
        node.CommitIndex.Should().Be(1);
        node.Compact(1, (byte[])[.. node.SnapshotHeader(1), 1]);
        Take(node);

        // Reinicia vacio: rechaza el prev actual y recibe el snapshot; el append siguiente se pierde.
        Respond(2, 10, round, reject: true, hint: 0);
        node.MatchIndexOf(2).Should().Be(0);
        Take(node).Should().ContainSingle(m => m.To == 2).Which.Type.Should().Be(RaftMessageType.Snapshot);
        Respond(2, 1, round, type: RaftMessageType.SnapshotResponse);
        Take(node);

        // Un exito duplicado de antes del reinicio llega tarde, y el par 3 confirma el 10.
        Respond(2, 10, round);
        Respond(3, 10, round);
        node.MatchIndexOf(2).Should().Be(0);
        node.CommitIndex.Should().Be(1, because: "only the leader and peer 3 hold entry 10");

        // La siguiente ronda llega a la nueva encarnacion del par 2, que se pone al dia.
        now += 200;
        node.Tick(now);
        var probe = Take(node).Single(m => m.To == 2);
        Respond(2, probe.Index, probe.Round, reject: true, hint: 1);
        var append = Take(node).Single(m => m.To == 2);
        append.Index.Should().Be(1);
        Respond(2, 10, append.Round);

        node.MatchIndexOf(2).Should().Be(10);
        node.CommitIndex.Should().Be(10);
    }

    [Fact]
    public void RestartedPeerFirstContactBySnapshotIsFenced() => FirstSuccessfulContactIsFenced(bySnapshot: true);

    [Fact]
    public void RestartedPeerFirstContactByReorderedAppendIsFenced() => FirstSuccessfulContactIsFenced(bySnapshot: false);

    // La nueva encarnacion del par 4 no rechaza nada (snapshot, o un append con prev 0 reordenado) y su ack fantasma de antes
    // del reinicio llega despues: no debe contar para comprometer.
    static void FirstSuccessfulContactIsFenced(bool bySnapshot)
    {
        int[] voters = { 1, 2, 3, 4, 5 };
        var leader = new RaftNode(1, voters, new RaftOptions(), new Random(42), default, new RaftLog(), 0, incarnation: 1);
        long now = 2000;

        void Respond(int from, long index, long round) =>
            leader.Step(new RaftMessage { Type = RaftMessageType.AppendResponse, From = from, To = 1, Term = 1, Index = index, Round = round }, now);
        RaftMessage ToPeer4() =>
            Take(leader).Single(m => m.To == 4 && m.Type is RaftMessageType.Append or RaftMessageType.Snapshot);

        leader.Tick(now);
        leader.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 2, To = 1, Term = 1 }, now);
        leader.Step(new RaftMessage { Type = RaftMessageType.PreVoteResponse, From = 3, To = 1, Term = 1 }, now);
        leader.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 2, To = 1, Term = 1 }, now);
        leader.Step(new RaftMessage { Type = RaftMessageType.VoteResponse, From = 3, To = 1, Term = 1 }, now);
        leader.Role.Should().Be(RaftRole.Leader);
        var electionAppend = ToPeer4();
        for (byte i = 2; i <= 10; i++)
        {
            leader.Propose(new[] { i }, now);
        }

        // Ronda r1: lleva 1..10 al par 4; el ack del 10 de la encarnacion vieja queda en vuelo.
        now += 200;
        leader.Tick(now);
        var r1 = ToPeer4();
        r1.Entries.Should().HaveCount(10);
        var ghost = new RaftMessage { Type = RaftMessageType.AppendResponse, From = 4, To = 1, Term = 1, Index = 10, Round = r1.Round };
        Respond(2, 5, r1.Round);
        Respond(3, 5, r1.Round);
        leader.CommitIndex.Should().Be(5);
        leader.TakeCommitted(new List<RaftEntry>());

        var peer4 = new RaftNode(4, voters, new RaftOptions(), new Random(7), new HardState(1, 0), new RaftLog(), now, incarnation: 77);
        RaftMessage first = electionAppend;
        if (bySnapshot)
        {
            leader.Compact(5, (byte[])[.. leader.SnapshotHeader(5), 5]);
            now += 200;
            leader.Tick(now);
            first = ToPeer4();
            first.Type.Should().Be(RaftMessageType.Snapshot);
        }

        peer4.Step(first, now);
        peer4.Recovering.Should().BeTrue(because: "the leader has not fenced this incarnation yet");
        var reply = Take(peer4).Single();
        reply.Incarnation.Should().Be(77);
        leader.Step(reply, now);
        ToPeer4().Incarnation.Should().Be(77, because: "the follow-up echoes the fenced incarnation, and it is lost");

        leader.Step(ghost, now);
        Respond(2, 10, r1.Round);
        leader.MatchIndexOf(4).Should().Be(0);
        leader.CommitIndex.Should().Be(5, because: "only the leader and peer 2 hold entry 10");

        // La ronda siguiente llega a la nueva encarnacion, que se pone al dia y sale de Recovering.
        now += 200;
        leader.Tick(now);
        var toPeer4 = ToPeer4();
        for (int hop = 0; hop < 3 && leader.CommitIndex < 10; hop++)
        {
            peer4.Step(toPeer4, now);
            leader.Step(Take(peer4).Single(), now);
            toPeer4 = leader.CommitIndex < 10 ? ToPeer4() : toPeer4;
        }

        peer4.Recovering.Should().BeFalse();
        leader.CommitIndex.Should().Be(10);
    }

    [Fact]
    public void RecoveringPeerIsNotCountedUntilCaughtUp()
    {
        var cluster = new RaftTestCluster(size: 5);
        var leader = ElectLeader(cluster);
        int[] followers = cluster.Nodes.Where(n => n.Id != leader.Id).Select(n => n.Id).ToArray();
        int b = followers[0], c = followers[1];
        bool ToB(RaftMessage m) => m.From == leader.Id && m.To == b && m.Type == RaftMessageType.Append;
        bool ToC(RaftMessage m) => m.From == leader.Id && m.To == c && m.Type is RaftMessageType.Append or RaftMessageType.Snapshot;
        cluster.Isolated.UnionWith(followers[2..]);

        // Solo C recibe X: el lider y C no son mayoria de 5.
        cluster.Drop = ToB;
        leader.Propose(new byte[] { 0x10 }, cluster.Now).Should().BeTrue();
        long x = leader.Log.LastIndex;
        cluster.Run(200);
        leader.MatchIndexOf(c).Should().Be(x);
        leader.CommitIndex.Should().BeLessThan(x);

        // C reinicia vacio: su primer rechazo llega al lider y la puesta al dia hacia C se pierde.
        cluster.Restart(c);
        bool rejected = false;
        cluster.Drop = m =>
        {
            if (ToB(m) || (rejected && ToC(m)))
            {
                return true;
            }

            rejected |= m.From == c && m.Type == RaftMessageType.AppendResponse && m.Reject;
            return false;
        };
        cluster.Run(200);
        rejected.Should().BeTrue();
        cluster[c].Recovering.Should().BeTrue();

        // B recibe X: con el match fantasma de C el lider comprometeria X con solo dos copias reales.
        cluster.Drop = ToC;
        cluster.Run(200);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.MatchIndexOf(b).Should().Be(x);
        leader.MatchIndexOf(c).Should().BeLessThan(x);
        leader.CommitIndex.Should().BeLessThan(x);

        cluster.Drop = null;
        cluster.Run(1000);
        cluster[c].Recovering.Should().BeFalse();
        leader.CommitIndex.Should().BeGreaterThanOrEqualTo(x);
        Payloads(cluster.Committed[c - 1]).Should().Equal(0x10);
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
        leader.Compact(40, (byte[])[.. leader.SnapshotHeader(40), 40]);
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

    // C queda aislado mientras el lider compromete 50 entries y compacta hasta 40: al volver necesita un snapshot. Sin Run tras
    // compactar, el primer snapshot hacia C sale en el siguiente latido, ya con C conectado.
    static (RaftNode Leader, RaftNode Lagging) LagBehindCompaction(RaftTestCluster cluster, byte[]? snapshot = null)
    {
        var leader = ElectLeader(cluster);
        var lagging = Follower(cluster, leader);
        cluster.Isolated.Add(lagging.Id);
        for (byte i = 0; i < 50; i++)
        {
            leader.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(1000);
        leader.Compact(40, snapshot ?? [.. leader.SnapshotHeader(40), 40]);
        leader.Log.FirstIndex.Should().Be(41);
        return (leader, lagging);
    }

    // Snapshot de 10 bytes: la cabecera de configuracion (votantes 1-3, 6 bytes) y 4 de datos, los que se instalan.
    static readonly byte[] TenBytesBody = [1, 2, 3, 4];
    static readonly byte[] TenBytes = [.. new RaftConfig(0, [1, 2, 3]).Encode(), .. TenBytesBody];

    // Trozos de 4 bytes: 0-4, 4-8, 8-10. Cada confirmacion envia el siguiente en el acto (la entrega es inmediata: todo en el mismo tick).
    [Fact]
    public void LargeSnapshotTravelsInChunks()
    {
        var cluster = new RaftTestCluster(options: new RaftOptions { MaxAppendBytes = 4 });
        var (leader, lagging) = LagBehindCompaction(cluster, TenBytes);
        var chunks = new List<(long Offset, long Size, int Length, long At)>();
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.Snapshot && m.To == lagging.Id) chunks.Add((m.Offset, m.Size, m.Snapshot!.Data.Length, cluster.Now));
            return false;
        };
        cluster.Isolated.Clear();
        cluster.Run(1000);

        chunks.Select(c => (c.Offset, c.Size, c.Length)).Should().Equal((0L, 10L, 4), (4L, 10L, 4), (8L, 10L, 2));
        chunks.Select(c => c.At).Distinct().Should().ContainSingle();
        cluster.Installed[lagging.Id - 1].Should().ContainSingle().Which.Data.ToArray().Should().Equal(TenBytesBody);
        lagging.CommitIndex.Should().Be(leader.CommitIndex);
        leader.MatchIndexOf(lagging.Id).Should().Be(leader.Log.LastIndex);
    }

    // El segundo trozo se pierde una vez: en el siguiente latido se repite desde lo confirmado (4), no desde el principio.
    [Fact]
    public void LostChunkIsResentFromTheLastAck()
    {
        var cluster = new RaftTestCluster(options: new RaftOptions { MaxAppendBytes = 4 });
        var (leader, lagging) = LagBehindCompaction(cluster, TenBytes);
        var chunks = new List<(long Offset, long At)>();
        cluster.Drop = m =>
        {
            if (m.Type != RaftMessageType.Snapshot || m.To != lagging.Id) return false;
            chunks.Add((m.Offset, cluster.Now));
            return chunks.Count == 2;
        };
        cluster.Isolated.Clear();
        cluster.Run(3000);

        chunks.Select(c => c.Offset).Should().Equal(0, 4, 4, 8);
        (chunks[2].At - chunks[1].At).Should().BeInRange(
            cluster.Options.HeartbeatIntervalMs, 2 * cluster.Options.HeartbeatIntervalMs);
        cluster.Installed[lagging.Id - 1].Should().ContainSingle().Which.Data.ToArray().Should().Equal(TenBytesBody);
        lagging.CommitIndex.Should().Be(leader.CommitIndex);
    }

    // El seguidor responde cuantos bytes tiene de ese snapshot: 0 sin el principio (o de otro remitente), lo mismo ante un repetido,
    // y el total al completarlo, que es cuando lo instala.
    [Fact]
    public void FollowerAnswersWhatItHoldsOfTheSnapshot()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var follower = Follower(cluster, leader);
        var other = cluster.Nodes.First(n => n.Id != leader.Id && n.Id != follower.Id);
        var answers = new List<long>();
        cluster.Drop = m =>
        {
            if (m.Type != RaftMessageType.SnapshotResponse) return false;
            answers.Add(m.Offset);
            return true;
        };

        long lastIndex = leader.CommitIndex + 10;
        void Chunk(int from, int offset, int length) => cluster.Deliver(new RaftMessage
        {
            Type = RaftMessageType.Snapshot, From = from, To = follower.Id, Term = leader.Term,
            Snapshot = new RaftSnapshot(lastIndex, leader.Term, TenBytes.AsMemory(offset, length)), Offset = offset, Size = 10,
        });

        Chunk(leader.Id, 4, 4);
        Chunk(leader.Id, 0, 4);
        Chunk(leader.Id, 0, 4);
        Chunk(other.Id, 4, 4);
        Chunk(leader.Id, 4, 4);
        cluster.Installed[follower.Id - 1].Should().BeEmpty();
        Chunk(leader.Id, 8, 2);

        answers.Should().Equal(0, 4, 4, 0, 8, 10);
        var installed = cluster.Installed[follower.Id - 1].Should().ContainSingle().Subject;
        installed.LastIndex.Should().Be(lastIndex);
        installed.Data.ToArray().Should().Equal(TenBytesBody);
        follower.CommitIndex.Should().Be(lastIndex);
    }

    // Revision: la respuesta original del primer trozo llega tarde, despues de su repeticion y con el envio ya mas adelante. No debe
    // arrancar una segunda cadena de trozos (ni bajar lo confirmado): el trozo 4 sale una sola vez.
    [Fact]
    public void LateChunkAckDoesNotStartASecondStream()
    {
        var cluster = new RaftTestCluster(options: new RaftOptions { MaxAppendBytes = 4 });
        var (leader, lagging) = LagBehindCompaction(cluster, TenBytes);
        var offsets = new List<long>();
        RaftMessage? late = null;
        bool droppedEight = false, injected = false;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.SnapshotResponse && m.From == lagging.Id && late is null)
            {
                late = m;
                return true;
            }

            if (m.Type != RaftMessageType.Snapshot || m.To != lagging.Id) return false;
            offsets.Add(m.Offset);
            if (m.Offset != 8 || droppedEight) return false;
            droppedEight = true;
            return true;
        };
        cluster.Isolated.Clear();
        cluster.Run(1000, () =>
        {
            if (droppedEight && !injected)
            {
                injected = true;
                cluster.Deliver(late!);
            }
        });

        injected.Should().BeTrue();
        offsets.Should().Equal(0, 0, 4, 8, 8);
        cluster.Installed[lagging.Id - 1].Should().ContainSingle().Which.Data.ToArray().Should().Equal(TenBytesBody);
        lagging.CommitIndex.Should().Be(leader.CommitIndex);
    }

    // Revision: un snapshot a medias que ya no se completara suelta su buffer: cuando el log lo cubre y cuando cambia el termino.
    [Fact]
    public void AbandonedPartialSnapshotIsReleased()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var follower = Follower(cluster, leader);
        cluster.Drop = m => m.Type == RaftMessageType.SnapshotResponse;
        void FirstChunk(long lastIndex) => cluster.Deliver(new RaftMessage
        {
            Type = RaftMessageType.Snapshot, From = leader.Id, To = follower.Id, Term = leader.Term,
            Snapshot = new RaftSnapshot(lastIndex, leader.Term, TenBytes.AsMemory(0, 4)), Offset = 0, Size = 10,
        });

        FirstChunk(leader.CommitIndex + 2);
        follower.PartialSnapshotBytes.Should().Be(4, "the partial buffer holds what arrived, not the declared size");
        for (byte i = 0; i < 3; i++) leader.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        cluster.Run(500);
        follower.PartialSnapshotBytes.Should().Be(0);

        FirstChunk(leader.CommitIndex + 100);
        follower.PartialSnapshotBytes.Should().Be(4);
        cluster.Isolated.Add(leader.Id);
        cluster.Run(5000);
        follower.Term.Should().BeGreaterThan(leader.Term);
        follower.PartialSnapshotBytes.Should().Be(0);
    }

    [Theory]
    [InlineData(-1, 10)]
    [InlineData(8, 10)]
    [InlineData(0, -1)]
    public void InvalidChunkIsDroppedWithoutAnswer(long offset, long size)
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var follower = Follower(cluster, leader);
        var answers = 0;
        cluster.Drop = m => m.Type == RaftMessageType.SnapshotResponse && ++answers > 0;
        cluster.Deliver(new RaftMessage
        {
            Type = RaftMessageType.Snapshot, From = leader.Id, To = follower.Id, Term = leader.Term,
            Snapshot = new RaftSnapshot(leader.CommitIndex + 10, leader.Term, new byte[] { 1, 2, 3, 4 }), Offset = offset, Size = size,
        });

        answers.Should().Be(0);
        cluster.Installed[follower.Id - 1].Should().BeEmpty();
    }

    // El total del snapshot lo declara el par: el buffer a medias crece con lo recibido, no se reserva por adelantado. Un trozo de 4 B que
    // declaraba 64 MB reservaba 64 MB (y una trama con un trozo asi por particion lo multiplicaba).
    [Fact]
    public void PartialSnapshotGrowsWithWhatArrives()
    {
        var cluster = new RaftTestCluster();
        var leader = ElectLeader(cluster);
        var follower = Follower(cluster, leader);
        cluster.Deliver(new RaftMessage
        {
            Type = RaftMessageType.Snapshot, From = leader.Id, To = follower.Id, Term = leader.Term,
            Snapshot = new RaftSnapshot(leader.CommitIndex + 10, leader.Term, new byte[] { 1, 2, 3, 4 }), Offset = 0, Size = 64L << 20,
        });

        follower.PartialSnapshotBytes.Should().BeInRange(4, 1 << 20);
    }

    // Sin respuesta, un trozo se repite como mucho una vez por latido (como un Append), no en cada mensaje.
    [Fact]
    public void UnansweredChunkIsResentAtMostOncePerHeartbeat()
    {
        var cluster = new RaftTestCluster();
        var (leader, lagging) = LagBehindCompaction(cluster);
        var sentAt = new List<long>();
        cluster.Drop = m =>
        {
            if (m.Type != RaftMessageType.Snapshot || m.To != lagging.Id)
            {
                return false;
            }

            sentAt.Add(cluster.Now);
            return true;
        };
        cluster.Isolated.Clear();
        cluster.Run(900);

        leader.Role.Should().Be(RaftRole.Leader);
        sentAt.Count.Should().BeInRange(2, 900 / cluster.Options.HeartbeatIntervalMs + 1);
        sentAt.Zip(sentAt.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap >= cluster.Options.HeartbeatIntervalMs);
    }

    [Fact]
    public void LostSnapshotIsResentAfterAHeartbeat()
    {
        var cluster = new RaftTestCluster();
        var (leader, lagging) = LagBehindCompaction(cluster);
        var sentAt = new List<long>();
        cluster.Drop = m =>
        {
            if (m.Type != RaftMessageType.Snapshot || m.To != lagging.Id)
            {
                return false;
            }

            sentAt.Add(cluster.Now);
            return sentAt.Count == 1;
        };
        cluster.Isolated.Clear();
        cluster.Run(2000);

        sentAt.Should().HaveCount(2);
        (sentAt[1] - sentAt[0]).Should().BeInRange(
            cluster.Options.HeartbeatIntervalMs, 2 * cluster.Options.HeartbeatIntervalMs);
        cluster.Installed[lagging.Id - 1].Should().ContainSingle().Which.LastIndex.Should().Be(40);
        lagging.CommitIndex.Should().Be(leader.CommitIndex);
        cluster.Committed[lagging.Id - 1][^1].Index.Should().Be(leader.CommitIndex);
    }

    // Instalado pero sin respuesta: el latido que repite el trozo lleva tambien el latido vacio, que lo descubre. Como mucho una
    // repeticion y al dia en dos latidos.
    [Fact]
    public void InstalledSnapshotWithLostResponseResumesWithinTwoHeartbeats()
    {
        var cluster = new RaftTestCluster();
        var (leader, lagging) = LagBehindCompaction(cluster);
        int snapshots = 0;
        long sentAt = 0, caughtUpAt = 0;
        cluster.Drop = m =>
        {
            if (m.Type == RaftMessageType.Snapshot && m.To == lagging.Id && ++snapshots == 1)
            {
                sentAt = cluster.Now;
            }

            return m.Type == RaftMessageType.SnapshotResponse && m.From == lagging.Id;
        };
        cluster.Isolated.Clear();
        cluster.Run(2000, () =>
        {
            if (caughtUpAt == 0 && snapshots > 0 && lagging.CommitIndex == leader.CommitIndex)
            {
                caughtUpAt = cluster.Now;
            }
        });

        snapshots.Should().BeInRange(1, 2);
        cluster.Installed[lagging.Id - 1].Should().ContainSingle().Which.LastIndex.Should().Be(40);
        caughtUpAt.Should().BePositive();
        (caughtUpAt - sentAt).Should().BeLessThanOrEqualTo(2 * cluster.Options.HeartbeatIntervalMs);
        leader.MatchIndexOf(lagging.Id).Should().BeGreaterThanOrEqualTo(40);
        lagging.CommitIndex.Should().Be(leader.CommitIndex);
    }

    [Fact]
    public void NoopBypassesUncommittedLimit()
    {
        var cluster = new RaftTestCluster(options: new RaftOptions { MaxUncommittedEntries = 8 });
        var a = ElectLeader(cluster);

        // B y C reciben 8 entries de A, pero A nunca oye sus acks: quedan sin comprometer en sus logs.
        cluster.Drop = m => m.Type == RaftMessageType.AppendResponse && m.To == a.Id;
        for (byte i = 1; i <= 8; i++)
        {
            a.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        cluster.Run(200);
        foreach (var node in cluster.Nodes.Where(n => n.Id != a.Id))
        {
            (node.Log.LastIndex - node.CommitIndex).Should().BeGreaterThanOrEqualTo(8);
        }

        cluster.Drop = null;
        cluster.Isolated.Add(a.Id);
        cluster.Run(5000);

        var b = cluster.Leader!;
        b.Should().NotBeSameAs(a);
        var last = Entries(b.Log)[^1];
        last.Kind.Should().Be(RaftEntryKind.Noop);
        last.Term.Should().Be(b.Term);
        b.CommitIndex.Should().Be(last.Index);
        Payloads(cluster.Committed[b.Id - 1]).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
        b.Propose(new byte[] { 9 }, cluster.Now).Should().BeTrue();
    }

    [Fact]
    public void LeaderKeepsQuorumWhileSnapshotInFlight()
    {
        var cluster = new RaftTestCluster();
        var (leader, lagging) = LagBehindCompaction(cluster);
        var other = cluster.Nodes.First(n => n.Id != leader.Id && n.Id != lagging.Id);

        // Solo C puede confirmar rondas, y sus snapshots se pierden: sus acks llegan por los latidos vacios.
        cluster.Drop = m => m.Type == RaftMessageType.Snapshot && m.To == lagging.Id;
        cluster.Isolated.Clear();
        cluster.Isolated.Add(other.Id);
        long firstRound = cluster.Now + cluster.Options.HeartbeatIntervalMs;
        int ticks = 0, leased = 0;
        cluster.Run(3000, () =>
        {
            leader.Role.Should().Be(RaftRole.Leader);
            if (cluster.Now > firstRound)
            {
                ticks++;
                leased += leader.HasLease(cluster.Now) ? 1 : 0;
            }
        });

        leased.Should().BeGreaterThanOrEqualTo(ticks * 8 / 10);
    }

    [Fact]
    public void ProposeRefusesBeyondUncommittedLimit()
    {
        var cluster = new RaftTestCluster(options: new RaftOptions { MaxUncommittedEntries = 8 });
        var leader = ElectLeader(cluster);
        cluster.Isolated.UnionWith(cluster.Nodes.Where(n => n.Id != leader.Id).Select(n => n.Id));

        for (byte i = 1; i <= 8; i++)
        {
            leader.Propose(new[] { i }, cluster.Now).Should().BeTrue();
        }

        leader.Propose(new byte[] { 9 }, cluster.Now).Should().BeFalse();

        cluster.Isolated.Clear();
        cluster.Run(1000);
        leader.Role.Should().Be(RaftRole.Leader);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex);
        leader.Propose(new byte[] { 9 }, cluster.Now).Should().BeTrue();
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
