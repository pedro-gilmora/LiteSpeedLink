# LSL Grains P3a: Planned Handoff Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A host that stops on purpose hands each partition it leads to a caught-up follower first (Raft leadership transfer), so a rolling restart under load loses and duplicates nothing and clients see a pause of about one round trip instead of an election timeout.

**Architecture:** Three layers, bottom up.
1. `RaftNode`: leadership transfer with `TimeoutNow`, a transfer vote that may bypass stickiness only for the leader the voter follows, and a lease the leader gives up before sending `TimeoutNow`.
2. `PartitionMachine` and `PartitionReplica`: a handoff that stops admitting calls, lets in-flight calls commit and publish under the lease, then transfers.
3. `GrainsHost` and `GrainsNode`: a handoff of every led partition, in batches and bounded by a timeout, run from `DisposeAsync`. The generated `StopGrainsAsync` therefore gets it without generator changes.

**Tech Stack:** C# / .NET 11, xUnit + FluentAssertions, the deterministic `RaftSimulation` and `GrainSimulation`, `NetworkTest` (three hosts on 127.0.0.1-3 over mTLS).

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` §6.3 (leases), §6.4 (elections), §6.8 (planned handoff) and §9 (P3 acceptance: "Rolling restart under load: zero lost or duplicated writes").

## Global Constraints

- Project rules (copied from the repo instructions):
  - Everything known at compile time is decided by the generator; there is no runtime negotiation or handshake.
  - Data-exchange economics come first: add bytes only where needed.
  - Every implemented plan item ships with a test or a POC.
- Measurement rule (from the user): every change is measured A/B and kept only if it is no worse than +3% time and adds no bytes per call. The A/B uses `LiteSpeedLink.Benchmarks.Orleans --probe 15` and `--alloc 50000`, with 3 interleaved pairs, results under the session folder `files/bdn-parity/p3a/`.
- Wire format: only the message types that need a new field pay for it. `RaftWire` writes `Offset` and `Size` only for `Snapshot` and `SnapshotResponse` (see `RaftWire.WriteMessage`); the new field follows the same pattern.
- Raft safety must hold under the existing simulations at 3000 seeds (`RAFT_SIM_SEEDS=3000`) with 3 and 5 voters. Liveness tests (`LivenessAfterHealing`, `GrainLivenessAfterHealing`) must pass.
- No LSL (non-grains) or DI changes; those need the user's approval.
- Windows/PowerShell. Every build, test and benchmark runs as its own `Start-Job` with `Wait-Job -Timeout`; never chain a build and tests in one command. Keep each command under 25 minutes. Never stage `test/POC/`.
- Commit after each task with the trailer `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>` and the subject prefix `[Grains] `.

## Review Focus

1. A delayed transfer `Vote` that reaches a voter after a newer leader took over must not bypass that newer leader's stickiness. The newer leader's lease must stay safe. Pinned by `StaleTransferVoteDoesNotBypassANewLeader`.
2. An aborted transfer (the target is dead or `TimeoutNow` is lost) must leave the old leader leading, with a lease built only from rounds sent after the abort. Pinned by `AbortedTransferResumesWithAFreshLease`.
3. A call that arrives during a handoff must never be lost. It answers `Electing(hint = target)` and the router retries on the target. Pinned by `CallsDuringHandoffLandOnTheTarget`.
4. Handoff while the only caught-up follower is `Recovering` or unreachable: nothing to hand to, so stop as before (election plus replay) within `HandoffTimeoutMs`. Pinned by `HandoffWithoutACaughtUpFollowerStopsWithinTheTimeout`.
5. Disposing twice, or disposing while a handoff is running, must not hang or throw. Pinned by `DisposeDuringHandoffCompletes`.

---

### Task 1: Raft leadership transfer

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftNode.cs`, `Raft/RaftTypes.cs`, `Cluster/RaftWire.cs`
- Test: `LiteSpeedLink.Grains.Tests/Raft/RaftLeaderTransferTest.cs` (new), `Cluster/WireTest.cs`, `Raft/Simulation/RaftSimulation.cs`

