# LSL Grains P3b: Durability = LocalLog Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replicated grain state survives restarts, including a whole-cluster restart. Each host keeps its Raft logs and snapshots on disk, and a restarted replica rejoins as a voter with its data instead of as an empty learner.

**Architecture:**
1. `RaftLog` reports its mutations to an optional journal: suffix replaced from an index, or a snapshot restored.
2. The host store stages those records next to the hard state, and the existing pump barrier (commit before any message leaves) writes them.
3. A host-wide write-ahead log (segment files) holds the records; snapshots go to their own files.
4. On open the store replays the segments into one `RaftLog` per partition. A replica starts from it, and the partitions found on disk are created at `Start`.
5. Fsync policy per unit at compile time:
   - `LocalLog` (default): the batch is written at the barrier, and the WAL is fsynced every `GrainsOptions.LocalLogFlushMs` (100).
   - `LocalLogSync`: the barrier also fsyncs.
   - `Memory`: today's behavior.

   Hard state (votes, terms) is always fsynced at the barrier, as today.

**Tech Stack:** C# / .NET 11, xUnit + FluentAssertions, `RaftSimulation`/`GrainSimulation`, `NetworkTest` (3 hosts on 127.0.0.1-3 over mTLS).

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` §8 (limits: whole-cluster restart, learner rejoin), §9 (P3), §11.2 (LocalLog becomes the default).

## Decisions (user, 2026-11-30)

- Both policies, chosen per unit at compile time: `[Grain(Durability = GrainDurability.LocalLog | LocalLogSync | Memory)]`. The default is `LocalLog`.
- `LocalLog` fsyncs every `LocalLogFlushMs = 100` (host option); measured fsync on this machine is about 1.1 ms. Loss window: a power loss on one replica's host together with losing another replica of the same partition (a majority) within ~100 ms can lose acknowledged writes. Any process crash or restart loses nothing, because the batch was written to the OS before its messages left. `LocalLogSync` closes the window at about +1.1 ms per `[Durable]` batch.

## Global Constraints

- Project rules:
  - Compile-time decisions come from the generator: `Durability` is an attribute property, not runtime config. `LocalLogFlushMs` is an operational host option, like the timeouts in `GrainsOptions`.
  - Every plan item ships with a test or POC.
  - Data-exchange economics first.
- Measurement rule: A/B, no worse than +3% time and no added bytes per call on the `Memory` path. `LocalLog` and `LocalLogSync` are measured against `Memory` and reported, not held to the rule (they are new costs the user chose).
- Raft safety under `RaftSimulation` and `GrainSimulation` at 3000 seeds, 3 and 5 voters, including the new durable-restart seeds.
- No LSL core or DI changes.
- Windows/PowerShell: build, then test as separate jobs with timeouts, under 20 minutes each. Never stage `test/POC/`.
- Commit per task. Subject prefix `[Grains] `, trailer `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`.

## Review Focus

1. Torn tail: a crash in the middle of writing a WAL record. Open must recover the longest valid prefix and never apply a half record. Pinned by `CrashCutAtEveryOffsetRecoversAPrefix`.
2. Truncation: a follower's suffix replaced by a new leader must stay replaced after a restart, and old entries must not resurrect. Pinned by `TruncatedSuffixStaysTruncatedAfterRestart`.
3. Snapshot install, then restart: the snapshot file must be durable before the WAL record that references it, and a WAL record pointing to a missing snapshot is corruption, not silent data loss. Pinned by `RestoredSnapshotSurvivesRestart` and `MissingSnapshotFileFailsOpen`.
4. WAL growth: an idle partition that never snapshots must not pin old segments forever. Pinned by `IdlePartitionDoesNotPinOldSegments`.
5. Whole-cluster restart: every partition must elect a leader again without a client call, and its state must be intact. Pinned by `WholeClusterRestartKeepsState`.

---

### Task 1: Raft log journal and durable restarts in the simulation

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Raft/RaftLog.cs`, `Raft/RaftNode.cs` (comments only, if the "never constructed with a persisted snapshot" remark changes)
- Create: `Raft/IRaftLogJournal.cs`
- Test: `LiteSpeedLink.Grains.Tests/Raft/RaftLogTest.cs`, `Raft/Simulation/RaftSimulation.cs`, `Replication/Simulation/GrainSimulation.cs` if it needs the hook

