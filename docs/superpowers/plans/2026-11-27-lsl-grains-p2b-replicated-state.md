# LSL Grains P2b (replicated grain state on Raft) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A deterministic partition state machine on top of `RaftNode`. It replicates keyed grain state in `State` mode, with:
- request identity and deduplication over contiguous frontiers;
- `[Durable]` replies after commit, and input replies before commit;
- the watermark, publication only under the lease and the invocation's start term, and invocation fencing;
- snapshots of states and the dedup table.

A client session core does sequencing, buffering and replay. A seeded simulation proves spec §9 invariants 1-5 under the P2a fault
model.

**Architecture:**
- `PartitionMachine<TKey, TCodec>` owns one `RaftNode` and one `PartitionState<TKey, TCodec>`.
- The host (P2c) drives it:
  - Admission: `Admit` decides execute, duplicate, park, `NotLeader` or `Electing`.
  - The handler runs outside the core. It is asynchronous and runs under the P1 per-key turn.
  - `Record` stages the outcome; `Flush` proposes one Raft entry per staged key.
  - `Advance` applies commits and fences on leadership loss. `TakePublications` yields the replies that may be sent.
- Followers hold committed state as bytes only.
- `GrainClientSession<TKey>` is the caller side: per-key sequences, the buffer above the watermark, the received frontier, and
  replay.
- No networking, partition mapping, generator integration or `Failover` event: those are P2c.

**Tech Stack:** .NET 10, C# latest, xUnit 2.8.1 + FluentAssertions. No new dependencies.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md`: 4 (input/durable rule), 6.1 (steady state, fencing),
6.2 (snapshots), 6.5 (identity, frontiers, dedup), 6.6 (watermark, replay), 6.7 (statuses), 6.12 (`CanServeLeaseRead`),
8 (limits), 9 (invariants 1-5), 11.

## Global Constraints

- Branch `feature/grains`. Never commit to `dev`/`main`; never push. Commit subjects `[Grains] ...` (`[Raft] ...` for Task 1), with
  the trailer `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`.
- Build and test as separate PowerShell jobs, each with a timeout:
  `$j = Start-Job { Set-Location D:\Code\MemLink; dotnet ... }; Wait-Job $j -Timeout 900 | Out-Null; Receive-Job $j; Remove-Job $j -Force`.
- Location:
  - Code goes in `SourceCrafter.LiteSpeedLink.Grains/Replication/`, namespace `SourceCrafter.LiteSpeedLink.Replication`, all
    `public`, for the same reason as P2a: no `InternalsVisibleTo`.
  - Tests go in `LiteSpeedLink.Grains.Tests/Replication/`.
  - Task 1 stays in `Raft/`.
- Determinism and the caller contract are the same as `RaftNode` (its class summary):
  - no clock, `Random.Shared`, `Guid`, threads, tasks or locks;
  - `now` is the node's monotonic local time;
  - not thread-safe.
- Allocation and AOT:
  - No LINQ in `Admit`/`Record`/`Flush`/`Advance`. Output lists are reused and drained by the caller.
  - Keys are generic `TKey : notnull, IEquatable<TKey>` with `TCodec : struct, IKeyCodec<TKey>` (static abstract members, so the
    JIT folds them).
  - No reflection.
- Wire format of entries and snapshots: little-endian, with lengths and sequences as unsigned LEB128 varints. Hand-written in
  `Replication/Varint.cs`; no dependency.
- Option defaults, in `PartitionOptions`, fixed here and used by every test:
  - `GapWaitMs = 1000`
  - `DedupRetentionMs = 600_000`
  - `SnapshotEveryEntries = 1024`

  On `RaftOptions` (Task 1): `MaxUncommittedEntries = 4096`.
- Status set (spec 6.7), exact: `enum CallStatus : byte { Ok, Failed, NotLeader, Electing, Retry, Pending }`.
  - `Failed`: the handler threw. That outcome is committed like any other.
  - `Retry`: the gap wait expired; the client replays from the watermark.
  - `Pending`: a duplicate of a call still in flight on this leader; the client retries after `RetryAfterMs`.