**Interfaces:**
- Produces:
  - `public bool RaftNode.TransferLeadership(int target, long now)`
  - `public int RaftNode.TransferTarget { get; }` (0 = none)
  - `public long RaftMessage.TransferFrom { get; set; }`
  - `RaftMessageType.TimeoutNow`, already reserved and now implemented.

**Decisions (the implementer writes the bodies):**
- `TransferLeadership(target, now)`:
  - Leader only. `target` is a voter other than self that is not fenced as `Recovering`; `target = 0` picks the voter with the highest match.
  - Returns false (and does nothing) if not leader, if the target is unknown or self, or if a transfer is already running.
  - On start: `_leaseEnd = long.MinValue` and no lease extension while transferring (spec 6.8 step 1). `Propose` returns false while transferring.
  - Then replicate to the target. As soon as `match[target] == Log.LastIndex`, send `TimeoutNow { To = target, Term, TransferFrom = Id }` once.
  - Abort when `ElectionTimeoutMinMs` passes from the start without the node stepping down. On abort, set `_leaseFromRound = _round` so only rounds sent after the abort extend the lease, clear the transfer, and resume as a normal leader.
- `TimeoutNow` on a follower: accepted only if `message.Term == Term`, `message.From == Leader`, and the node is not `Recovering`. Then campaign at once: skip PreVote, go straight to `BecomeCandidate`, and send `Vote` requests with `TransferFrom = message.From`. Ignore it otherwise.
- Vote handling: a `Vote` with `TransferFrom != 0` bypasses `InLease` only if `TransferFrom == Leader` (the voter still follows the leader that ordered the transfer). All other grant rules (up to date, free, not `Recovering`) stay. This is the defense in Review Focus 1.
- Wire: `TransferFrom` is written only for `Vote` and `TimeoutNow`, as a varint, after the existing fields, like `Offset`/`Size`. Other messages are byte-identical.
- Stepping down (a higher term) clears the transfer state.

- [ ] **Step 1: Write the failing tests** in `RaftLeaderTransferTest.cs`, using `RaftTestCluster`:
  - `TransferMovesLeadershipToTheTarget`: after `leader.TransferLeadership(target.Id, now)` and `cluster.Run(HeartbeatIntervalMs)`, `target.Role == Leader`, `target.Term == old + 1`, and the old leader is a follower of the target. No message of type `PreVote` was sent during the transfer.
  - `TransferWaitsForTheTargetToCatchUp`: with the target behind (isolated while 20 entries commit, then healed), `TimeoutNow` is sent only after `MatchIndexOf(target) == Log.LastIndex`.
  - `LeaderGivesUpItsLeaseAndRefusesProposalsWhileTransferring`: right after `TransferLeadership`, `HasLease(now)` is false and `Propose` returns false.
  - `AbortedTransferResumesWithAFreshLease`: drop every `TimeoutNow`. After `ElectionTimeoutMinMs + HeartbeatIntervalMs` the old leader is still leader, `TransferTarget == 0`, `Propose` works, and `HasLease` becomes true again only after an ack to a round sent after the abort.
  - `StaleTransferVoteDoesNotBypassANewLeader`: hold the target's transfer `Vote` to C, let another node become leader in a later term with C following it, then deliver the held vote. C rejects it.
  - `TimeoutNowFromANonLeaderIsIgnored`: a `TimeoutNow` from a non-leader, or from an older term, changes nothing.
  - In `WireTest`: `TransferFrom` round-trips on `Vote` and `TimeoutNow`, and an `Append` with `TransferFrom` set writes the same byte count as one without.
