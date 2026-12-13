# LSL Grains P2c1 (multi-partition runtime and client router, in-process) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A real-threaded grains runtime: many partition replicas per host and placement onto hosts. It includes persisted hard
state with group commit, coalesced host-to-host traffic, per-partition serial executors with a per-key turn, and a client router
with leader caching, replay and `Failover`. It is proven in one process over an in-memory network with a kill-the-leader test
under load.

**Architecture:** Everything lives in the grains runtime project, in namespace `SourceCrafter.LiteSpeedLink.Grains.Cluster`, on
top of the P2a `RaftNode` and the P2b `PartitionMachine`/`GrainClientSession`.
- Host side, one per process: `GrainsHost`.
  - It owns topology, store, transport, outbound pump and timer, and holds one `GrainUnit` per grain type.
  - Each `GrainUnit` lazily creates `PartitionReplica`s.
  - Each replica runs its node and machine on its own serial executor and calls user handlers outside it.
- Client side: `GrainRouter` maps a key to its partition and replicas, caches the leader, and drives a `GrainClientSession`.
- Transport and connector are interfaces. P2c1 implements them in memory; P2c2 implements them with generated LSL code over TCP
  and mutual TLS.

**Tech Stack:** .NET 10, C# latest, xUnit 2.8.1 + FluentAssertions. No new dependencies.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md`, §13 (the P2c mechanism, rev. 5). Also §3
(partitions, rendezvous), §5 (coalescing), §6.1, 6.4, 6.6, 6.7, 8 and 11.

## Global Constraints

- Branch `feature/grains`. Never commit to `dev`/`main`; never push. Commit subjects `[Grains] ...`, with the trailer
  `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`.
- Build and test as separate PowerShell jobs, each with a timeout:
  `$j = Start-Job { Set-Location D:\Code\MemLink; dotnet ... }; Wait-Job $j -Timeout 900 | Out-Null; Receive-Job $j; Remove-Job $j -Force`.