- Comments in Spanish where clarification is needed; identifiers in English.
- Existing suites stay green: Grains.Tests (94), Partials.Tests (67), and LiteSpeedLink.Tests except `PostgresAuthorization`.

## Rulings recorded while planning (my calls, user delegated)

- **Readiness of a new leader.**
  - A leader admits calls only while `node.CanServeLeaseRead(now)` holds: lease, current-term no-op committed, applied >= commit.
    Until then it answers `Electing(RetryAfterMs = HeartbeatIntervalMs)`.
  - At that point committed state equals the whole log, so the leader's tentative frontiers start equal to the committed ones, and
    live activations are rebuilt lazily from committed bytes.
  - No uncommitted state from an older term is ever executed against.
- **One Raft entry per key per flush** (spec 6.1 step 3). An entry carries:
  - the leader timestamp;
  - the key;
  - an optional new state (absent when every call failed or left the state unchanged);
  - the call records, each with client id, seq, the client's ack frontier, flags (durable, failed) and result bytes (durable or
    failed only).
- **Client ack frontier** (spec 6.5, the "client-received frontier").
  - Each request carries `ClientAck`, the contiguous prefix of its own seqs for that key whose final replies it has received.
  - Stored results with `seq <= ClientAck` are dropped on apply. That is one varint on the wire in P2c.
  - *Superseded by later rulings:* the ack is `min(received prefix, highest watermark seen)`, never above a committed watermark
    (Task 3); the entry stores it as the varint delta `Seq - ClientAck` (final review).
- **Dedup expiry is by entry timestamps,** never local clocks, so every replica and every snapshot agree.
  - A `(client, key)` record whose last touch is older than `DedupRetentionMs` before the applying entry's timestamp is removed.
  - A replay older than that re-executes (or, for a `[Durable]` call, may get its reply without the stored result). This is a
    stated limit, recorded in the spec §8 edit of Task 5.
- **Baseline for an unknown `(client, key)`** (new client, or record expired):
  - The baseline is the request's `ClientAck`: the first accepted seq is `ClientAck + 1`, and a new client starts at 1.
  - Every seq above `ClientAck` is unreceived and will be replayed in order, so nothing in flight is skipped.
  - This applies in `PartitionState.Apply` (no record: require `Seq > ClientAck`, the record starts at `Applied = Seq`; this
    tolerates a record swept between admission and apply) and in Task 3 admission (the frontiers of an unknown pair are the
    request's `ClientAck`, found with `TryGetWatermark`).
  - Admission validates `Seq >= 1` and `0 <= ClientAck < Seq`; anything else is `Rejected`/`Retry`, never proposed.
  - Task 5 amendment: a *known* pair never stays below the request's `ClientAck` either. Admission frontier =
    `max(tentative, ClientAck)`, and `Apply` requires `Seq == max(Applied, ClientAck) + 1`. After an expiry, an old replay can
    re-create the record below the client's ack; waiting for seqs the client will never resend stalled the pair (simulation seeds
    95 and 2474).
- **Client confirmation** (Task 5 amendment): `GrainClientSession.HasUnconfirmed(key)` is true for every buffered entry with no
  final reply or above the watermark. The host resends them (`RequestConfirm` + `TakeReplay`) within `DedupRetentionMs / 4` of
  idleness on the key. Checking only received-but-uncovered entries let an unreceived, covered input outlive its record
  (simulation seeds 2 and 20).
- **Entry time base.**
  - Entry timestamps continue the log's own time, not each leader's monotonic origin.
  - `PartitionState.LastTimestamp` (the max applied entry timestamp, kept in the snapshot) is the base.
  - At readiness, a leader sets `_stampBase = State.LastTimestamp - now`, and stamps `max(lastStamp, now + _stampBase)`.
  - So a leader change never jumps the expiry clock. The time between leaders is not counted, which only lengthens retention.
- **A handler failure consumes the seq.** It is recorded with `Failed` and its error bytes. A replay returns the same failure, and
  later seqs never park on it.
