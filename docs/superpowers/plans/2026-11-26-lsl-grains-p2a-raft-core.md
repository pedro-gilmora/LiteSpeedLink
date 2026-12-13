# LSL Grains P2a (Raft core + deterministic simulation) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Raft core for one partition, written as a pure, deterministic state machine (no I/O, no threads, injected time and
randomness), with leader leases and memory-loss recovery. A seeded deterministic simulation proves its safety invariants under
crashes, memory loss, partitions, delays, duplicates, reordering, clock drift and pauses.

**Architecture:** `RaftNode` is driven by four inputs:
- `Tick(now)`: local monotonic milliseconds.
- `Step(message, now)`
- `Propose(data, now)`
- `Compact(index, snapshot)`

It produces outputs that the caller drains: messages to send, committed entries to apply, the hard state to persist before sending,
and snapshots to install. The algorithm is etcd-raft's "Ready" style, standard Raft (Ongaro's thesis), nothing invented:
- PreVote and CheckQuorum
- the election restriction
- commit only of current-term entries, made possible by a no-op entry at the start of each term
- log conflict truncation
- snapshots and `InstallSnapshot`
- leader leases measured from the leader's send time

Multi-Raft (many partitions per host, coalesced heartbeats), networking and grains integration are P2b/P2c, not here.

**Tech Stack:** .NET 10, C# latest, xUnit 2.8.1 + FluentAssertions. No new dependencies.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md`:
- section 5 ("Raft core: a small, purpose-written state machine")
- 6.3 (leader leases)
- 6.4 (elections, persisted hard state)
- 8 (learner rejoin, clock limits)
- 9 (deterministic simulation invariants)
- 11.3 (in-house core)

## Global Constraints

- Branch `feature/grains`. Never commit to `dev`/`main`; never push. Commit subjects `[Raft] ...` with the trailer
  `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`.
- Build and test as separate PowerShell jobs, each with a timeout:
  `$j = Start-Job { Set-Location D:\Code\MemLink; dotnet ... }; Wait-Job $j -Timeout 900 | Out-Null; Receive-Job $j; Remove-Job $j -Force`.
- Code lives in the existing runtime project `SourceCrafter.LiteSpeedLink.Grains`, namespace `SourceCrafter.LiteSpeedLink.Raft`, all
  `public`:
  - Library users never touch it.
  - It is public so P2b/P2c and the tests can use it without `InternalsVisibleTo`, which the project forbids.

  Tests go in `LiteSpeedLink.Grains.Tests/Raft/`.
- **Determinism**:
  - The core never reads a clock, `Random.Shared`, `Guid`, threads, tasks or locks.
  - Time comes from the `now` arguments.
  - Randomness comes from a `System.Random` the caller passes in (the simulation seeds it).
  - The same inputs give byte-identical outputs.
- **Allocation**: no LINQ in `Step`/`Tick`/`Propose`. Output lists are reused and drained by the caller.
- Native AOT/trim compatible: the project already sets `IsAotCompatible`/`IsTrimmable`. No reflection.
- Node ids are `int`. Terms and indexes are `long`. Entry payloads are `ReadOnlyMemory<byte>`; the core never interprets them.
- Option defaults, fixed here and used by every test:
  - `ElectionTimeoutMinMs = 1000`
  - `ElectionTimeoutMaxMs = 2000` (the timeout is drawn uniformly in [min, max) at each reset)
  - `HeartbeatIntervalMs = 200`
  - `MaxDrift = 0.01`
  - `LeaseMarginMs = 50`
  - `MaxEntriesPerAppend = 256`
- Lease formula (spec 6.3), exact: a heartbeat round sent at leader-local time `t0` and acknowledged by a majority (the leader counts
  as one) makes the lease valid while `now < t0 + ElectionTimeoutMinMs * (1 - MaxDrift) / (1 + MaxDrift) - LeaseMarginMs`.
- Comments in Spanish where clarification is needed; identifiers in English.
- Existing suites stay green: Grains.Tests (34), Partials.Tests (67), and LiteSpeedLink.Tests except `PostgresAuthorization`.

