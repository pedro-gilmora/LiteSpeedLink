# LSL Grains P3c: `[ReadOnly]` reads Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Read operations on replicated units cost a round trip to one replica, not a Raft commit. Today a value-returning
operation must be `[Durable]` (a log entry, an fsync with `LocalLogSync`, replication to a majority).

**Architecture:** A `[ReadOnly(MaxStalenessMs = N)]` operation is decided at compile time on both sides: host and client. It is
never logged and takes no seq, so the session, dedup and watermark are untouched. A replica serves it from the **committed**
serialized state of the key (`PartitionState.TryGetState`), deserialized into a fresh instance for the handler. Two cases:
- `N = 0` (linearizable): only the leaseholder serves the read (`CanServeLeaseRead` and applied = commit).
- `N > 0`: any replica serves it while it is fully applied and was in sync with its leader within the last `N` ms of its own clock.
  This keeps reads available during elections.

**Tech Stack:** C# / .NET 11, Roslyn generator partial, xUnit + FluentAssertions, `NetworkTest`, `LiteSpeedLink.Benchmarks.Orleans`.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` §6.12, §9 (P3).

## Decisions (mine; user delegated "take care of performance, memory and cybersecurity")

- **Committed state, not the live activation.**
  - The leader's activation holds tentative writes: inputs acknowledged before commit, and `[Durable]` calls whose reply still waits
    for commit. Reading it would return values a failover can roll back.
  - The committed bytes never roll back. An input becomes visible once committed, typically within one round; a client that needs
    read-your-writes uses `[Durable]`.
  - A fresh instance per read also means a handler that mutates its state cannot corrupt the live activation.
  - The analyzer flags assignments to `State` in `[ReadOnly]` bodies, which is syntactic like Log-mode checks: LSLGR030, a warning.
- **No turn, no executor hop for the handler.**
  - The replica executor only checks readiness and hands back the committed bytes, a reference with no copy.
  - The handler runs on the caller's thread outside the executor, so a slow read never blocks the partition.
- **Staleness on the replica's own monotonic clock.**
  - `RaftNode.SyncedAt` is the local time of the last accepted message from the current leader after which `CommitIndex` reached the
    leader's commit. A leader within its lease is always fresh.
  - The read's staleness is `now - SyncedAt` plus the one-way delay of that message, which is stated as a limit in §8.
  - There is no cross-host clock comparison.
- **Security.**
  - The operation kind and `MaxStalenessMs` come from the host's compiled table, never from the request, so a client cannot ask for
    staler data than the contract allows. A read runs only the read handler.
  - A read request's seq and ack are ignored and never touch the session or dedup state, so a client cannot poison dedup through reads.
  - The body is validated like a call's.
- **Client routing.**
  - `N = 0`: the cached leader, else replicas in rank order.
  - `N > 0`: rotate over the replicas to spread load.
  - `NotLeader(hint)` or `Electing` goes to the hint or the next replica.
  - A connector exception marks the host suspect and tries the next.
  - At most `2 * Replicas` attempts, then `Electing` waits `RetryAfterMs`. A refusal answers `NotLeader(leader)`.
- **Name.** The name is `[ReadOnly]` as in the spec, `SourceCrafter.LiteSpeedLink.ReadOnlyAttribute`. Generated code is fully
  qualified, so a user file that imports both namespaces is the only place `System.ComponentModel.ReadOnly` can clash.
- **Diagnostics.**
  - LSLGR028: `[ReadOnly]` on a unit that is not replicated.
  - LSLGR029: `[ReadOnly]` together with `[Durable]`, without a result, or with a negative staleness.
  - LSLGR009 no longer applies to `[ReadOnly]`.

## Review Focus

1. A follower partitioned away keeps serving at most `MaxStalenessMs`, then answers `NotLeader`: `StaleReadStopsAfterTheWindow`.
2. A linearizable read never returns an uncommitted `[Durable]` write: `LinearizableReadSeesOnlyCommittedState`.
3. A recovering (learner) replica never serves: `RecoveringReplicaRefusesReads`.
4. A read request never changes session or dedup state: `ReadDoesNotTouchTheSession`.
5. Reads stay available while the leader is down (`N > 0`): `StaleReadsSurviveLeaderLoss`.

## Tasks

1. **Raft and replica.**
   - `RaftNode.SyncedAt`.
   - `PartitionMachine.CanRead(now, maxStalenessMs, out hint)`.
   - `PartitionReplica.ReadAsync(key, maxStalenessMs)` returns committed bytes or a refusal.
   - `GrainUnit.ReadAsync` runs the handler on a fresh state.
   - Tests: Review Focus 1-3, plus `RaftNode` unit tests for `SyncedAt`.
2. **Wire and client.**
   - `GrainOperation.ReadOnly`/`MaxStalenessMs`; the host dispatches reads.
   - `GrainRouter.ReadAsync`; `GrainCallSite` read variant.
   - Tests: Review Focus 4-5 and `RouterReadsThroughTheNetwork`.
3. **Generator.**
   - `ReadOnlyAttribute`; LSLGR028-030; host table and client call site emit the read kind.
   - Tests in `GeneratorTest`.
4. **Measure and document.**
   - `Lsl_Read`, `Lsl_StaleRead` rows next to `Lsl_Durable`; `--alloc` for reads; A/B of the write rows (no worse than +3%, no added
     bytes).
   - Spec §6.12 "as implemented", §8 limit, PLAN.