- **Duplicate of an in-flight call** on the same leader: `Pending(RetryAfterMs = HeartbeatIntervalMs)`, never a second execution.
- **Publication gate** (spec 6.1 steps 6-7): an `Ok` or `Failed` publication is emitted only while:
  - `node.HasLease(now)`, and
  - `ticket.StartTerm == node.Term`, and
  - the role is Leader.

  Otherwise it is held. On a term change or loss of leadership it becomes `NotLeader(hint)`.
  *Superseded by later rulings:* `NotLeader(hint)` when the leader is known, `Electing` when it is unknown, both with watermark 0.
- **Invocation fencing:**
  - `Record` refuses tickets whose start term is no longer current.
  - On leadership loss, `ActivationEpoch` increments (the host discards live activations), every open ticket fails `NotLeader`,
    and parked calls fail `NotLeader`. *Superseded:* `NotLeader(hint)`, or `Electing` when the leader is unknown.
- **Snapshots:** every `SnapshotEveryEntries` applied entries, `Advance` calls `node.Compact(applied, state.WriteSnapshot())`.
- **Out of scope here:**
  - networking, partition mapping and rendezvous, the leader cache, `Failover` event, generator partials, kill-the-leader e2e (P2c);
  - streams and `Rewind`, `[ReadOnly]` stale reads, `Log` mode, `ctx.Random`, `[Deactivate]` (P3);
  - grain-to-grain calls: the core already treats the calling grain as an ordinary client; ids are derived in P2c.

## Review Focus

1. **Leadership lost between `Record` and publication:** no `Ok` is ever published; the client gets `NotLeader`, replays, and
   dedup prevents a double apply. Pinned in Task 3 (`LostLeadershipNeverPublishesOk`) and simulation invariants 1 and 3.
2. **A replayed request whose original was proposed by the old leader and committed by the new one** must be deduplicated. A
   `[Durable]` replay gets the stored result from the entry. Pinned in Task 3 (`ReplayOfCarriedOverEntryIsDeduplicated`) and
   simulation invariant 3.
3. **A duplicate arriving while the original is still in flight** on the same leader never executes twice. Pinned in Task 3
   (`InFlightDuplicateIsPending`).
4. **A failed handler** consumes its seq. A replay of a failed `[Durable]` call returns the same failure, and later seqs proceed.
   Pinned in Task 3 (`HandlerFailureConsumesSeq`).
5. **A replica restored from a snapshot** answers dedup, watermark and expiry exactly like one that applied every entry. Pinned in
   Task 2 (`SnapshotRestoreIsEquivalentToReplay`) and by the simulation's compaction and crashes.

---

### Task 1: Raft prerequisites: snapshot-in-flight throttling, uncommitted limit

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftNode.cs`, `Raft/RaftOptions.cs`
- Test: `LiteSpeedLink.Grains.Tests/Raft/RaftReplicationTest.cs`

**Interfaces (produces):**
- `RaftOptions.MaxUncommittedEntries` (init, default 4096; the ctor validates > 0).
- `RaftNode.Propose` returns false while `Log.LastIndex - CommitIndex >= MaxUncommittedEntries`.
- Snapshot sending:
  - The leader sends a `Snapshot` to a peer at most once per `ElectionTimeoutMinMs`, unless the peer answers with a
    `SnapshotResponse` rejection or a new term starts.
  - Heartbeats to that peer continue as empty `Append`s carrying `Round`, so its acks still count toward CheckQuorum and the
    lease. A peer's rejected-append reply during the in-flight window does not trigger another snapshot.

- [ ] **Step 1: Write the failing tests:**
  - `SnapshotIsNotResentEveryHeartbeat`: C lags behind a compacted log. Its snapshot messages are dropped. Over 900 ms (4
    heartbeats) the leader sends C exactly 1 `Snapshot`.
  - `LostSnapshotIsResentAfterElectionTimeout`: the first snapshot is dropped. A second is sent no earlier than
    `ElectionTimeoutMinMs` after the first, and C then catches up and commits.
  - `LeaderKeepsQuorumWhileSnapshotInFlight`:
    - B is isolated and C is behind a compaction, with snapshots dropped for 3 s.
    - The leader stays Leader.
    - It holds `HasLease` for at least 80% of the ticks after the first round, which proves C's heartbeat acks count.
  - `ProposeRefusesBeyondUncommittedLimit`: with `MaxUncommittedEntries = 8` and both followers isolated, the 8th proposal
    succeeds and the 9th returns false. After healing and commit, proposals succeed again.
- [ ] **Step 2: Run** (build, then the filtered tests); they fail.
- [ ] **Step 3: Implement** in `RaftNode`. Use a per-peer `_snapshotSentAt` array, reset in `BecomeLeader`. The 4 existing
  simulation tests must stay green.
- [ ] **Step 4: Run** all Raft tests, including the simulation; they pass.
- [ ] **Step 5: Commit** `[Raft] Snapshot-in-flight throttling and uncommitted-entry limit`.

### Task 2: Codec and committed partition state

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/Replication/Varint.cs`, `IKeyCodec.cs`, `PartitionOptions.cs`, `KeyEntry.cs`,
  `PartitionState.cs`