## Rulings recorded while planning

- **Learner rejoin (spec 8, rev. 3 wording corrected).** A node constructed with persisted hard state but an empty log, and no
  snapshot, starts in `Recovering`. That is how memory-only data looks after a restart.
  - A recovering node neither campaigns nor grants votes or pre-votes.
  - It still acknowledges appends, but a leader excludes it from commit counting until it has caught up.
  - It leaves `Recovering` once its log or snapshot reaches the commit index a leader sent it after its restart.
- **Hard state** = `(CurrentTerm, VotedFor)`. The caller must persist it before sending any output message of the same `Ready`
  drain. The simulation enforces this by persisting synchronously in its drain loop.
- **A majority recovering at once stays unavailable, by design** (spec 8: a majority lost memory before repair).
  - A recovering node cannot tell whether it once held entries that others still need, so it is never allowed to vote.
  - The simulation's fault injector keeps crashed or recovering voters at a minority, which is the spec's fault budget.
  - A unit test pins the unavailability: `MajorityRecoveringStaysUnavailable` in Task 3.
  - Operator reset of a fully lost group is P4/G3.
- **No ReadIndex.** Linearizable reads use the lease (spec 6.12). Leadership transfer (`TimeoutNow`) is P3: the message type is
  reserved, not implemented.
- **Votes for an existing leader.** A follower that heard from a leader within `ElectionTimeoutMinMs` ignores RequestVote and
  PreVote (leader stickiness). That rule is what makes leases safe together with CheckQuorum.

## Review Focus

1. **A node restarted with memory loss** (hard state kept, log empty) must never help elect a leader that lacks a committed entry.
   Pinned in Task 2 (`RecoveringNodeDoesNotVote`) and by simulation invariant 3 in Task 5.
2. **A leader paused longer than its lease** must report `HasLease == false` when it resumes, before any new heartbeat round is
   acknowledged. Pinned in Task 4 (`LeaseExpiresDuringAPause`) and simulation invariant 5.
3. **A deposed leader** with uncommitted entries must have them truncated when it rejoins, and must never apply them. Pinned in
   Task 3 (`ConflictingSuffixIsTruncated`) and simulation invariant 4.
4. **Duplicated and reordered messages**, including stale responses from older terms, must not move `commitIndex` backwards or
   commit entries a majority does not hold. Pinned in Task 3 (`StaleAppendResponseIsIgnored`) and by the simulation's duplication
   and reordering.
5. **A lagging follower behind a compacted log** catches up through a snapshot, not an endless append rejection loop. Pinned in
   Task 3 (`LaggingFollowerGetsASnapshot`) and by the simulation's periodic compaction.

---

### Task 1: Types and the log

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftTypes.cs`
- Create: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftLog.cs`
- Create: `LiteSpeedLink.Grains.Tests/Raft/RaftLogTest.cs`