- [ ] **Step 2: Run** `dotnet test LiteSpeedLink.Grains.Tests --no-build --filter FullyQualifiedName~RaftLeaderTransferTest` after a separate build. Expected: FAIL (no `TransferLeadership`).
- [ ] **Step 3: Implement** the decisions above in `RaftNode`, `RaftTypes` and `RaftWire`.
- [ ] **Step 4: Simulation.** In `RaftSimulation.InjectFault`, add a fourth fault kind: the current leader calls `TransferLeadership(0, now)`. The existing safety invariants and the lease oracle (if any; otherwise the invariants already checked) must hold. Also add the `TimeoutNow` handling counter to the result output.
- [ ] **Step 5: Run** the new tests, the full `LiteSpeedLink.Grains.Tests` suite, and `RAFT_SIM_SEEDS=3000` with `--filter FullyQualifiedName~SafetyHoldsAcrossSeeds`, each as a separate job. Expected: all PASS.
- [ ] **Step 6: Commit** with the subject `[Grains] P3a.1: Raft leadership transfer (TimeoutNow, transfer vote bound to the current leader, lease given up first)`.

### Task 2: Partition and host handoff

**Files:**
- Modify:
  - `SourceCrafter.LiteSpeedLink.Grains/Replication/PartitionMachine.cs`
  - `Cluster/PartitionReplica.cs`, `Cluster/GrainUnit.cs`, `Cluster/GrainsHost.cs`, `Cluster/GrainsHostOptions.cs`
  - `SourceCrafter.LiteSpeedLink.Grains.Network/GrainsNode.cs`, `GrainsOptions.cs`
- Test: `LiteSpeedLink.Grains.Tests/Cluster/GrainsHostTest.cs`, `Replication/PartitionMachineTest.cs`

**Interfaces:**
- Consumes: `RaftNode.TransferLeadership`, `RaftNode.TransferTarget` (Task 1).
- Produces:
  - `public void PartitionMachine.BeginHandoff(int target, long now)`
  - `public bool PartitionMachine.HandingOff { get; }`
  - `public Task PartitionReplica.HandOffAsync(CancellationToken token)`
  - `public Task<int> GrainsHost.HandOffAsync(TimeSpan timeout, CancellationToken token = default)`, which returns the number of partitions handed off.
  - `public int GrainsHostOptions.HandoffBatch { get; init; } = 64`
  - `public int GrainsOptions.HandoffTimeoutMs { get; set; } = 5000` (0 = no handoff).

**Decisions:**
- `BeginHandoff(target, now)`: from then on, `Admit` answers new calls `Electing(RetryAfterMs = ElectingRetryMs, hint = target)` without admitting them (Review Focus 3).
  - Calls already admitted keep running. `Flush` and `Advance` keep committing, and their replies publish under the still-valid lease.
  - Once nothing of the partition is unsettled (no running, parked or held call, nothing staged or proposed but unapplied; reuse what `CollectUnsettled` and eviction already check), call `Node.TransferLeadership(target, now)`.
  - When the node steps down, the existing `Fence` path answers anything left with `NotLeader(newLeader)`.
- Target: the follower with the highest match that is not fenced `Recovering`. If there is none, `HandOffAsync` completes at once without a transfer (Review Focus 4).
- `PartitionReplica.HandOffAsync` posts the work to the replica's executor. It completes when the replica is no longer leader, or when the node's transfer aborted (`TransferTarget` back to 0 while still leader). It never throws for those outcomes.
- `GrainsHost.HandOffAsync(timeout)`:
  - Hands off every partition this host leads, at most `HandoffBatch` at a time (spec 6.8: "Partitions are moved in batches").
  - Stops waiting at `timeout` and returns the count.
  - Is idempotent and safe to call concurrently with `DisposeAsync` (Review Focus 5).
- `GrainsNode.DisposeAsync`:
  - First `await _host.HandOffAsync(TimeSpan.FromMilliseconds(HandoffTimeoutMs))`, skipped when it is 0 or the host is faulted, while the listener and transport are still up.
  - Then everything as today.
  - The generated `StopGrainsAsync` already disposes the node, so it needs no generator change. Verify with `ReplicatedEndToEndTest`.
- Spread the targets: within a batch, prefer different targets across partitions (rank order rotated by partition), so one host doesn't receive every leadership.