- Test: `LiteSpeedLink.Grains.Tests/Replication/PartitionStateTest.cs` (with a `LongCodec : IKeyCodec<long>` test helper)

**Interfaces (produces):**
- `public interface IKeyCodec<TKey>`:
  - `static abstract void Write(IBufferWriter<byte> writer, TKey key)`
  - `static abstract TKey Read(ref ReadOnlySpan<byte> source)` (advances `source`)
- `public static class Varint`:
  - `Write(IBufferWriter<byte>, ulong)`
  - `ulong Read(ref ReadOnlySpan<byte>)`
  - `WriteBytes`/`ReadBytes` with a length prefix
- `public sealed class PartitionOptions`: init properties with the defaults in Global Constraints.
- `public readonly record struct CallRecord(ulong ClientId, long Seq, long ClientAck, bool Durable, bool Failed, ReadOnlyMemory<byte> Result)`
- `public readonly record struct KeyEntry<TKey>(long Timestamp, TKey Key, bool HasState, ReadOnlyMemory<byte> State, CallRecord[] Calls)`
- `public static class KeyEntryCodec<TKey, TCodec>`:
  - `static void Write(IBufferWriter<byte>, in KeyEntry<TKey>)`
  - `static KeyEntry<TKey> Read(ReadOnlyMemory<byte>)`
  - The leading byte is a format tag `1`.
- `public sealed class PartitionState<TKey, TCodec>`:
  - `void Apply(in KeyEntry<TKey> entry)`: sets the state if `HasState`. For each call, in order:
    - it requires `Seq == Applied + 1` for that `(client, key)` and throws `InvalidOperationException` otherwise (the leader
      guarantees the order; a violation is a bug);
    - it sets `Applied = Seq` and `LastTouched = Timestamp`;
    - it stores `Result` (or the failure) when `Durable || Failed`;
    - it drops stored results with `seq <= ClientAck`.

    Then it runs the expiry sweep: at most once per `DedupRetentionMs / 4` of entry time, remove records with
    `LastTouched < Timestamp - DedupRetentionMs`.
  - `long Watermark(ulong clientId, TKey key)`: the applied prefix, 0 when unknown.
  - `bool TryGetOutcome(ulong clientId, TKey key, long seq, out bool failed, out ReadOnlyMemory<byte> result)`: true only for a
    stored durable or failed outcome.
  - `bool TryGetState(TKey key, out ReadOnlyMemory<byte> state)`
  - `void WriteSnapshot(IBufferWriter<byte>)`
  - `static PartitionState<TKey, TCodec> ReadSnapshot(ReadOnlyMemory<byte>, PartitionOptions)`: the snapshot carries states, dedup
    records with their stored outcomes, and the expiry sweep cursor.
  - `int KeyCount`, `int DedupCount` (diagnostics and tests).