**Interfaces:**
- Produces:
  - `public interface IRaftLogJournal { void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries); void Restored(RaftSnapshot snapshot); }`
  - `public IRaftLogJournal? RaftLog.Journal { get; set; }`
  - `public void RaftLog.ReplaceFrom(long fromIndex, ReadOnlySpan<RaftEntry> entries)`, used by the replay: drop entries ≥ `fromIndex` and append these. Requires `FirstIndex <= fromIndex <= LastIndex + 1`; otherwise throw `InvalidDataException`.

**Decisions:**
- `Append` reports `Appended(first changed index, entries from there)` only when it actually changed the log, never for an all-matching append. `AppendLeader` reports `Appended(index, [entry])`.
- `Compact` and `Restore` both report `Restored(snapshot)`. The replay applies `Restore`, which already keeps a matching suffix (compaction) or drops everything (install). One record kind covers both.
- `RaftNode` is constructed from a log restored from disk: `Recovering` stays false when the log is not empty (existing rule), and `CommitIndex = AppliedIndex = snapshot index`. Committed entries after the snapshot are re-applied once the leader's commit arrives, as Raft does.
- Simulation: seeds with `seed % 3 == 2` restart **durably**. Each node keeps a durable `RaftLog` built by applying the journal records staged during a step at the same barrier that persists the hard state (before its messages are delivered). A crash restarts the node from a copy of the durable log plus its hard state, without `Recovering`. The other seeds keep memory-loss restarts. The grain simulation rebuilds its `PartitionMachine` from the restored log, as the replica will.

- [ ] **Step 1:** Write failing tests in `RaftLogTest`:
  - `JournalReportsOnlyChanges`: append, re-append the same entries (no record), conflicting append (one record from the first conflict), `AppendLeader`, `Compact`, `Restore`.
  - `ReplayOfTheJournalRebuildsTheLog`: apply every record to a fresh log through `ReplaceFrom` and `Restore`, and compare it entry by entry with the original after a random sequence of operations (fixed seed, 1000 operations).
- [ ] **Step 2:** Run the tests; they fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Add durable-restart seeds to `RaftSimulation` (and to `GrainSimulation` through the same restart path). Print `durable restarts N` in the result line.
- [ ] **Step 5:** Run the full Grains suite, then both simulations at `RAFT_SIM_SEEDS=3000`. All must pass.
- [ ] **Step 6:** Commit: `[Grains] P3b.1: Raft log journal; durable restarts in the simulations`.