- Code goes in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`, namespace `SourceCrafter.LiteSpeedLink.Grains.Cluster`, all
  `public`. Tests go in `LiteSpeedLink.Grains.Tests/Cluster/`.
  - Cluster tests use real threads and timers. Put them in one xUnit collection `[Collection("Cluster")]` with
    `DisableParallelization = true`.
  - They wait with polling until a condition holds, with a deadline (helper `Eventually(Func<bool>, int timeoutMs)`), never a
    fixed sleep.
- The core types stay deterministic and single-caller (their class summaries).
  - All access to one replica's `RaftNode`/`PartitionMachine` goes through that replica's executor.
  - Clock: `Environment.TickCount64` by default, injectable (`Func<long>`) for tests.
- Allocation and AOT:
  - No reflection.
  - No LINQ on per-call paths.
  - Generic keys and states use static-abstract codecs (`TCodec : struct, IKeyCodec<TKey>` and
    `TStateCodec : struct, IStateCodec<TState>`).
  - Per-call allocations beyond one completion source and the payload buffers must be justified in the report.
- Test Raft options, used by every cluster test:
  - `ElectionTimeoutMinMs = 300`, `ElectionTimeoutMaxMs = 600`
  - `HeartbeatIntervalMs = 50`, `LeaseMarginMs = 20`
  - Host `TickIntervalMs = 10`
- Defaults:
  - `GrainUnitOptions.Partitions = 1024`, `Replicas = 3`
  - `GrainsHostOptions.TickIntervalMs = 10`
  - `PartitionOptions.SnapshotMinBytes = 1_048_576`
  - `GrainRouterOptions.AttemptTimeoutMs = 4000`, `MaxInFlightPerKey = 16`, `ConfirmIntervalMs = DedupRetentionMs / 8`
- Comments in Spanish where clarification is needed; identifiers in English.
- Existing suites stay green: Grains.Tests (165), Partials.Tests (67), and LiteSpeedLink.Tests except `PostgresAuthorization`.

## Rulings recorded while planning (implementer's calls, user delegated)

- **Handler contract:**
  - `GrainHandler<TKey, TState>` is
    `ValueTask<ReadOnlyMemory<byte>> (GrainCall<TKey, TState> call, ReadOnlyMemory<byte> args, CancellationToken token)`.
  - A throw records `Failed` with the UTF-8 exception message, and the mutations stay (spec §13).
  - A non-durable call's returned bytes are ignored (spec §4).
- **Hard state before messages:**
  - A replica stages its hard state in the store and only then enqueues that drain's messages in the host outbound pump.
  - The pump commits everything staged (one `CommitAsync`) before sending anything it took. That covers the RaftNode contract
    across all partitions with one fsync per pump cycle.
- **Node ids:** Raft node id = host index + 1; `GrainReply.LeaderHint` and the wire hint use node ids (0 = unknown).
- **Incarnation:** `IRaftStateStore.NextIncarnation()` is called once per replica construction, including rebuilds after a
  fault. The value is persisted and fsynced before it is returned.
  - Superseded by Task 5's ruling: the host takes one incarnation per run, at `Start`, shared by the replicas first created in
    that run; only a re-creation (rebuild after a fault) calls `NextIncarnation` again (spec §13, hard state).
- **A request that reaches a non-replica host** is answered `NotLeader(0)`. The router then tries the partition's replicas in
  rank order.
- **Router order per key:**
  - Requests to one key are sent in seq order.
  - A key's replay entries are sent before any new call to that key.
  - At most `MaxInFlightPerKey` requests to a key are in flight.
- **Out of scope** (P2c2):
  - generator, attributes, `IGrainContext`;
  - the LSL `IRaft` contract, TCP, mutual TLS, certificates and JSON binding.

  Asynchronous snapshots are P3.

## Review Focus

1. **A leader host dies under load:**
   - every call eventually completes;
   - each `(client, key, seq)` is applied at most once, and every issued seq exactly once once the cluster heals;
   - `[Durable]` results equal the committed ones.

   Pinned in Task 7 (`KillTheLeaderUnderLoad`).
2. **An isolated old leader** never answers `Ok` after its lease expires, and its clients move to the new leader. Pinned in
   Task 7 (`IsolatedLeaderStopsAnswering`) and Task 4 (`LeadershipLossDuringHandlerNeverPublishesOk`).
3. **Hard state reaches the store before any message of the same drain leaves the host.** Pinned in Task 5
   (`HardStateIsCommittedBeforeSend`).
4. **One partition's internal exception** doesn't stop other partitions or the host. The faulted replica comes back as a
   learner. Pinned in Task 5 (`FaultedReplicaIsRebuiltAndOthersContinue`).
5. **A host restarted with memory loss but its store kept** rejoins as a learner and never votes until caught up (P2a rules,
   now with real I/O). Pinned in Task 7 (`RestartedHostRejoinsAsLearner`).

---

### Task 1: Placement, stable hash and wire codecs

**Files:**
- Create in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`: `StableHash.cs`, `GrainTopology.cs`, `Placement.cs`, `GrainWire.cs`,
  `RaftWire.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Replication/CallTypes.cs` (add `Expired` at the end of `CallStatus`)
- Test: `LiteSpeedLink.Grains.Tests/Cluster/PlacementTest.cs`, `WireTest.cs`

**Interfaces (produces):**
- `public static class StableHash`:
  - `ulong Hash(ReadOnlySpan<byte> data)`: FNV-1a 64 (offset `14695981039346656037`, prime `1099511628211`), then the
    SplitMix64 finalizer.
  - `ulong Mix(ulong a, ulong b)`: SplitMix64 finalizer of `a ^ (b * 0x9E3779B97F4A7C15)`.
- Topology types:
  - `public sealed record GrainHostInfo(string Address, string? Zone)`
  - `public sealed class GrainTopology(long epoch, IReadOnlyList<GrainHostInfo> hosts)`, with `Epoch`, `Hosts`, `Count`.
  - The ctor validates at least 1 host and unique addresses (case-insensitive), throwing `ArgumentException`.