- [ ] **Step 1: Write the failing tests:**
  - `VarintRoundTrips`: 0, 127, 128, `ulong.MaxValue`.
  - `KeyEntryRoundTrips`: 3 calls with mixed flags; bytes equal after write, read, write.
  - `WatermarkIsContiguousApplied`: apply seqs 1, 2, 3 for one client and key; the watermark is 3, and another client's is 0.
  - `OutOfOrderApplyThrows`: applying seq 3 after 1 throws.
  - `DurableResultKeptUntilClientAck`:
    - The seq 1 result is stored.
    - A later call with `ClientAck = 1` drops it, and `TryGetOutcome` is then false.
  - `FailedOutcomeIsStored`: a failed input call stores the failure, so a replay can return it.
  - `DedupExpiresByEntryTimestamp`:
    - Touched at t = 0, an entry at t = 600_001 from another client removes the record (`Watermark == 0`).
    - At t = 599_999 it stays.
  - `SnapshotRestoreIsEquivalentToReplay`:
    - 200 random entries (`Random(7)`), with a snapshot taken at entry 120.
    - A state restored at 120 that applies 121..200 equals the full replay in watermarks, outcomes, states and `DedupCount`, for
      every client and key used.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.** Dedup is a `Dictionary<(ulong, TKey), DedupRecord>` with a class record holding a small
  `List<(long Seq, bool Failed, ReadOnlyMemory<byte> Result)>`. The expiry sweep is a full scan; mark it with a
  `ponytail: O(n) por barrido, cada DedupRetentionMs/4; cola por tiempo si pesa` comment.
- [ ] **Step 4: Run** them; they pass.
- [ ] **Step 5: Commit** `[Grains] Replication: key entry codec, committed partition state, dedup with ack and expiry, snapshots`.