**Interfaces (produces; all in `SourceCrafter.LiteSpeedLink.Raft`):**
- `enum RaftEntryKind : byte { Normal, Noop }`
- `readonly record struct RaftEntry(long Term, long Index, RaftEntryKind Kind, ReadOnlyMemory<byte> Data)`
- `readonly record struct HardState(long CurrentTerm, int VotedFor)`, where `VotedFor = 0` means none. Node ids are always `>= 1`.
- `sealed record RaftSnapshot(long LastIndex, long LastTerm, ReadOnlyMemory<byte> Data)`
- `enum RaftMessageType : byte { PreVote, PreVoteResponse, Vote, VoteResponse, Append, AppendResponse, Snapshot, SnapshotResponse, TimeoutNow }`
- `sealed record RaftMessage`, with properties:
  - `RaftMessageType Type`, `int From`, `int To`, `long Term`
  - `long LogTerm`, `long Index`: for Append, the previous log term and index; for votes, the candidate's last log term and index
  - `RaftEntry[] Entries` (empty array, never null)
  - `long Commit`
  - `bool Reject`, `long RejectHint` (for a conflict, the follower's last index)
  - `long Round` (the heartbeat round id, echoed in responses)
  - `RaftSnapshot? Snapshot`
- `sealed class RaftLog`:
  - `long FirstIndex { get; }`: snapshot last index + 1.
  - `long LastIndex { get; }`, `long LastTerm { get; }`
  - `RaftSnapshot? Snapshot { get; }`
  - `bool TryTerm(long index, out long term)`: false when compacted away or beyond `LastIndex`. The snapshot index returns the
    snapshot term.
  - `bool Matches(long index, long term)`: index 0 with term 0 always matches.
  - `long Append(long prevIndex, long prevTerm, ReadOnlySpan<RaftEntry> entries)`: returns the new last index, or `-1` on mismatch.
    It truncates a conflicting suffix only at the first term mismatch and never removes entries that match. That rule is what makes
    duplicated or reordered appends idempotent.
  - `void AppendLeader(RaftEntry entry)`
  - `void Slice(long from, int max, List<RaftEntry> into)`
  - `void Compact(RaftSnapshot snapshot)`: drops entries up to `snapshot.LastIndex`.
  - `void Restore(RaftSnapshot snapshot)`: replaces the log, for an installed snapshot that is newer than the log.

- [ ] **Step 1: Write the failing tests** in `RaftLogTest.cs`:
  - `EmptyLogMatchesZero`: `Matches(0, 0)` is true, and `LastIndex == 0`.
  - `AppendExtendsAndReportsLastIndex`
  - `MismatchedPrevReturnsMinusOne`
  - `ConflictTruncatesFromFirstMismatch`:
    - A log holds terms `[1,1,2]` at indexes 1..3.
    - Appending `prev=(1,1)` with entries `(2,1)` and `(3,3)` leaves `[1,1,3]`, `LastIndex == 3`.
  - `DuplicateAppendIsIdempotent`: the same append applied twice gives the same log. An older, shorter append arriving after a
    longer one does not truncate it.
  - `CompactKeepsTermOfSnapshotIndex`: after `Compact` at 2, `TryTerm(2)` returns the snapshot term, `TryTerm(1)` returns false and
    `FirstIndex == 3`.
  - `SliceRespectsMax`
  - `RestoreReplacesOlderLog`
- [ ] **Step 2: Run them to verify they fail.** Build first, then run `dotnet test LiteSpeedLink.Grains.Tests --filter FullyQualifiedName~Raft`.
- [ ] **Step 3: Implement** using a `List<RaftEntry>` plus an offset.
- [ ] **Step 4: Run the Raft tests and the full Grains.Tests**; both pass.
- [ ] **Step 5: Commit** `[Raft] Log: append with conflict truncation, compaction and snapshot restore`.

### Task 2: Node: roles, elections, hard state, recovering learners

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftOptions.cs`
- Create: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftNode.cs` (elections in this task; replication in Task 3; lease in Task 4)
- Create: `LiteSpeedLink.Grains.Tests/Raft/RaftElectionTest.cs`
- Create: `LiteSpeedLink.Grains.Tests/Raft/RaftTestCluster.cs`. This is a minimal synchronous message pump for unit tests: deliver
  everything immediately in FIFO order, with per-test drop rules. It is not the Task 5 simulation.

**Interfaces (produces):**
- `sealed class RaftOptions`, with init properties for the defaults in Global Constraints.
- `enum RaftRole : byte { Follower, PreCandidate, Candidate, Leader }`
- `sealed class RaftNode`:
  - Constructor: `RaftNode(int id, IReadOnlyList<int> voters, RaftOptions options, Random random, HardState persisted, RaftLog log, long now)`.
    `voters` includes `id`. A node with `log.LastIndex == 0`, no snapshot and `persisted.CurrentTerm > 0` starts `Recovering`.
  - State: `int Id`, `RaftRole Role`, `long Term`, `int Leader` (0 = unknown), `bool Recovering`, `HardState HardState`,
    `RaftLog Log`, `long CommitIndex`, `long AppliedIndex`.
  - Inputs:
    - `void Tick(long now)`
    - `void Step(RaftMessage message, long now)`
    - `bool Propose(ReadOnlyMemory<byte> data, long now)`: false when the node is not the leader.
  - Outputs:
    - `void TakeMessages(List<RaftMessage> into)`
    - `void TakeCommitted(List<RaftEntry> into)`: entries in order. A no-op is included and advances `AppliedIndex`.
    - `bool HardStateChanged`, cleared by `TakeMessages`.
    - `RaftSnapshot? TakeSnapshotToInstall()`
- Election behaviour, exact:
  - On election timeout, a follower that is not recovering becomes `PreCandidate`. It sends `PreVote` with `Term = term + 1`
    without changing its own term. On a majority of pre-votes, it becomes `Candidate`: term + 1, votes for itself, sends `Vote`.
  - A vote or pre-vote is granted only if:
    - the request's `(LogTerm, Index)` is at least as up to date as the receiver's last entry, and
    - the receiver is not recovering, and
    - the receiver has not heard from a leader within `ElectionTimeoutMinMs`.
  - A real vote also requires `VotedFor` to be 0 or the candidate in that term.
  - A higher term in any message makes the node a follower in that term. A higher-term PreVote is the exception: it does not bump
    the term.
  - A leader that has not heard from a majority within `ElectionTimeoutMinMs` steps down (CheckQuorum).
  - A new leader appends a `Noop` entry in its term.

- [ ] **Step 1: Write the failing tests** in `RaftElectionTest.cs`, all with 3 voters, seeded `Random(42)`, starting `now = 0` and
  advancing by `Tick` in 10 ms steps:
  - `SingleLeaderIsElected`: within 5 s of ticks, exactly one leader, with all three agreeing on term and leader.
  - `PreVoteDoesNotBumpTermOfIsolatedNode`: a node partitioned for 10 s keeps its term. On reconnection it doesn't depose the
    leader, and the leader's term is unchanged.
  - `VotesAreBoundToOneCandidatePerTerm`: in a direct `Step` test, a node that granted to 2 in term 5 rejects 3 in term 5.
  - `StaleLogCandidateLosesElection`
  - `LeaderStepsDownWithoutQuorum`: isolate the leader; it becomes follower within `ElectionTimeoutMinMs` + one tick.
  - `FollowerIgnoresVotesWhileLeaderIsAlive`
  - `RecoveringNodeDoesNotVote`: a node constructed with `HardState(3, 1)` and an empty log is `Recovering`. It rejects PreVote and
    Vote, and never campaigns over 10 s of ticks.
  - `HardStateChangesOnVote`: after granting, `HardStateChanged` is true and `HardState.VotedFor` is the candidate.
- [ ] **Step 2: Run** them (build, then the filtered test); they fail.
- [ ] **Step 3: Implement** the election part of `RaftNode`.
- [ ] **Step 4: Run** them; they pass.
- [ ] **Step 5: Commit** `[Raft] Node: PreVote/Vote elections, CheckQuorum, stickiness, persisted hard state, recovering learners`.

### Task 3: Replication, commit, snapshots

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftNode.cs`
- Create: `LiteSpeedLink.Grains.Tests/Raft/RaftReplicationTest.cs`

**Interfaces (produces):**
- On `RaftNode`: `void Compact(long index, ReadOnlyMemory<byte> snapshotData)`. It requires `index <= AppliedIndex` and builds
  `RaftSnapshot(index, termAt(index), data)`.
- Leader behaviour:
  - It keeps `next`/`match` per peer. On a rejection it sends `Append` with `prev = min(next - 1, RejectHint)`.
  - A peer whose `next` is below `Log.FirstIndex` receives a `Snapshot` message.
  - Heartbeats are empty `Append`s sent every `HeartbeatIntervalMs`, each carrying `Round` (incremented per broadcast) and
    `Commit = min(CommitIndex, match of that peer)`.
  - `CommitIndex` advances to the highest index `N` where:
    - a majority of non-recovering voters, the leader included, have `match >= N`, and
    - `term(N) == Term`.
  - A recovering peer counts once its match reaches the `CommitIndex` at the time the leader first contacted it. Recovery ends on
    the follower when its log reaches the `Commit` carried by an append that came from the current leader after its restart.
- Follower behaviour:
  - It applies `RaftLog.Append`.
  - It replies `AppendResponse(Reject, RejectHint = LastIndex, Index = new last index)`.
  - It advances `CommitIndex` to `min(leaderCommit, last new index)`.
  - A `Snapshot` message newer than its log calls `Restore` and is exposed through `TakeSnapshotToInstall()`.
- Responses from a term other than the current one are ignored. A stale `AppendResponse` cannot lower `match`.

- [ ] **Step 1: Write the failing tests** in `RaftReplicationTest.cs` (3 voters, `RaftTestCluster`):
  - `ProposalsCommitOnMajority`: 10 proposals on the leader appear in `TakeCommitted` on every node in order, after the leader's
    no-op.
  - `CommitRequiresCurrentTermEntry`:
    - Construct the Figure-8 situation by hand with direct `Step` calls.
    - An entry from a previous term replicated to a majority is not committed until an entry of the current term is.
  - `ConflictingSuffixIsTruncated`:
    - Leader A appends 3 entries, which reach no one.
    - A is isolated, B becomes leader and commits 2 entries.
    - A rejoins. A's log equals B's, and A never emitted its 3 entries through `TakeCommitted`.
  - `StaleAppendResponseIsIgnored`: delivering an old `AppendResponse` with a lower `Index` after a newer one leaves `match` and
    `CommitIndex` unchanged.
  - `LaggingFollowerGetsASnapshot`:
    - Partition C.
    - Commit 50 entries.
    - The leader calls `Compact(40, ...)`.
    - Heal: C receives a `Snapshot`, `TakeSnapshotToInstall()` returns it with `LastIndex == 40`, then C gets entries 41..50+ and
      commits them.
  - `RecoveringNodeCatchesUpAndVotesAgain`:
    - Restart C empty with its hard state.
    - It catches up through append or snapshot.
    - `Recovering` becomes false, and afterwards C grants votes normally.
  - `MajorityRecoveringStaysUnavailable`:
    - Commit entries, then restart B and C empty with their hard state while A is down.
    - Over 10 s of ticks, no leader is elected and nothing is applied.
    - When A returns, B and C catch up and a leader commits again.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** all Raft tests; they pass.
- [ ] **Step 5: Commit** `[Raft] Replication: next/match, current-term commit, conflict truncation, snapshots, learner catch-up`.

### Task 4: Leader lease

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftNode.cs`
- Create: `LiteSpeedLink.Grains.Tests/Raft/RaftLeaseTest.cs`

**Interfaces (produces):**
- `bool HasLease(long now)`: true only for a leader, while `now` is below the lease end computed from the earliest send time
  `t0` of a heartbeat round acknowledged by a majority (formula in Global Constraints).
  - Each round records `t0` at broadcast. A response with that `Round` from a peer in the current term counts toward that round.
  - When a later round reaches majority, the lease extends from that round's `t0`, never from the time of the response.
- `long LeaseEnd { get; }`, for diagnostics and tests.

- [ ] **Step 1: Write the failing tests** in `RaftLeaseTest.cs`:
  - `NoLeaseBeforeMajorityAck`: a fresh leader has `HasLease(now) == false` until a round is acknowledged.
  - `LeaseMeasuredFromSendTime`:
    - Round sent at `t0 = 1000`, responses delivered at `1900`.
    - `LeaseEnd == 1000 + 1000 * 0.99 / 1.01 - 50`, truncated to `long`.
  - `LeaseExpiresDuringAPause`:
    - The leader stops ticking for 2000 ms.
    - At resume, `HasLease(resumeNow) == false` before any new acknowledgement.
  - `DeposedLeaderHasNoLease`: a higher-term message makes `HasLease` false immediately.
  - `NoOtherLeaderWhileLeaseIsValid`:
    - With perfect clocks, isolate the leader right after an acknowledged round.
    - The remaining two elect a new leader only after the old leader's `LeaseEnd` in real time.
    - The test checks this by tracking real time in `RaftTestCluster`.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** all Raft tests; they pass.
- [ ] **Step 5: Commit** `[Raft] Leader lease measured from heartbeat send time with two-sided drift bound`.

### Task 5: Deterministic simulation with safety invariants

**Files:**
- Create: `LiteSpeedLink.Grains.Tests/Raft/Simulation/RaftSimulation.cs`
- Create: `LiteSpeedLink.Grains.Tests/Raft/Simulation/RaftSimulationTest.cs`

**Interfaces:**
- Consumes all of Tasks 1-4. Produces nothing for production code.
- Simulation model:
  - **Clock.** Discrete events on a real-time priority queue in ms. Each node's local clock is `offset + rate * realTime`, with
    `rate` drawn from `[1 - MaxDrift, 1 + MaxDrift]`.
  - **Network.** A message is delivered after a delay drawn from [1, 30] ms. Each message is dropped with probability `pDrop`,
    duplicated with probability `pDup`, and reordered naturally by the random delays.
  - **Faults**, applied at random times:
    - Partitions (random subsets, healed later).
    - A paused node: it receives no events for 0.5-3 s, and its queue is held.
    - A crash then restart: hard state is kept, the log and snapshot are lost, and the node restarts `Recovering`.
    - At any moment, at most a minority of voters may be crashed or still `Recovering` (the fault budget); crashes that would
      exceed it are skipped.
  - **Client load.** Random proposals to whoever believes it is leader. Each payload is a unique 8-byte sequence number.
  - **Compaction.** A node compacts at its applied index every 100 applied entries, with the applied sequence numbers as
    snapshot data.
  - **Persistence.** The drain loop persists the hard state before sending messages, as the Rulings section requires.
- Invariants, checked after every delivered event, with the failing seed and step reported:
  1. **Election safety:** at most one leader per term, ever.
  2. **Log matching:** any two nodes holding an entry with the same index and term hold identical prefixes up to it.
  3. **Leader completeness / no lost commits:**
     - A global oracle records every committed (index, term, payload): an index counts as committed once a majority of
       non-recovering voters hold it with that term, and the leader has committed it.
     - No node ever applies a different payload at a committed index.
     - Every leader elected later holds all committed entries, or a snapshot covering them.
  4. **State machine safety:** the sequences of applied payloads on all nodes are prefixes of one another.
  5. **Lease safety:** at any real time, at most one node has `HasLease(localNow)`. A node holding the lease at real time `t` is
     the leader of the highest term that has a committed entry by `t`.
- Liveness, as a test assertion, not an invariant: after all faults heal, a run with no faults for 20 simulated seconds elects a
  leader and commits a fresh proposal on every node.

- [ ] **Step 1: Write the simulation and the tests:**
  - `SafetyHoldsAcrossSeeds`: `[Theory]` over `(voters: 3)` and `(voters: 5)`. It runs seeds `1..N`, where `N = 300` by default,
    or `RAFT_SIM_SEEDS` when that variable is set. Each seed simulates 60 s of real time with `pDrop = 0.05`, `pDup = 0.02` and
    random faults. All invariants hold.
  - `LivenessAfterHealing`: seeds 1..50. After the faults stop, a leader is elected and a proposal commits within 20 simulated
    seconds.
  - `SeedsAreReproducible`: running the same seed twice gives identical event traces (compare a hash of the trace).
- [ ] **Step 2: Run** with the default seeds (it must finish in under 120 s on this machine). Any invariant failure is a defect in
  Tasks 1-4: fix it there, add a focused unit test that reproduces it, and record the seed in the report.
- [ ] **Step 3: Run once with `RAFT_SIM_SEEDS=3000`**, as a job with a 1800 s timeout, and record the result in the report.
- [ ] **Step 4: Run** the full Grains.Tests, then LiteSpeedLink.Tests and Partials.Tests; they pass.
- [ ] **Step 5: Commit** `[Raft] Deterministic simulation: drift, partitions, pauses, crash with memory loss, five safety invariants`.
  Mark P2a in `PLAN.md` under the grains section: Raft core done, with the test names and the seed counts run.