- [ ] **Step 1: Write the failing tests**:
  - `PartitionMachineTest.HandoffStopsAdmittingAndTransfersOnceSettled`: an admitted call is still running → `BeginHandoff` → a new call answers `Electing(hint = target)` → `Record` the running call → its reply publishes `Ok` → the node sends `TimeoutNow`.
  - `GrainsHostTest.HandOffMovesEveryLedPartition`: an in-process 3-host cluster with 16 partitions, all led by host 0 (force it with transfers or by starting host 0 first). Then `await hosts[0].HandOffAsync(5 s)` returns 16, and afterwards host 0 leads none.
  - `GrainsHostTest.CallsDuringHandoffLandOnTheTarget`: a router hammers durable calls during `HandOffAsync`. Every call completes `Ok` with no `GrainCallException`; the final counter equals the number of calls; no seq is applied twice (check the dedup counts).
  - `GrainsHostTest.HandoffWithoutACaughtUpFollowerStopsWithinTheTimeout`: both followers isolated → `HandOffAsync(500 ms)` returns 0 within ~500 ms.
  - `GrainsHostTest.DisposeDuringHandoffCompletes`: start `HandOffAsync`, then `DisposeAsync` concurrently. Both complete within 10 s.
- [ ] **Step 2: Run** them. Expected: FAIL (no `BeginHandoff` or `HandOffAsync`).
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full `LiteSpeedLink.Grains.Tests` suite and both simulations at 3000 seeds. Expected: PASS.
- [ ] **Step 5: Commit** with the subject `[Grains] P3a.2: partition and host handoff (stop admitting, settle, transfer; batches; on DisposeAsync)`.

### Task 3: Rolling restart acceptance, measurement and docs

**Files:**
- Test: `LiteSpeedLink.Grains.Tests/Network/RollingRestartTest.cs` (new)
- Modify:
  - `LiteSpeedLink.Benchmarks.Orleans/FailoverScenario.cs`: add `--handoff N`, which measures the client-visible pause of a planned stop of the leader's host.
  - `PLAN.md` (grains section, new P3a entry)
  - Spec §6.8, plus §13 for the decisions above.

- [ ] **Step 1: Write** `RollingRestartTest.RollingRestartUnderLoadLosesAndDuplicatesNothing`:
  - Setup: three `GrainsNode` hosts (reuse the `NetworkCluster` pattern in `NetworkTest`) with 8 partitions, and a `GrainsClient` router driving 4 concurrent loops of durable `AddAndGet(key, 1)` over 32 keys.
  - For each host in turn: `DisposeAsync` it (this hands off), wait until every partition has a leader, start it again with the same `StatePath`, and wait until its replicas leave `Recovering`. Without LocalLog a restarted host comes back empty and catches up, so the next restart must wait for that.
  - Then stop the loops.
  - Assertions:
    - no call failed;
    - for each key, the final value equals the count of successful calls for it (nothing lost, nothing applied twice);
    - the longest single-call latency during the restarts stays below `ElectionTimeoutMinMs`, which shows that no election timeout was paid.
- [ ] **Step 2: Run** it. It must PASS; also run it 5 times in a loop to check it isn't flaky.
- [ ] **Step 3: Measure.**
  - Run `--handoff 5`. Report the median and max pause against the existing `--failover` medians (unplanned F: ~1.1 s).
  - Run the A/B probe and alloc check from the Global Constraints. The steady-state call path must not regress: the only hot-path change is one `HandingOff` check in `Admit`.
- [ ] **Step 4: Update the docs.**
  - `PLAN.md`: the P3a entry with numbers and tests.
  - Spec §6.8: the actual mechanism (transfer vote bound to the leader being followed, abort after `ElectionTimeoutMinMs`, `HandoffTimeoutMs`, `HandoffBatch`, calls during the handoff answer `Electing(target)`).
- [ ] **Step 5: Commit** with the subject `[Grains] P3a.3: rolling restart under load loses and duplicates nothing; handoff pause measured`.