### Task 3: Partition machine (leader pipeline, fencing, publication gate)

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/Replication/CallTypes.cs`, `PartitionMachine.cs`
- Test: `LiteSpeedLink.Grains.Tests/Replication/PartitionMachineTest.cs`, plus
  `LiteSpeedLink.Grains.Tests/Replication/PartitionTestCluster.cs`. The cluster wraps `RaftTestCluster`, with one
  `PartitionMachine` per node. After each drain it calls `Advance` and `TakePublications`.

**Interfaces:**
- Consumes `RaftNode` (with Task 1) and `PartitionState`/`KeyEntryCodec` (Task 2).
- Produces:
  - `public enum CallStatus : byte { Ok, Failed, NotLeader, Electing, Retry, Pending }`
  - `public enum AdmissionKind : byte { Execute, Duplicate, Parked, Rejected }`
  - `public readonly record struct CallRequest<TKey>(ulong ClientId, TKey Key, long Seq, long ClientAck, bool Durable)`
  - `public readonly record struct Admission(AdmissionKind Kind, long Ticket, long StartTerm, long Timestamp, CallStatus Status, ReadOnlyMemory<byte> Result, long Watermark, int LeaderHint, int RetryAfterMs)`
    - `Ticket` is unique per machine and never reused.
    - `Timestamp` is the leader-local `now` stamped as `ctx.Clock`.
    - For `Duplicate`, `Status`/`Result` are the stored outcome (`Ok` with empty `Result` for inputs).
  - `public readonly record struct Publication(long Ticket, CallStatus Status, ReadOnlyMemory<byte> Result, long Watermark, int LeaderHint, int RetryAfterMs)`
  - `public sealed class PartitionMachine<TKey, TCodec>`:
    - `PartitionMachine(RaftNode node, PartitionOptions options)`
    - `RaftNode Node { get; }`, `PartitionState<TKey, TCodec> State { get; }`, `long ActivationEpoch { get; }`
    - `Admission Admit(in CallRequest<TKey> request, long now)`
    - `bool Record(long ticket, bool hasState, ReadOnlyMemory<byte> newState, ReadOnlyMemory<byte> result, bool failed, long now)`
    - `void Flush(long now)`
    - `void Advance(long now)`: the caller invokes it after its `RaftNode` drain steps 1-2. It performs steps 3-5 itself: it
      takes the snapshot and committed entries and applies them.
    - `void TakePublications(List<Publication> into, long now)`: gates `Ok`/`Failed` on `HasLease(now)`; call it right after `Advance` with the same `now`
- Admission rules, in order:
  1. Not Leader: `Rejected`, with `NotLeader(LeaderHint = node.Leader)` when the leader is known, else
     `Electing(RetryAfterMs = ElectionTimeoutMinMs)`.
  2. Not `CanServeLeaseRead(now)`: `Rejected`, `Electing(RetryAfterMs = HeartbeatIntervalMs)`.
  3. `Seq <= committed watermark`: `Duplicate` with the stored outcome, or `Ok`/empty when none is stored (an input, or a result
     already acked).
  4. `Seq <= tentative frontier` (staged or proposed, not committed): `Rejected`, `Pending(RetryAfterMs = HeartbeatIntervalMs)`.
  5. `Seq == tentative + 1`, with no open ticket for that `(client, key)`: `Execute`.
  6. Otherwise: `Parked`, with a ticket.
     - When its predecessor records, the same ticket comes back as an `Execute` admission through `TakeReleased`.
     - If the gap isn't filled within `GapWaitMs`, it publishes `Retry`.
- Parked release: `void TakeReleased(List<Admission> into)`. The caller runs the handler for each released admission and then
  calls `Record`.
- A `Duplicate` or `Rejected` admission is itself the reply. Rule 2 already required `CanServeLeaseRead`, so the gate holds at
  that moment.
- `Record` semantics:
  - It returns false (and publishes `NotLeader`) if the ticket's start term is not the current term or the node is not Leader.
    *Superseded:* the fence already closed the ticket and published `NotLeader(hint)`/`Electing`; `Record` only returns false.
  - Otherwise it stages the call into the key's pending batch (coalesced: the last `hasState` wins) and advances the tentative
    frontier.
  - An input (`!Durable`) queues its publication immediately (`Ok`, or `Failed` with the result, plus the current committed
    watermark).
  - A `[Durable]` call publishes once its entry is applied.
  - *Superseded (final review):* only a successful input publishes at `Record`; any failed call publishes once its entry is
    applied, with the stored outcome.
- `Flush` proposes one entry per staged key. A key whose `Propose` returns false stays staged. *Superseded (final review):* it
  proposes with `send: false` and calls `RaftNode.Replicate` once, so the batch goes out in one round; `Advance` re-flushes
  staged keys.
- `Advance`:
  - It applies committed entries and resolves durable publications. For each applied call record with an open ticket, it
    publishes the stored outcome plus the new watermark.
  - It expires parked tickets.
  - It compacts every `SnapshotEveryEntries`.
  - It detects a term or role change: `ActivationEpoch++`, all open, parked and held tickets publish `NotLeader`, and the tentative
    frontiers reset. *Superseded:* `NotLeader(hint)`, or `Electing` when the leader is unknown.
- Publication gate: see Rulings. Held publications are retried on every `Advance`/`TakePublications`. *Superseded:* they leave
  only through `TakePublications(into, now)`; a fence turns them into `NotLeader(hint)`/`Electing`.

- [ ] **Step 1: Write the failing tests** (3 voters, `PartitionTestCluster`, `LongCodec`):
  - `InputRepliesBeforeCommitDurableAfter`:
    - An input publication appears before its entry commits.
    - A durable one appears only after commit, with the watermark equal to its seq.
  - `CoalescesStateOncePerKeyPerFlush`:
    - 5 calls on key 1 plus 2 on key 2, then one `Flush`: exactly 2 proposals.
    - The followers' `TryGetState` equals the last state of each key.
  - `DuplicateReturnsStoredOutcome`: a durable seq 1 committed, then a replay of seq 1, gives `Duplicate` with the same result
    bytes.
  - `InFlightDuplicateIsPending`: seq 1 is recorded but not committed; admitting seq 1 again gives `Pending`.
  - `GapParksThenReleases`: seq 2 before seq 1 is `Parked`. Recording seq 1 releases seq 2 via `TakeReleased`.
  - `GapTimesOutWithRetry`: seq 3 parked alone publishes `Retry` after 1000 ms.
  - `HandlerFailureConsumesSeq`:
    - A durable seq 1 records `failed`.
    - Its replay returns `Failed` with the same bytes.
    - Seq 2 executes.
  - `LostLeadershipNeverPublishesOk`:
    - The leader records an input, then is isolated before the publication drains, and loses its lease.
    - No `Ok` publication is emitted for that ticket. It publishes `NotLeader` after step-down, and `ActivationEpoch` has
      incremented.
  - `StaleTicketCannotRecord`: a ticket admitted in term T is recorded after a re-election in T+2 on the same node; it returns
    false and publishes `NotLeader`.
  - `NewLeaderAnswersElectingUntilReady`:
    - Right after election, before the no-op commits, `Admit` gives `Electing`.
    - After the no-op is applied it gives `Execute`, with tentative frontiers equal to the committed ones.
  - `ReplayOfCarriedOverEntryIsDeduplicated`:
    - Leader A proposes durable seq 1, which reaches B but not C. A is then isolated.
    - B becomes leader and commits it (via its no-op).
    - The client replays seq 1 to B and gets `Duplicate` with A's result. The handler ran once.
  - `CompactsEverySnapshotInterval`: with `SnapshotEveryEntries = 10`, after 25 entries `Node.Log.FirstIndex > 1`, and a lagging
    follower catches up via snapshot with an equal `State`.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** all Grains.Tests; they pass.
- [ ] **Step 5: Commit** `[Grains] Replication: partition machine with admission, coalesced proposals, lease-gated publication and fencing`.

### Task 4: Client session core

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/Replication/GrainClientSession.cs`
- Test: `LiteSpeedLink.Grains.Tests/Replication/GrainClientSessionTest.cs`