- `public static class Placement`:
  - `int Partition<TKey, TCodec>(TKey key, int partitions)`: hashes the codec bytes (thread-static `ArrayBufferWriter<byte>`),
    `hash % partitions`.
  - `void Replicas(GrainTopology topology, int unit, int partition, Span<int> into)`, where `into.Length` = replica count:
    - Weight per host = `Mix(Mix((ulong)unit, (ulong)partition), Hash(UTF8(address)))`.
    - Pick in descending weight, first the best host of each distinct zone (hosts with no zone each count as their own zone),
      then fill with the remaining best.
    - Writes host indexes in rank order.
    - Throws if replicas > hosts.
- `public static class GrainWire`, formats per spec §13:
  - `WriteRequestPrefix(IBufferWriter<byte>, ulong clientId, long seq, long clientAck)` and
    `ReadRequestPrefix(ref ReadOnlySpan<byte>, out ulong clientId, out long seq, out long clientAck)`.
  - `WriteResponse(IBufferWriter<byte>, in GrainReply reply)` and `GrainReply ReadResponse(ReadOnlyMemory<byte>)`.
  - `public readonly record struct GrainReply(CallStatus Status, long Watermark, int LeaderHint, int RetryAfterMs, ReadOnlyMemory<byte> Result)`
- `public static class RaftWire`:
  - `WriteMessage(IBufferWriter<byte>, RaftMessage)` / `RaftMessage ReadMessage(ref ReadOnlySpan<byte>)`, carrying every
    field, entries and snapshot. Read copies data out.
  - `public readonly record struct RaftEnvelope(int Unit, int Partition, RaftMessage Message)`
  - `WriteBatch(IBufferWriter<byte>, ReadOnlySpan<RaftEnvelope>)` / `ReadBatch(ReadOnlyMemory<byte>, List<RaftEnvelope> into)`
  - Every reader throws `InvalidDataException` on malformed input (truncation, counts larger than the remaining bytes, unknown
    enum values, trailing bytes). It never loops and never allocates more than the input size bounds. Reuse
    `Replication/Varint.cs`.

- [ ] **Step 1: Write the failing tests:**
  - `HashIsStableAcrossRuns`: pins `Hash("player-1"u8)` to a constant computed once and written into the test.
  - `PartitionIsWithinRangeAndSpread`: 10 000 long keys over 1024 partitions; no partition is empty-biased beyond 3x the mean.
  - `ReplicasAreDistinctAndPreferDistinctZones`: 5 hosts in zones a, a, b, b, c with R = 3 always span 3 zones.
  - `AddingAHostMovesAboutOneNth`: 4 hosts to 5, measured over 1024 partitions. The share of partitions whose leader-rank-0
    host changes is in [0.12, 0.30].
  - `RequestPrefixRoundTrips`
  - `EveryReplyStatusRoundTrips`
  - `RaftMessageRoundTripsAllFields`
  - `BatchRoundTrips`
  - `MalformedWireThrows`: truncations at every byte of a sample, an oversized count, a bad status byte, trailing bytes.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full Grains.Tests; they pass.
- [ ] **Step 5: Commit** `[Grains] Cluster: stable hash, rendezvous placement, grain and Raft wire codecs`.

### Task 2: Machine and session additions for the host

**Files:**
- Modify in `SourceCrafter.LiteSpeedLink.Grains/Replication/`: `PartitionMachine.cs`, `PartitionOptions.cs`,
  `GrainClientSession.cs`
- Create: `SourceCrafter.LiteSpeedLink.Grains/Replication/IStagedStateSource.cs`
- Test: existing `PartitionMachineTest.cs`, `GrainClientSessionTest.cs`