### Task 2: The host write-ahead log

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Cluster/IRaftStateStore.cs`, `FileRaftStateStore.cs`, `MemoryRaftStateStore.cs`
- Create: `Cluster/RaftLogFiles.cs` (segments, snapshot files, replay, compaction)
- Test: `LiteSpeedLink.Grains.Tests/Cluster/RaftLogFilesTest.cs`

**Interfaces:**
- Consumes: `IRaftLogJournal`, `RaftLog.ReplaceFrom` (Task 1).
- Produces, on `IRaftStateStore` (default implementations do nothing, so `MemoryRaftStateStore` keeps memory semantics):
  - `void StageEntries(int unit, int partition, long fromIndex, ReadOnlySpan<RaftEntry> entries, bool sync)`
  - `void StageSnapshot(int unit, int partition, RaftSnapshot snapshot, bool sync)`
  - `RaftLog? LoadLog(int unit, int partition)`: what the disk holds, handed over once; null if nothing.
  - `IReadOnlyCollection<(int Unit, int Partition)> PersistedPartitions { get; }`
- `FileRaftStateStore(string path, int logFlushMs = 100)`: the WAL lives in the directory `path + ".log"`.

**Decisions:**
- **Segments:** `wal-{n:D8}.log`, rolled at 64 MB. Each record is a CRC frame in the existing format (`[len][crc32c][payload]`) with kinds `Entries(unit, partition, fromIndex, count, (term, kind, data)*)` and `Snapshot(unit, partition, lastIndex, lastTerm, length)`.
- **Snapshots:** data goes to `snap-{unit}-{partition}.bin` through temp file, `Flush(true)` and `DurableMove`, always fsynced, before its WAL record is written in the same commit.
- **Commit (`CommitAsync`, at the pump barrier):**
  - hard state as today (always fsynced);
  - then the staged WAL records are written in staging order;
  - the WAL is fsynced in the commit if any staged record had `sync = true`; otherwise a timer fsyncs the dirty WAL every `logFlushMs`;
  - a write failure is fail-stop, as today.
- **Replay at open:** segments in order, frames until the first bad one. A bad frame followed by a valid one is mid-file corruption and fails the open. Otherwise it is a torn tail, truncated at open. Records are applied to one `RaftLog` per partition through `ReplaceFrom` and `Restore`. A snapshot record whose file is missing, or whose length differs, fails the open.
- **Compaction:**
  - The store keeps a mirror per partition: base (index, term), and the entries as the same `ReadOnlyMemory` references, so no data is copied. The mirror is updated from committed records.
  - A segment can be deleted once no partition's live content is in it.
  - When there are more than 4 segments, the oldest one is freed by copy-forward: each partition still live in it is re-emitted as a `Snapshot` record (its current base) plus an `Entries` record (its whole live suffix) into the head segment, fsynced; then the oldest segment is deleted.
  - Old snapshot files are replaced by the move.

- [ ] **Step 1:** Write failing tests in `RaftLogFilesTest`:
  - `CommittedRecordsReplayAfterReopen`.
  - `TruncatedSuffixStaysTruncatedAfterRestart`.
  - `RestoredSnapshotSurvivesRestart`.
  - `MissingSnapshotFileFailsOpen`.
  - `CrashCutAtEveryOffsetRecoversAPrefix`: write N commits, then for every byte offset copy the files truncated there and open; the result is always a prefix of the committed sequence, and from the last full frame onward it is complete.
  - `MidFileCorruptionFailsOpen`.
  - `SyncRecordFsyncsInTheCommit` and `IntervalRecordFsyncsWithinTheInterval`: count fsyncs through an internal counter exposed as an `[EditorBrowsable(Advanced)]` diagnostic, `LogFsyncs`.
  - `IdlePartitionDoesNotPinOldSegments`: one busy partition and one idle one, segment size forced small through an internal option; the segment count stays bounded and the idle partition's entries replay.
- [ ] **Step 2:** Run the tests; they fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the tests, then the full Grains suite.
- [ ] **Step 5:** Commit: `[Grains] P3b.2: host write-ahead log for Raft entries and snapshots (group commit, interval or per-batch fsync, crash-safe replay, copy-forward compaction)`.

### Task 3: Replicas on the log, the attribute and generator, and acceptance

**Files:**
- Modify:
  - `SourceCrafter.LiteSpeedLink.Grains/GrainAttributes.cs` (`GrainDurability` enum, `Durability` property on the contract)
  - `Cluster/GrainUnitOptions.cs` (`Durability`)
  - `Cluster/PartitionReplica.cs`: load the log, set the journal that stages into the store with `sync` from the unit.
  - `Cluster/GrainUnit.cs` and `GrainsHost.cs`: create the persisted partitions at `Start`.
  - `SourceCrafter.LiteSpeedLink.Grains.Network/GrainsOptions.cs` (`LocalLogFlushMs = 100`) and `GrainsNode.cs` (passes it to the store).
  - `SourceCrafter.LiteSpeedLink.Partial.Grains/GrainModel.cs` and `GrainsHostWriter.cs` (read `Durability`, emit it into the generated `AddUnit`).
  - Spec §8, §9 and §13; `PLAN.md`.
- Test: `GeneratorTest`, `NetworkTest`, `LiteSpeedLink.Benchmarks.Orleans` (new probe rows).

**Decisions:**
- `GrainDurability { LocalLog, LocalLogSync, Memory }`, with `LocalLog = 0`, so the default attribute value is the spec default.
- `Durability` is read from the contract's `[Grain]`. On the class it reports LSLGR018, like `Replicas`. The client ignores it.
- `Memory` units never stage log records (zero cost). Units with `LocalLog`/`LocalLogSync` on a host without `StatePath`: that host already rejects replicated units without `StatePath` (`AddUnit`); keep that.
- At `Start`, `GrainsHost` creates a replica for every `(unit, partition)` in `PersistedPartitions` that belongs to a registered unit and lists this host as a replica, so a whole-cluster restart elects leaders without waiting for a call.

- [ ] **Step 1:** Write failing tests:
  - Generator: `DurabilityIsEmittedIntoTheUnitOptions` (default `LocalLog`, explicit `LocalLogSync` and `Memory`), and `DurabilityOnClassReportsLSLGR018`.
  - `NetworkTest.WholeClusterRestartKeepsState`: 3 hosts with 8 partitions; durable calls on 32 keys; dispose all three; start all three on the same `StatePath`; read every key through a router. The values are intact, and no replica is `Recovering` after the restart.
  - `NetworkTest.RestartedReplicaRejoinsAsAVoter`: stop one host and start it again; its replicas are not `Recovering` and it can win an election (transfer a leadership to it).
  - Re-run `RollingRestartUnderLoadLosesAndDuplicatesNothing` with the default durability. Its catch-up wait becomes immediate.
- [ ] **Step 2:** Run the tests; they fail.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the full Grains suite, both 3000-seed simulations, and the rolling restart 5 times.
- [ ] **Step 5:** Measure:
  - `--probe 15`, 3 interleaved pairs of `Memory` (base) against `LocalLog` and `LocalLogSync`; add a durability switch to the bench cluster.
  - `--alloc` for `LocalLog`.
  - Re-run `--handoff 3` and `--failover 3 lsl`. With `LocalLog`, a crashed host comes back as a voter.
  - Save under `files/bdn-parity/p3b/`.
- [ ] **Step 6:** Update the docs:
  - spec §8: whole-cluster restart, learner rejoin only for `Memory`, the loss window of `LocalLog`;
  - spec §13: the mechanism;
  - `PLAN.md`.
- [ ] **Step 7:** Commit: `[Grains] P3b.3: replicas recover from the local log; [Grain(Durability)] (LocalLog by default); whole-cluster restart keeps state`.

## As executed: deviations from this plan

- `LoadLog` returns a fresh copy of what the host's log holds (written plus staged), taken with the store's I/O gate, on every
  call, not the open-time log once: a replica rebuilt after a fault starts from the durable log (a rebuild equals a restart).
  An empty log rebuilt under LocalLog would otherwise restart from index 1 below the store's snapshot and fail-stop the host.
- `IRaftStateStore.KeepsLogs` (false by default): with a store that keeps no logs, a `LocalLog` unit behaves as `Memory` (its
  log is not authoritative). `RaftNode` treats a journaled log as authoritative even when empty (not `Recovering`): otherwise a
  whole-cluster restart of a partition whose logs were all empty would have no voter.
- Snapshots (Task 2 said "always written and fsynced"): measured at +50% `Durable_x100` with 3.9 ms tails, because every
  compaction cost 2-3 fsyncs in the pump. A snapshot the log contains is now persisted by the copy-forward; only one that
  replaces the log is written at the barrier, with fsync. `RestoredSnapshotSurvivesRestart` and `IdlePartitionDoesNotPinOldSegments`
  pin both paths.
- Found by the rolling restart: a voter restarted with its log ignored a `TimeoutNow` that arrived before any `Append` of its new
  incarnation. Fixed in `RaftNode` (`RestartedTargetWithItsLogTakesTheTimeoutNow`); the test also waits for the restarted host to
  follow a leader before the next stop (spec 8).
- Commits: 0d21b79 (Task 1), 1a31494 (Task 2), e19802f (Task 3), 3738b84 (lazy snapshots, bench switch).