**Interfaces:**
- Consumes `CallStatus`, `CallRequest<TKey>` (Task 3).
- Produces `public sealed class GrainClientSession<TKey> where TKey : notnull, IEquatable<TKey>`:
  - `GrainClientSession(ulong clientId)`: the id comes from the caller. In P2c it is a random 64-bit value per client instance.
  - `CallRequest<TKey> Next(TKey key, bool durable, ReadOnlyMemory<byte> payload)`:
    - assigns `seq = last + 1` for the key;
    - sets `ClientAck` to the key's received frontier;
    - buffers `(request, payload)`.
  - `void OnReply(TKey key, long seq, CallStatus status, long watermark)`:
    - `Ok`/`Failed` mark the seq received; the received frontier is the contiguous prefix.
    - It drops buffered requests with `seq <= watermark` that are also received. A request is never dropped before it is received
      or covered by the watermark.
    - `NotLeader`/`Electing`/`Retry`/`Pending` mark the key as needing replay. *Superseded (Task 4):* `Pending` retries only its
      seq; `NotLeader`/`Electing`/`Retry`/connection loss replay the whole buffer.
  - `bool NeedsReplay(TKey key)`
  - `void TakeReplay(TKey key, List<(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload)> into)`:
    - all buffered requests above the key's watermark that are not yet received, in seq order, with the same ids;
      *superseded (Task 4):* every buffered request that is not received or is above the watermark;
    - each carries the current `ClientAck`;
    - it clears the replay flag.
  - `int Buffered(TKey key)` (tests)

- [ ] **Step 1: Write the failing tests:**
  - `SeqsArePerKeyAndContiguous`
  - `AckIsContiguousReceivedPrefix`: replies for 1 and 3 give ack 1, and after 2 the ack is 3.
  - `BufferDropsOnlyReceivedAndCoveredByWatermark`
  - `ReplayIsInOrderWithSameIds`: after `NotLeader`, the replay holds the unreceived requests above the watermark in order with
    the same seqs. *Superseded (Task 4):* plus the received ones above the watermark and the unreceived covered ones.
  - `NewCallsAfterReplayContinueTheSequence`
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** them; they pass.
- [ ] **Step 5: Commit** `[Grains] Replication: client session with per-key sequences, ack frontier, buffer and replay`.

### Task 5: Grains simulation (spec §9 invariants 1-5)