**Interfaces:**
- Consumes `CallStatus.Expired` (Task 1).
- Produces:
  - `public interface IStagedStateSource<TKey> { ReadOnlyMemory<byte> Serialize(TKey key); }`
  - `PartitionMachine(RaftNode node, PartitionOptions options, IStagedStateSource<TKey>? stateSource = null)`
  - `bool Record(long ticket, ReadOnlyMemory<byte> result, bool failed, long now)`
    - It means "state changed; serialize it at flush".
    - It throws `InvalidOperationException` when the machine has no source.
    - With the existing explicit-bytes `Record` on the same key in one batch, the last call wins.
  - `Flush` calls `stateSource.Serialize(key)` exactly once per key whose batch is flagged.
  - Durable duplicates: `Admit` on a durable request at or below the committed frontier with no stored outcome returns
    `Duplicate` with `Status = Expired` and an empty result. Inputs keep `Ok`.
  - `PartitionOptions.SnapshotMinBytes` (init, default 1 048 576). Compaction rule in `Advance`, where `bytesSince` is the
    applied entry bytes since the last snapshot:
    `(entriesSince >= SnapshotEveryEntries || bytesSince >= SnapshotMinBytes) && bytesSince >= lastSnapshotBytes`.
  - `GrainClientSession.OnReply`: `Expired` is final like `Failed`.

- [ ] **Step 1: Write the failing tests:**
  - `RecordWithSourceSerializesOncePerFlush`: 5 records on one key, then one `Flush`: exactly 1 `Serialize` call, and the
    followers hold the source's bytes.
  - `RecordWithoutSourceThrows`
  - `ExpiredDurableDuplicateIsDistinguishable`: retention expiry, then a durable replay gets `Duplicate` + `Expired`; an input
    replay gets `Ok`.
  - `SnapshotCostIsAmortizedByBytes`: with a large state (one key of 64 KB) and tiny entries, compaction happens only after
    `bytesSince >= 64 KB`.
  - `SessionTreatsExpiredAsFinal`
  - Adjust `CompactsEverySnapshotInterval` to the new rule, keeping its intent (the log is compacted and a lagging follower
    catches up by snapshot). Say how in the report.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full Grains.Tests including the simulations; they pass. The simulations' trace hashes may change;
  their invariants hold.
- [ ] **Step 5: Commit** `[Grains] Replication: serialize state once per flush, Expired status, byte-amortized snapshots`.

### Task 3: Raft state store with group commit

**Files:**
- Create in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`: `IRaftStateStore.cs`, `MemoryRaftStateStore.cs`,
  `FileRaftStateStore.cs`
- Test: `LiteSpeedLink.Grains.Tests/Cluster/RaftStateStoreTest.cs`

**Interfaces (produces):**
- `public interface IRaftStateStore : IAsyncDisposable`:
  - `long NextIncarnation()`: persisted and durable before it returns. Values strictly increase across reopenings and start
    at 1.
  - `HardState Load(int unit, int partition)`: default `(0, 0)`.
  - `void Stage(int unit, int partition, HardState state)`: thread-safe, cheap.
  - `bool HasStaged { get; }`
  - `ValueTask CommitAsync(CancellationToken token)`: makes every staged state durable (one fsync); concurrent callers coalesce.
- `MemoryRaftStateStore`: the "durable" contents survive being handed to a new `GrainsHost`, which is how tests simulate a
  restart with memory loss.
- `FileRaftStateStore(string path)`:
  - Append-only records: `[kind:1][unit varint][partition varint][term varint][votedFor varint]` and `[kind:1][incarnation varint]`.
  - `Flush(true)` per commit.
  - On open it reads all records. A torn tail record is ignored and truncated. It then rewrites a compacted file via temp file,
    flush and `File.Move(overwrite: true)`.

- [ ] **Step 1: Write the failing tests:**
  - `MemoryStoreKeepsStateAcrossReuse`
  - `FileStoreRoundTripsAcrossReopen`
  - `IncarnationsIncreaseAcrossReopen`
  - `TornTailRecordIsIgnored`
  - `CompactionOnOpenKeepsLatestPerPartition`
  - `ConcurrentCommitsCoalesce`: 8 parallel `Stage` + `CommitAsync` calls produce fewer than 8 flushes, counted through an
    internal counter exposed for tests (`internal` + a public diagnostic `CommitCount` property).
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** them; they pass.
- [ ] **Step 5: Commit** `[Grains] Cluster: Raft hard state store with group commit and incarnations`.

### Task 4: Partition replica (executor, per-key turn, activations, handlers)

**Files:**
- Create in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`: `IStateCodec.cs`, `GrainCall.cs`, `SerialExecutor.cs`,
  `IReplicaOutbox.cs`, `PartitionReplica.cs`