**Files:**
- Create: `LiteSpeedLink.Grains.Tests/Replication/Simulation/GrainSimulation.cs`,
  `LiteSpeedLink.Grains.Tests/Replication/Simulation/GrainSimulationTest.cs`
- Modify: `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` (§8: the dedup retention limit), `PLAN.md`
  (P2b entry)

**Interfaces:**
- Consumes Tasks 1-4.
- The model is the P2a simulation's: drift, delays, drop/dup, partitions including one-way cuts, pauses, crash with memory loss,
  the fault budget and the worst-case timing bias. Reuse it by composition or by extracting shared parts from `RaftSimulation.cs`;
  do not fork-copy it. The partition and client layer is added on top.
- **Clients:**
  - 3 clients on hosts that never crash. Each has a `GrainClientSession<long>` and talks to the node it believes is leader. Client
    messages use the same delay, drop and duplicate model.
  - On a timeout of `2 * ElectionTimeoutMaxMs`, or on `NotLeader`/`Electing`/`Retry`/`Pending`, a client switches to the hint or
    the next node, and replays before issuing new calls. *Superseded:* `Pending` and `Retry` keep the node; `Electing` with a
    hint (a leader not yet ready) retries the hinted node.
- Load: random inputs and durable calls over 8 keys.
- **Handler:**
  - It is deterministic. The state is `(count, hash)`, where the hash folds `(clientId, seq)`.
  - A durable call returns the new count.
  - About 2% of calls throw, chosen by a hash of `(clientId, seq)` so a replay doesn't change the outcome. *Superseded (final
    review):* about 1% more throw by a hash of `(count, clientId, seq)`, so a failure published before commit would be caught.
  - It runs synchronously at `Admit` time when the result is `Execute`, under the simulation's own per-key turn.
- **Invariants,** checked after every event, reporting the seed and step:
  1. **Publication safety:** every `Ok`/`Failed` publication is emitted while its node has `HasLease(localNow)`, and its ticket's
     start term equals the node's term. Plus all P2a Raft invariants, unchanged.
  2. **Committed state** is never lost: the canonical applied stream of `KeyEntry`s is a prefix-consistent sequence across nodes
     (P2a invariant 4, at the entry level).
  3. **At most once:** across the canonical applied stream, each `(clientId, key, seq)` appears in at most one call record. Every
     node's `(count, hash)` per key equals the fold over that stream.
  4. **Watermark safety:** every watermark a client receives for `(client, key)` is at most the canonical committed frontier of
     that pair at that real time.
  5. **Eventually exactly once (liveness,** checked at the end of `LivenessAfterHealing`): after the faults stop plus 20 simulated
     seconds,
     - every seq each client issued is applied exactly once;
     - every client's buffers are empty;
     - every durable reply the client received for a seq equals the stored outcome in the stream (results stable across replays).
- **Tests:**
  - `GrainSafetyHoldsAcrossSeeds`: `[Theory]` over 3 and 5 voters. Seeds `1..N`, with `N = 300` or `RAFT_SIM_SEEDS`; 60 s per seed.
  - `GrainLivenessAfterHealing`: seeds 1..50.
  - `GrainSeedsAreReproducible`
  - The default run must stay under 120 s, with the P2a simulation included.

- [ ] **Step 1: Write the simulation and the tests.**
- [ ] **Step 2: Run** with the default seeds. Any invariant failure is a defect in Tasks 1-4 (or P2a): fix it there, add a focused
  unit test, and record the seed in the report.
- [ ] **Step 3: Run once with `RAFT_SIM_SEEDS=3000`** as a job with an 1800 s timeout, and record the result.
- [ ] **Step 4: Run** the full Grains.Tests, then LiteSpeedLink.Tests and Partials.Tests; they pass.
- [ ] **Step 5: Update the spec and PLAN.md.**
  - Spec §8 gets one bullet: a replay older than `DedupRetentionMs` (default 10 min) re-executes.
  - PLAN.md gets the P2b entry: test names, seed counts, rulings, deferred items.
- [ ] **Step 6: Commit** `[Grains] Simulation: replicated grain state, dedup, watermark and replay invariants`.