- Test: `LiteSpeedLink.Grains.Tests/Cluster/PartitionReplicaTest.cs`, plus `LiteSpeedLink.Grains.Tests/Cluster/ClusterTestKit.cs`
  - The kit holds `Eventually`, the test Raft options, a `CounterState` with its codec, and a direct in-test outbox that wires
    3 replicas through queues.

**Interfaces:**
- Consumes Tasks 1-3, `RaftNode`, `PartitionMachine` (with `IStagedStateSource`), `GrainReply`.
- Produces:
  - `public interface IStateCodec<TState>`:
    - `static abstract TState Create()`
    - `static abstract void Write(IBufferWriter<byte> writer, TState state)`
    - `static abstract TState Read(ReadOnlySpan<byte> data)`
  - `public sealed class GrainCall<TKey, TState>`: `TKey Key`, `TState State { get; set; }`, `long Clock` (the admission
    timestamp), `ulong ClientId`, `long Seq`. One instance per handler run; pooling is optional.
  - `public delegate ValueTask<ReadOnlyMemory<byte>> GrainHandler<TKey, TState>(GrainCall<TKey, TState> call, ReadOnlyMemory<byte> args, CancellationToken token);`
  - `public sealed class SerialExecutor`:
    - `void Post(IExecutorWork work)` with `public interface IExecutorWork { void Run(); }`.
    - A lock-free queue drained by at most one `IThreadPoolWorkItem` at a time, with `ThreadPool.UnsafeQueueUserWorkItem`.
    - After each drained batch it invokes an `Action afterBatch` given to its ctor.
  - `public interface IReplicaOutbox`:
    - `void Stage(int unit, int partition, HardState state)`
    - `void Send(int toNodeId, int unit, int partition, RaftMessage message)`
  - `public sealed class PartitionReplica<TKey, TCodec, TState, TStateCodec> : IStagedStateSource<TKey>`:
    - Ctor: `(int unit, int partition, int selfId, IReadOnlyList<int> voters, RaftOptions raft, PartitionOptions options, IRaftStateStore store, IReplicaOutbox outbox, Func<long> clock)`. It loads hard state, takes a new incarnation and builds `RaftNode` and `PartitionMachine` (itself as the state source).
    - `ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token)`
    - `void Deliver(RaftMessage message)`, posted.
    - `void Tick()`, posted: `Flush`, then `node.Tick`, then the drain.
    - `event Action<Exception>? Faulted`
    - `ValueTask DisposeAsync()`: completes every pending call with `NotLeader(0)`.
- Behaviour:
  - **Drain after every executor batch:** `Flush`, then node hard state into `outbox.Stage` (when changed), then
    `TakeMessages` into `outbox.Send`, then `Advance`, then `TakePublications`, which complete their tickets.
  - **Per-key turn:** a FIFO of `Execute` admissions per key, both direct and released ones, with one running per key.
    - A handler runs on the thread pool against the key's live activation. The activation is created from committed bytes via
      `TStateCodec.Read`, or `Create()` when the key has no state. Activations are dropped when `ActivationEpoch` changes.
    - Its completion is posted back. It calls `Record(ticket, result, failed, now)` (source form), drains `TakeReleased`, and
      starts the key's next call.
  - `Duplicate`/`Rejected` admissions complete immediately.
  - Cancellation of `token` only abandons the wait; the call still runs and publishes.
  - **Fault handling:** an exception escaping executor work raises `Faulted` once and fails pending calls with
    `Electing(ElectionTimeoutMinMs)`. The replica is unusable after that.

- [ ] **Step 1: Write the failing tests** (3 replicas, direct outbox, test Raft options):
  - `ElectsAndServesInputAndDurable`: an input gets `Ok` before commit; a durable call gets its result after commit with
    watermark >= seq.
  - `CallsOnOneKeyNeverOverlapDifferentKeysDo`
  - `StateSerializedOncePerFlush`: count `Write` calls through the codec's static counter.
  - `HandlerFailureKeepsMutationsAndIsFailed`
  - `FollowerAnswersNotLeaderWithHint`
  - `LeadershipLossDuringHandlerNeverPublishesOk`: the leader's outbox is cut while a slow handler runs, and the reply is
    `NotLeader` or `Electing`, never `Ok`.
  - `ExecutorFaultRaisesFaultedOnce`: through a test hook that throws inside executor work.
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full Grains.Tests; they pass.
- [ ] **Step 5: Commit** `[Grains] Cluster: partition replica with serial executor, per-key turn and live activations`.

### Task 5: Grains host (units, lazy partitions, transport, outbound pump, isolation)

**Files:**
- Create in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`: `IRaftTransport.cs`, `InMemoryNetwork.cs`, `GrainsHostOptions.cs`,
  `GrainUnitOptions.cs`, `OutboundPump.cs`, `GrainsHost.cs`, `GrainUnit.cs`
- Test: `LiteSpeedLink.Grains.Tests/Cluster/GrainsHostTest.cs`

**Interfaces:**
- Consumes Tasks 1-4.
- Produces:
  - `public interface IRaftTransport`:
    - `void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)`: the action's arguments are `(fromHostIndex, frame)`.
    - `ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)`: throws on failure.
  - `public sealed class InMemoryNetwork`:
    - `IRaftTransport Transport(int hostIndex)`
    - `void Cut(int a, int b, bool oneWay = false)`, `void Heal()`, `void Isolate(int host)`, `void Kill(int host)`
      (sends to and from it fail), `void Revive(int host)`, `double DropRate { get; set; }`
    - Delivery is asynchronous on the thread pool.
  - `public sealed class GrainsHost : IAsyncDisposable`:
    - Ctor: `(GrainTopology topology, int selfIndex, GrainsHostOptions options, RaftOptions raft, IRaftStateStore store, IRaftTransport transport, Func<long>? clock = null)`
    - `GrainUnit<TKey, TCodec, TState, TStateCodec> AddUnit<TKey, TCodec, TState, TStateCodec>(int unitId, GrainUnitOptions options, PartitionOptions partitionOptions)` (before `Start`)
    - `void Start()`
    - `int LiveReplicas { get; }`, `long FramesSent { get; }` (diagnostics)
  - `public sealed class GrainUnit<TKey, TCodec, TState, TStateCodec>`:
    `ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token)`
    - It computes the partition. A non-replica host answers `NotLeader(0)`.
    - Otherwise it gets or creates the replica (lazy, thread-safe) and forwards the call.
- Behaviour:
  - Inbound frames are decoded with `RaftWire.ReadBatch` and delivered to the replica, which is created lazily only if this
    host is in its replica set; otherwise the frame is dropped.
  - The outbound pump implements `IReplicaOutbox`. Its cycle:
    1. take everything queued;
    2. `CommitAsync` if the store has staged state;
    3. group by peer, one frame per peer;
    4. `SendAsync`, dropping on failure.

    A new cycle starts when messages arrive while none is running.
  - The timer posts `Tick` to every live replica every `TickIntervalMs`.
  - Isolation: on `Faulted`, the unit replaces the replica with a new one (new incarnation, empty log) and increments
    `GrainsHost.ReplicaRebuilds`.
  - `DisposeAsync` stops the timer, disposes replicas, then the store.

- [ ] **Step 1: Write the failing tests** (3 hosts on `InMemoryNetwork`, `MemoryRaftStateStore` per host, 64 partitions):
  - `CallsOnAnyKeyEventuallySucceedViaItsLeader`: the test routes by asking each replica until `Ok`.
  - `NonReplicaHostAnswersNotLeader`
  - `HeartbeatsAreCoalescedPerPeer`: with 64 partitions led by host 0, over 1 s the ratio of Raft messages to frames from
    host 0 to host 1 is at least 8, because every pump cycle carries many partitions' heartbeats in one frame.
  - `HardStateIsCommittedBeforeSend`: a spy store records `CommitAsync` completion order against the network's send log. No
    message carrying a term greater than the last committed term of its partition leaves before that commit.
  - `FaultedReplicaIsRebuiltAndOthersContinue`
  - `DisposeCompletesPendingCalls`
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full Grains.Tests; they pass.
- [ ] **Step 5: Commit** `[Grains] Cluster: grains host with lazy partitions, coalesced outbound pump and fault isolation`.

### Task 6: Client router

**Files:**
- Create in `SourceCrafter.LiteSpeedLink.Grains/Cluster/`: `IGrainConnector.cs`, `GrainRouterOptions.cs`, `GrainRouter.cs`,
  `GrainCallException.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Grains/Replication/GrainClientSession.cs`, only if a needed accessor is missing; say so
  in the report.
- Test: `LiteSpeedLink.Grains.Tests/Cluster/GrainRouterTest.cs`, using a scripted fake connector.

**Interfaces:**
- Consumes `GrainClientSession`, `Placement`, `GrainReply`.
- Produces:
  - `public interface IGrainConnector<TKey>` (file `IGrainConnector.cs`):
    `ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<TKey> request, ReadOnlyMemory<byte> args, CancellationToken token)`.
    It throws on connection failure.
  - `public sealed class GrainRouter<TKey, TCodec> : IAsyncDisposable`:
    - Ctor: `(GrainTopology topology, int unit, int partitions, int replicas, IGrainConnector<TKey> connector, GrainRouterOptions options, ulong clientId)`
    - `ValueTask<ReadOnlyMemory<byte>> CallAsync(TKey key, bool durable, ReadOnlyMemory<byte> args, CancellationToken token)`:
      - `Ok` returns the result.
      - `Failed` throws `GrainCallException(message)`.
      - `Expired` throws `GrainResultExpiredException`.
    - `event Action<GrainFailover>? Failover`, with
      `public readonly record struct GrainFailover(int Partition, int From, int To, int Replayed)`. `From`/`To` are host
      indexes, -1 when unknown.
    - `int CachedLeader(int partition)` (tests)
- Behaviour, per spec §6.7 and §13:
  - The router routes to the cached leader, otherwise to the replicas in rank order.
  - **Statuses:**
    - `NotLeader(hint)`: cache the hint (node id - 1) and resend.
    - `Electing`: wait `RetryAfterMs`, then do a full replay of the key, then resend.
    - `Pending`: wait `RetryAfterMs`, then resend that seq only.
    - `Retry`: full replay of the key.
  - **Timeouts and connection loss:** an attempt timeout (`AttemptTimeoutMs`) or a connector exception marks that host
    suspect. Every key with buffered entries in partitions cached on it gets `RequestConfirm` (a full replay). The router then
    tries the next replica.
  - **Session access:** the session is guarded by a lock held only for session calls, never across awaits.
  - **Order per key:** seq order, replay first, at most `MaxInFlightPerKey` in flight.
  - **Failover:** raised once per change of a partition's cached leader from a known host to another, with the number of
    replayed requests.
  - **Confirm timer:** every `ConfirmIntervalMs` it replays keys whose unconfirmed entries have been idle at least that long.

- [ ] **Step 1: Write the failing tests** (fake connector with scripted replies per host):
  - `RoutesToCachedLeaderAfterNotLeaderHint`
  - `ElectingWaitsRetryAfterThenReplays`
  - `PendingRetriesOnlyItsSeq`
  - `TimeoutMovesToNextReplicaAndReplays`
  - `FailoverRaisedOncePerLeaderChange`
  - `ReplayGoesBeforeNewCallsOnTheKey`
  - `FailedAndExpiredSurfaceAsExceptions`
  - `ConfirmTimerReplaysIdleUnconfirmed`
- [ ] **Step 2: Run** them; they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the full Grains.Tests; they pass.
- [ ] **Step 5: Commit** `[Grains] Cluster: client router with leader cache, replay, failover event and confirm timer`.

### Task 7: In-process cluster end to end (kill the leader under load)

**Files:**
- Create: `LiteSpeedLink.Grains.Tests/Cluster/ClusterEndToEndTest.cs`, plus `LiteSpeedLink.Grains.Tests/Cluster/ClusterFixture.cs`.
  - The fixture holds N `GrainsHost` on one `InMemoryNetwork` (a `MemoryRaftStateStore` per host, kept across restarts), M
    routers, and an in-process connector that calls `GrainUnit.InvokeAsync` on the target host. The connector throws when the
    host is killed or stopped.
- Modify: `PLAN.md` (P2c1 entry), and the spec §13 only if a ruling changed.

**Interfaces:** consumes Tasks 1-6.
- Test grain `Counter`:
  - Its state is `(long Count, ulong Ledger)`, where the ledger hash folds `(clientId, seq)`.
  - Input `Add(n)`.
  - Durable `AddAndGet(n)` returns the new count.
  - Its handler also records each application in a test-wide concurrent ledger `(clientId, key, seq) -> count`, so every
    execution is visible.

- [ ] **Step 1: Write the tests:**
  - `ClusterServesCallsAcrossPartitions`: 3 hosts, 64 keys, 4 routers, 2000 calls. Every call completes, and the counts equal
    the sums.
  - `KillTheLeaderUnderLoad`: 3 hosts, 4 routers, 32 keys, continuous load for 3 s.
    - Kill the host that leads the most partitions, then revive it with empty memory (a new `GrainsHost` on the same store).
    - Load stops; all routers drain.
    - Assert:
      - every call completed `Ok`;
      - per key, the committed count equals the sum of its successful adds;
      - every `(client, key, seq)` appears in the committed stream exactly once (read the leader's `PartitionState` watermarks
        and the ledger);
      - durable results are strictly increasing per key per client;
      - `Failover` was raised.
  - `IsolatedLeaderStopsAnswering`:
    - Isolate a leader host. Its routers move on within 3 x `ElectionTimeoutMaxMs`.
    - No reply `Ok` comes from the isolated host after its lease end: track publication times on that host with a test hook.
  - `RestartedHostRejoinsAsLearner`: kill and revive a follower host. Its replicas start `Recovering`, never vote until caught
    up (probe `RaftNode.Recovering`), then serve after a leader change.
  - `FiveHostsSurviveTwoKills`: the same assertions as `KillTheLeaderUnderLoad`, killing 2 hosts one after the other with
    R = 5.
  - Repeat count comes from the env var `GRAINS_E2E_ROUNDS`, default 1. Run it once with 10 and record the result.
- [ ] **Step 2: Run** them. Any failure is a defect in Tasks 1-6 or the cores: fix it there, add a focused unit test, and record
  it.
- [ ] **Step 3: Run** the full Grains.Tests twice, then Partials.Tests and LiteSpeedLink.Tests; they pass. Note the duration
  of the cluster collection.
- [ ] **Step 4: Update PLAN.md:** the P2c1 entry with tests, rounds, rulings and deferred items.
- [ ] **Step 5: Commit** `[Grains] Cluster: in-process end-to-end with leader kill, isolation and learner rejoin`.
