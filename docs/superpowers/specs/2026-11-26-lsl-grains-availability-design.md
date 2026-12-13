# LSL Grains: availability design (draft for review, rev. 5)

Status: **approved by delegation** (2026-11-26; the user delegated the technical decisions, see 11). Builds on the grains plan in
`PLAN.md` ("Alternativa a Orleans", G1-G3) and on the generator partials (`2026-11-25-lsl-generator-partials-design.md`).
Implementation proceeds phase by phase (9).

Revision history:
- **Rev. 2**: the first draft invented its own ownership protocol (per-host-pair grants, "longest tail" recovery). An independent
  protocol review found schedules in it that produce two owners, lose acknowledged writes and break deduplication. Rev. 2 replaced
  it with a proven protocol, **Multi-Raft over fixed partitions with leader leases**, the design used by CockroachDB (ranges) and TiKV
  (regions).
- **Rev. 3**: fixes for the second review: invocation fencing, persisted Raft hard state, lease relinquish before transfer, drift
  formula, grain-call ids, separate read ids, event ordinals.
- **Rev. 4 (P2a implementation rulings)**: what building and reviewing the Raft core settled: round-based CheckQuorum, lease
  details and the caller contract (6.3), per-host incarnation counter (6.4), lease-read condition (6.12), learner fence and its
  limits (8), scope of the P2a simulation (9). Listed in 12.

It keeps the parts the review found sound: quorum intersection, FIFO durability barrier, client replay, coalesced state, planned
handoff, witness arbitration. Section 12 maps every review finding to its fix.

## 1. Intent

Orleans-style keyed instances ("grains") for games: player sessions, match rooms, inventories, parties, leaderboards. The user's
requirement: **a host dying in the middle of the day must be recoverable, and clients must be told**, while LSL keeps its rules
(everything known at compile time is decided by the generator; no dynamic discovery or contract/version negotiation; data-exchange
economics first) and its performance/memory profile. Runtime machinery is accepted where the data is inherently runtime (which
hosts are alive, which keys are active, who leads a partition); generics are used instead of reflection.

Compared with Orleans, on host death:

| On host death | Orleans 10 (defaults) | This design |
|---|---|---|
| Detection | Membership probes: "typical failure detection time is approximately 15 seconds" (Microsoft Learn, cluster management) | Raft election timeout: ~1 s |
| Grain state | In-memory state lost; persistent state reloaded from storage on next call | Committed state already on the new leader; no storage round trip |
| In-flight calls | Time out or fail; caller cannot know whether they ran | Retried with the same request id: applied exactly once to grain state (6.5) |
| Acknowledged writes | Lost unless the grain wrote storage before replying | `[Durable]`: committed to a majority before the reply. Input operations: replayed from the client (6.6) |
| Two live copies of one grain | Possible for a while during membership changes (eventually single activation) | Excluded: one Raft leader per term, leader lease (bounded clock-rate drift) |
| Client notification | Exceptions | Typed `Failover` event (6.7) |
| Planned restarts | Grains deactivate (persist if coded) and reactivate elsewhere | Raft leadership transfer: no loss, pause of about one round trip (6.8) |

## 2. Goals, non-goals, anti-goals

Goals
- Each partition survives the loss of a minority of its replicas (1 of 3, 2 of 5). Acknowledged `[Durable]` writes and
  committed state are never lost while a majority of the partition keeps its data, with failover in about one election timeout.
- Input operations survive owner failure while the issuing client is alive (client replay).
- Clients are told exactly what happened, never a silent loss.
- Zero-loss planned restarts (rolling deploys).
- Steady-state cost close to G1. A lease check per reply, state serialization coalesced per batch, extra bytes only on keyed
  operations of replicated units.

Non-goals
- Dynamic membership/discovery, gossip, a cluster directory. The host list stays JSON data.
- Contract version negotiation. Hosts are deployed before clients, and a changed signature is a new contract.
- Cross-key or cross-partition transactions.
- Exactly-once side effects outside the cluster (see 6.5 for what is offered instead).

Anti-goals (failure even if it "works")
- Any cost on non-keyed operations, or on keyed units that don't opt into replication (`Replicas = 1` is plain G1; see 4).
- Reflection, runtime-resolved open generics, anything that breaks Native AOT.
- A guarantee the system cannot keep. Every limit is in section 8.

## 3. Model

- **Keyed unit**: an `IServiceUnit` contract whose operations carry a `[GrainKey]` parameter (G1). Its handler holds state `TState`.
- **Callers are trusted backend processes**, such as game servers, matchmakers and player-facing gateways, over mutual TLS
  (SCLSL027). Players never connect to grain hosts directly. This follows from MemoryPack's trusted-data-only rule and from the
  existing security posture (my call).
- **Partitions**: `P` fixed partitions, a compile-time constant (default 1024). A key maps to partition `hash(K) mod P` using a
  stable hash of the key's bytes, never `GetHashCode`.
- **Host list**: JSON with a configuration epoch and an optional zone per host:
  `"Grains": { "Epoch": 7, "Hosts": [ { "Address": "10.0.0.1:5000", "Zone": "a" }, ... ] }`.
  P4 adds `Founders` (the first hosts, default all), `MaxHosts` (default the list) and `Removed` per host. The list only grows, and a
  removed host keeps its position. The founders, their zones and `MaxHosts` never change: together they are the cluster's genesis.
  Frames and calls carry a fingerprint of the genesis where they carried the epoch. Another fingerprint means another cluster, and
  its frames are dropped. Another epoch with the same fingerprint is served, so a new list can be applied host by host.- **Replica set of a partition**: the top `R` hosts by **rendezvous hashing** of `(partition, host)`, distinct zones first. `R` is
  compile-time (default 3). Hosts compute the same sets independently from the same list, with no discovery.
- **Each partition is a Raft group** over its replica set. The **leader** is the grain owner for every key of the partition. One
  Raft log per partition carries the entries of all its keys, so replication batches across keys.

## 4. Developer surface (sketch, names provisional)

> **Superseded by the shipped P2c2 surface** (this sketch is kept for the design history):
> - `[Grain(Replicas = 3|5, Partitions = N)]` goes on the **contract** (the client only sees the contract), not on the class.
> - `[Grain(Id = N)]` (also on the contract) fixes the unit id the cluster places and persists by. Without it the id is a 31-bit
>   hash of the contract's full name, so renaming the contract or its namespace moves all of its state; set it before deploying.
>   Ids are positive (LSLGR027) and unique per container (LSLGR020).
> - The grain class derives from `Grain<TState>` (`TState` `[MemoryPackable]`, parameterless constructor), or from
>   `Grain<TState, TEvent>` to publish events (6.9). The live state is the activation, and an instance field would be unreplicated
>   state. A grain is a `sealed class`: one instance per call, so a struct would only be boxed. Since P3d this replaces
>   `IGrainState<TState>`; the generated host writes `State` through a class cast and the grain needs no `State = new()`
>   initializer, which saved 20-80 B per call.
> - The generated client raises a `<Unit>Failover` event of `Action<GrainFailover>`, with
>   `GrainFailover(Partition, From, To, Replayed)` (host indices, -1 if unknown).
> - `[ReadOnly]` is implemented as described in 6.12. Not shipped yet: `IGrainContext` (clock, random, request id) and the
>   `KeyedActivations<...>`/`IGrainPolicy` closed types; `Deduplicated`/`RewoundTo` are not in `GrainFailover`.

```csharp
public interface IPlayer : IServiceUnit
{
    ValueTask Move([GrainKey] long player, Vector2 to);                          // input: tentative, no result (6.6)
    [Durable] ValueTask<bool> Buy([GrainKey] long player, int itemId);           // committed before reply, may return a value
    [ReadOnly(MaxStalenessMs = 50)] ValueTask<Profile> Profile([GrainKey] long player); // any replica, bounded staleness
    IAsyncEnumerable<RoomEvent> Events([GrainKey] long room, CancellationToken token); // subscription, resumable (6.9)
}

[Grain<long, PlayerState>(Replicas = 3)]
public sealed class PlayerGrain(IGrainContext<PlayerState> ctx) : IPlayer { /* ctx.State, ctx.Clock, ctx.Random, ctx.RequestId */ }

remote.Failover += static (in GrainFailover e) => { /* e.Partition, e.From, e.To, e.Replayed, e.Deduplicated, e.RewoundTo */ };
```

Compile-time rules, each enforced by a diagnostic:
- **A non-durable mutating operation returns no value** (`ValueTask`/`void`). It is an *input*, and its effects are observed
  through reads and streams. An operation that must return a value is `[Durable]` or `[ReadOnly]`. This one rule means a client
  never holds a tentative result that a failover could silently change.
- `Replicas = 1` emits the plain G1 path: no Raft, no lease, no client id or sequence, no watermark, unchanged wire format.
- `Replicas` must be odd (1, 3 or 5): diagnostic otherwise (11.5).

The generator emits a concrete closed type per unit, for example
`KeyedActivations<long, PlayerState, PlayerGrain, __PlayerPolicy>`. Its `__PlayerPolicy : struct, IGrainPolicy` exposes
`static abstract` constants (replicas, partitions, mode, timeouts), the same pattern as today's `IStreamPolicy`, so the JIT folds
them. `TState` is encoded with its MemoryPack-generated formatter. Activation tables are
`Dictionary<TKey, Activation<TState>>`, with struct keys where possible. No reflection, so Native AOT is unaffected.

## 5. Mechanism

- **Generator partials** (first real consumer):
  - Host aspects: `Resolution` (partition and leader check, activation) and `Invocation` (turn, proposal, commit wait, dedup).
  - Client aspects: `ConnectionChoice` (leader cache per partition), `RequestWriter` (client id + sequence) and `ResponseReader`
    (watermark, statuses).
  - Constraint: today, any partial that overrides `CallShape` disables the raw fast path for the whole client. Either the grains
    client does not override `CallShape` for non-keyed operations, or that limitation is fixed first.
- **Host-to-host traffic is an LSL contract** (`IRaft : IServiceUnit`: `AppendEntries`, `RequestVote`, `PreVote`,
  `InstallSnapshot`, `TimeoutNow`, `Heartbeats`). It is generated by LSL over TCP with mutual TLS, so there is no new transport or
  serializer.
- **Multi-Raft amortization**: a host belongs to many partitions, so heartbeats for every partition shared with a peer are
  coalesced into one message per host pair (as CockroachDB does). Appends to the same peer share the batching from C1. The cost
  scales with host pairs, not with partitions or keys. Coalescing is only transport: each partition still carries its own
  heartbeat fields (`Term`, `Index`, `LogTerm`, `Commit`, `Round`, `Incarnation`). Idle partitions are not quiesced yet, so every
  active partition heartbeats every interval.
- **Partition count**: `P` is an upper bound, and partition structs are allocated lazily the first time one of their keys is used.
- **Raft core**: a small, purpose-written state machine, required for deterministic simulation (9). The standard spec is
  followed: election restriction, commit only entries of the current term, PreVote and CheckQuorum, leadership transfer, learners,
  snapshots. No new protocol is invented.

## 6. Protocol

### 6.1 Steady state (leader `A` of partition `p`, followers `B`, `C`)

1. A keyed request reaches `A` with `(clientId, seq)` (6.5).
2. `A` takes the key's turn, applies the dedup and order rules (6.5), and runs the handler against `TState`.
3. `A` appends one **log entry per key per batch**: the key, a log-time timestamp, the new serialized `TState` (coalesced over
   every call in the batch), and the records of every call in that batch (`clientId`, `seq`, the client's ack, the durable and
   failed flags, and the result bytes for `[Durable]` calls and for failures). The timestamp continues the log's time base
   (the last applied entry's), not the leader's own clock, so dedup expiry measures log time across leaders.
   State and dedup metadata are therefore a single atomic cut.
4. Entries ride the per-follower append batch, which also carries other keys of `p` and other partitions to the same peer. The
   entries of one batch go out in a single append round.
5. An input operation whose handler succeeds replies immediately, before commit; its `Ok` only acknowledges receipt. A `[Durable]`
   operation, and any call whose handler failed, replies once its entry is committed (majority), with the stored outcome: a
   failure published before commit could re-execute after failover with another outcome.
6. Before sending any reply, `A` checks its **leader lease** (6.3). This check is at publication time, not at invocation time, so
   an invocation that paused across the lease expiry never publishes. Its client retries.
7. **Invocation fencing.** Every invocation records the term in which it started. On losing leadership, the leader discards
   every live activation and cancels in-flight invocations. If it later regains leadership, it rebuilds activations from committed
   state. An invocation proposes and publishes only if its start term equals the current term. A handler that paused across a
   lost-and-regained leadership therefore cannot act on state it read before.

`Replication = Log` (opt-in): the entry carries the request bytes instead of the state. That costs no serialization, but handlers
must be deterministic (6.11), and followers apply entries in order (or apply lazily from the last snapshot).

### 6.2 Snapshots

A partition's log is truncated by snapshots: the serialized states of its keys plus the dedup table. Snapshots are taken from
the bytes already held, synchronously at apply (every `SnapshotEveryEntries` applied entries, or `SnapshotMinBytes` logged bytes,
O(state) on the apply path). Taking them asynchronously (serialization off the apply thread over immutable byte references) is a
P3 item still open. A replica that falls behind receives `InstallSnapshot`. Followers keep state as
serialized bytes and deserialize only when they become leader, and then per key on first use. With `Durability = LocalLog` (14) a
compaction snapshot is not written to disk when it is taken: the host log already holds its entries, and the log's copy-forward
persists it once per segment rotation. Only an installed snapshot that replaces the log is written before the follower answers.

`InstallSnapshot` travels in chunks of `MaxAppendBytes` (1 MB), as in the Raft paper (offset, total size), one chunk in flight per
peer: each acknowledgement sends the next chunk at once, and an unanswered chunk is resent from the last acknowledged offset on the
first heartbeat at least `HeartbeatIntervalMs` after it was sent, together with the empty heartbeat Append (which finds a snapshot
already installed whose answer was lost). Only the answer that ends exactly where the chunk in flight ends sends the next chunk at
once, and the acknowledged offset only moves forward (or back to 0): a late or duplicated answer never starts a second chunk stream.
The leader finishes the snapshot it started once a chunk is acknowledged, even if it
compacts again meanwhile. The follower assembles chunks in order from one leader and term and installs only the complete snapshot;
it answers how many bytes it holds (0 without the prefix), so a duplicate or out-of-order chunk just tells the leader where to
resume; it drops a half-received snapshot when the term changes or its log already covers it. The ceiling is the size of one array (~2 GB) instead of one transport message (16 MB).

### 6.3 Leader leases (safe definition)

These are standard Raft leader leases with CheckQuorum:
- The leader records `t0`, the time it **sends** a heartbeat round, on its own monotonic clock.
- When a majority acknowledges that round, the lease is valid until
  `t0 + ElectionTimeoutMin × (1 − MaxDrift) / (1 + MaxDrift) − Margin`. Each clock's rate is assumed within `1 ± MaxDrift`; the
  ratio covers a slow leader against fast voters.
- A follower that heard from a current leader refuses votes and pre-votes for `ElectionTimeoutMin` after that contact.
- Measuring from the leader's own send time makes message delay harmless: the review's delayed-grant schedule cannot happen.
- Leases protect reads and replies. Writes are protected regardless by Raft commit, because a deposed leader cannot commit.
- **CheckQuorum is round-based**: the leader steps down when, on starting a new round, fewer than a majority (itself included)
  acknowledged any of its last `K = max(2, ElectionTimeoutMin / HeartbeatInterval)` rounds. A paused leader sends no rounds, so the
  pause itself does not depose it, but its lease still expires by time and it serves nothing until a majority acknowledges a new
  round.
- Only rounds sent **after** the election count toward the lease; the election itself is not an acknowledgement.
- A reply to a stale term carries no round (and no match index): a delayed message from a previous incarnation or term can never
  count as an acknowledgement for a new leader of the responder's term.
- **Restart stickiness**: a restarted node with a persisted term refuses votes and pre-votes for `ElectionTimeoutMin` after
  starting, because it may have followed a live leader just before crashing.
- Caller contract: each node's clock is monotonic, and every voter of a partition uses identical `ElectionTimeoutMin` and
  `MaxDrift` (the lease of one relies on the stickiness of the others).

### 6.4 Elections and terms

- Failover is a normal Raft election: PreVote, then RequestVote. Each voter votes once per term, and votes are bound to a
  candidate.
- The election restriction ensures the winner holds every committed entry. There is no "longest tail" choice; a new leader's
  log is authoritative and conflicting suffixes are truncated.
- A new leader serves only after committing an entry of its own term.
- **Raft hard state is always persisted**, even with memory-only data: `currentTerm` and `votedFor` per partition go in a small
  local file, fsynced when they change. That happens only during elections, so it costs nothing in steady state. A restarted host
  can therefore never vote twice in a term.
- Election timeout: compile-time default 1000 ms on `[Grain]`, overridable in JSON as deployment tuning. The override must be
  identical on every host of a partition (6.3).
- **Incarnation**: each host keeps a counter, incremented, persisted and fsynced at start before any Raft node is created. Every
  node of that start carries it, so a leader can tell a restarted replica's replies from those of its previous life (8).

### 6.5 Request identity, order and deduplication

- Keyed **mutations** carry `clientId` (random 64-bit per client instance) and a **per-(client, key) sequence**. That adds 8 bytes
  plus a varint, on keyed mutations of replicated units only. Reads and subscriptions use a separate, non-sequenced request id, so
  a read served by a follower never leaves a gap in the mutation sequence.
- **Contiguous frontiers.** The leader applies a client's requests for a key in sequence order:
  - An early arrival waits for the gap up to `GapWaitMs`; then it is answered `Retry` and the client replays its whole buffer
    for the key (6.6). A partition parks at most `MaxParked` calls (1024 by default, across all clients): past that, an early
    arrival is answered `Pending` (the client resends it after a heartbeat), so a client that opens gaps on purpose cannot fill the
    partition. Parked calls are indexed by (client, key, seq) and kept in arrival order, so neither admission nor expiry scans them all.
  - Gaps are rare because requests travel in order over one TCP connection; only reconnects and replay reorder them, and replay
    is sent in order.

  The applied, committed (watermark) and client-received frontiers are all contiguous prefixes. Out-of-order acknowledgements
  are tracked sparsely beyond them.
- **Dedup table**: per `(clientId, key)`, the contiguous applied prefix plus the stored outcomes the client has not yet
  acknowledged: results of `[Durable]` calls and handler failures (error bytes) of any call. It lives in the replicated state cut (6.1 step 3) and survives elections and snapshots.
- **Scope of exactly-once**: effects on the grain's replicated state. The rest is handled as follows:
  - **Calls from a grain to another grain**: the calling grain is itself a client. Its client id is derived from
    `(unit, key)`, and its per-target sequence counters live in its replicated `TState`. A re-execution after failover starts from
    the committed counters, so it reuses the same sequences and the target deduplicates them. Distinct parent keys never collide.
  - **External side effects** (payments, third-party APIs) use `ctx.RequestId` as an idempotency key with the external system.
    The alternative is a committed outbox: the entry records the intent and a delivery worker sends it idempotently. Otherwise
    they are outside the guarantee.

### 6.6 Watermark and client replay

Games already keep unconfirmed inputs for client-side prediction. Here the trusted backend caller keeps unconfirmed **requests**
for the same reason, availability:
- **Watermark.** Every keyed response carries it: the contiguous prefix of this `(client, key)`'s sequences committed in the
  partition log. It is a varint of a few bytes. It is a log fact, so it survives leader changes; a new leader computes it from the
  log, not from fresh counters. Fence replies (`NotLeader`/`Electing` to invocations cut by a leadership change) carry
  watermark 0; the client keeps the highest watermark it has seen.
- **Client buffer.** The client keeps the already-serialized bytes of every request it has not yet seen confirmed (typically one
  batch, sub-millisecond). A request is confirmed once the client has its final reply and the watermark covers it; the client then
  drops it.
- **Replay.** After a failover the client resends, in order and before new calls, every unconfirmed request, with the same ids:
  the ones with no final reply yet (even if the watermark covers them) and the ones above the watermark. The leader answers what is
  committed as a duplicate, with the stored `[Durable]` result and the watermark, and executes the rest.
- **Confirmation.** An unconfirmed request is also resent within `DedupRetentionMs / 4` of idleness on its key, failover or not.
  Otherwise the dedup record can expire under it (8), and a later replay would be applied again.
- **Client ack.** Each request carries the client's ack: the contiguous prefix of its seqs that it has received *and* that the
  watermark covers. The leader drops stored results up to it. The ack is never above a committed watermark, so a leader never lets
  the frontier of a `(client, key)` fall below it, not even after the record expired and an old replay re-created it lower.
- **Input operations return no value** (4), so the client holds no tentative result that could differ after re-execution.
  `[Durable]` results are committed before the client sees them. The only visible effect of re-execution is through streams and
  reads, covered by `Rewind` (6.9).
- **What can still be lost.** An input is lost only if the leader and the issuing client both fail before it commits.

### 6.7 What the client sees

1. The client keeps a cached leader per partition. A call fails over when:
   - the connection drops,
   - the call times out, or
   - the host answers `NotLeader(hint)`.
2. It then tries the hinted host, or the partition's replicas in rank order. A host in an election answers
   `Electing(retryAfterMs)`, so the client waits that long instead of polling. A new leader that has not yet passed its lease
   read answers `Electing(HeartbeatIntervalMs)` with hint = itself, so the client retries the same host.
3. Calls to the partition are queued; the replay (6.6) goes first.
4. The `Failover` event is raised. Application code awaiting a call just sees it complete, unless the move exceeds that call's
   timeout.

Two more statuses steer the replay:
- `Retry`: the leader dropped the request (gap not filled within `GapWaitMs`, or a malformed seq/ack at the trust boundary).
- `Pending(retryAfterMs)`: the same seq is already executing or uncommitted on the leader; the client waits and resends.

The client replays its whole buffer for the key (6.6) on `NotLeader`, `Electing`, `Retry` or connection loss, and only that seq
on `Pending`.

`NotLeader`, `Electing`, `Retry`, `Pending` and `Rewind` are new response statuses. They are known at compile time, sent only on
keyed operations, and need no handshake.

### 6.8 Planned handoff

Planned handoff is Raft leadership transfer, done per partition before a host stops:
1. The leader **relinquishes its lease**: it stops publishing replies and lease reads, fences in-flight invocations (6.1 step 7)
   and queues new requests.
2. It replicates until the target's log matches.
3. It sends `TimeoutNow`; the target wins the next term immediately.
4. It answers the queued calls with `NotLeader(target)`.

If the leader crashes mid-transfer, this falls back to a normal election plus client replay. In the failure-free path nothing is
lost and nothing is replayed. The pause is about one round trip, since committed state is already on the target. Partitions are
moved in batches. Most real downtime is planned, which is why this matters most.

As implemented (P3a):
- **Trigger.** Disposing a host's `GrainsNode` hands off first, then stops; the generated `StopGrainsAsync` gets it unchanged. The
  whole step is bounded by `GrainsOptions.HandoffTimeoutMs` (5000; 0 = no handoff, a stop is then a crash for the cluster).
  Partitions move `GrainsHostOptions.HandoffBatch` (64) at a time.
- **Target.** The follower with the highest match that is not `Recovering` and acknowledged one of the last two heartbeat rounds,
  scanning from a start rotated by partition, so one host does not receive every leadership. A dead or just-restarted follower keeps
  its last match, which ties a live one's on an idle partition, so the recent acknowledgement is what makes the target live. With no
  such follower the partition is not handed off and stops as before. If the target answers as a restarted learner mid-transfer, the
  leader aborts at once instead of waiting out the transfer window.
- **Partition.** From the start of the handoff, new calls and calls waiting for a sequence gap answer `Electing(RetryAfterMs =
  HeartbeatIntervalMs / 4, hint = target)` without being admitted. Calls already admitted run, commit and publish under the lease
  as usual. Once nothing of the partition is unsettled (no call open, nothing staged, held or proposed but unapplied), it asks the
  node for the transfer.
- **Raft.** `TransferLeadership` drops the lease at once and does not extend it while transferring; `Propose` refuses. When the
  target's match reaches the last index, the leader sends `TimeoutNow` once (term, `TransferFrom`, round). The target campaigns at
  once in the next term, without PreVote, and its votes carry `TransferFrom` and that round. A transfer vote bypasses a voter's
  stickiness only if `TransferFrom` is the leader that voter follows, in the term right after its own, and the voter has seen no
  round of that leader later than the `TimeoutNow` round plus `ElectionTimeoutMinMs` worth of heartbeats. A delayed transfer vote
  therefore never overrides a newer leader.
- **Abort.** If the leader has not stepped down `ElectionTimeoutMinMs` after the start (target dead, `TimeoutNow` lost), it aborts
  and stays leader; its lease returns only with rounds after the transfer's window, the same bound the voters' bypass uses, so a
  late transfer vote can never meet a leader that holds a lease.
- **Client.** An `Electing` reply whose hint names another host is sent only by a leader handing off; the router follows it at once
  and clears that host's suspicion (it is alive: the leader just replicated to it). After a connection loss the client also probes
  the host (an empty `Deliver`, each attempt bounded by the suspect window) and clears the replicated routers' suspicion as soon as it
  answers, so a host that comes back from a rolling restart is trusted again before anyone calls it. Placed calls still trust only a
  real reply.
- **Measured** (3 hosts on loopback, mTLS, default Raft options): the client-visible pause when the leader's host stops is 32 ms
  median (max 46) with handoff, against 1066 ms (max 1076) for a crash of the same host. A rolling restart of all three hosts under
  4 concurrent durable loops loses and duplicates nothing, and its longest call stays below the election timeout.

### 6.9 Streams (subscriptions)

- A `[GrainKey]` stream is a **subscription to the key's event log**. It does not hold the key's turn; operations append events
  under the turn. A room's subscription therefore never blocks writes to the room. This differs from G1's "a stream holds the turn"
  (my call, for rooms).
- Events carry the position `(term, index, ordinal)`: one log entry can hold several calls and events, and the ordinal tells them
  apart. The leader keeps a bounded window of recent events in the replicated state.
- On failover, the subscriber resubscribes with the last position it saw:
  - The new leader continues from there.
  - If the subscriber saw events from uncommitted entries that the new leader never had, it first receives `Rewind(toPosition)`.
    This is rollback-netcode semantics.
- Events marked as coming from committed entries only (an attribute option) are never rewound, at a delay of one commit.

**P3d implementation in progress:**

- An event-publishing grain derives from `Grain<TState, TEvent>` and calls `Publish` during a handler. The events and state are
  included in the same log entry, including when the handler fails. Outside the handler `Publish` throws. One event type per
  grain can represent multiple cases using a C# union or a MemoryPack union.
- A subscription returns `IAsyncEnumerable<GrainEvent<TEvent>>`, takes a grain key and an optional cancellation token, and its
  implementation returns `Subscription()`. The generated host serves it without executing that body. `[Durable]` on the
  subscription limits delivery to committed events; otherwise a `GrainEvent` with `IsRewind` tells the consumer to discard events
  after its `Position` before applying subsequent events.
- The client resumes from its last delivered position and retains the greatest committed index received with an event or the initial
  admission. Once the host admits the
  subscription, the initial frontier also survives a reconnect before the first event; a disconnect before admission cannot preserve
  that frontier. If the required history has left the window, enumeration throws `GrainStreamLostException`: read the state and
  start a new subscription. The client never silently skips the missing history.
- The leader caps live subscriptions and rejects invalid subscription requests. A bounded per-subscriber queue overflows rather than
  blocking writes; the router resumes from the last delivered event. The transport also caps queued stream bytes and signals overflow
  for resumption. Server-side replay overflow, transport overflow and failover are covered by TCP/mTLS integration tests; the
  subscriber simulation invariant remains to be verified.

```csharp
[MemoryPackable]
public sealed partial record RoomSaid(string Text);

[MemoryPackable]
public sealed partial class RoomState { public int Count { get; set; } }

[Grain(Replicas = 3, Partitions = 1, Id = 6901)]
public interface IRoom : IServiceUnit
{
    ValueTask Say([GrainKey] long room, string text);
    [Durable] IAsyncEnumerable<GrainEvent<RoomSaid>> Watch([GrainKey] long room, CancellationToken token = default);
}

public sealed class RoomGrain : Grain<RoomState, RoomSaid>, IRoom
{
    public ValueTask Say(long room, string text)
    {
        State.Count++;
        Publish(new RoomSaid(text));
        return default;
    }

    public IAsyncEnumerable<GrainEvent<RoomSaid>> Watch(long room, CancellationToken token = default) => Subscription();
}
```

### 6.10 Witness for `R = 2`

- A witness host (`"Witness": true`) votes in elections but stores no data.
- Data acknowledgements and the watermark require **both** data replicas. The witness never counts toward commit, so it cannot
  advance durability.
- Consequence, documented:
  - With one data replica down, an **existing** leader keeps serving linearizable reads.
  - A **replacement** leader cannot serve them, because it can't commit its first entry without the other data replica.
  - `[Durable]` writes and the watermark stall until the replica returns.
  - `[ReadOnly]` stale reads stay available.

### 6.11 Determinism support

- `ctx.Clock` is the timestamp the leader stamps into the entry. `ctx.Random` is seeded from `(key, entry index)`.
- In `Replication = Log` units, the generator flags `DateTime.Now`, `Random.Shared`, `Guid.NewGuid`, `Stopwatch` and I/O calls in
  handler bodies. This is syntactic and catches the common cases, not all of them.

**As implemented (P3e):**

- `[Grain(Replication = GrainReplication.Log)]` goes on the contract, next to `Durability`; the default is `State`, whose entries are
  unchanged byte for byte. A Log entry (formats 3 and 4, the latter with events) carries no state: each call record adds its operation id,
  its clock as a delta to the entry's timestamp, and its args.
- Replicas apply a Log entry by queuing its calls per key. The state is materialized only when needed: an activation, a read or a
  snapshot. The unit's compiled operation table replays the pending calls in order, from the last materialized state. A snapshot first
  materializes everything, so it never carries pending calls. No batch serializes state, and the leader's live activation is never
  serialized.
- `Grain<TState>.Clock` is the stamp of the call's admission. It never goes below an earlier call of the partition and is recorded with
  the call. `Grain<TState>.Random` is seeded from the call's client id and seq, so a replay sees the same values. Both are also available
  in `State` units.
- A replay runs each handler synchronously. If its failure doesn't match the recorded one, or it doesn't complete at once, the call
  counts as a divergence in `GrainsNode.LogDivergences`; the partition keeps going.
- Generator: LSLGR034 (error) for an `async` write operation of a Log unit; LSLGR035 (error) for Log on a unit that isn't replicated;
  LSLGR033 (warning) for the common non-deterministic calls in a write operation's own body: `DateTime.Now/UtcNow/Today`,
  `DateTimeOffset.Now/UtcNow`, `Environment.TickCount(64)`, `Random.Shared`, `new Random()`, `Guid.NewGuid`, `Task.Delay`,
  `Stopwatch`, `File`, `Directory`, `FileStream`, `HttpClient`, `Socket` and `Console`. A helper method that uses them isn't seen.
- Proof:
  - The grain simulation runs every fifth seed in Log mode. The replay recomputes each call's failure and must match the recorded one,
    its operation, its args and non-decreasing clocks.
  - A generated end-to-end test kills the leader. The new leader then returns what the dead leader computed with `Clock` and `Random`,
    with no divergence. It fails if the replay uses another clock.
  - Native AOT (win-x64): the smoke test built with `-p:SmokeReplication=Log` fails the leader over, so the new leader replays every call,
    including a failed one that keeps its mutations; 0 IL3050 and 0 divergences.
- Cost (`ReplicatedComparisonBenchmarks --probe`, 3 hosts with mutual TLS, an 8-byte counter state; median of 15 rounds x 3 interleaved
  pairs; allocations are for the whole process, so all 3 hosts count): Log is within noise of State (+0.1% to +3.4%; reruns move
  +-10%), with +143 to +188 B per single call and +65 to +83 B per call in batches of 100. Log saves no time here, because the state is
  as small as the args; it pays off when the state is much larger than the args. The replay first reused nothing: a call object and a
  `Task` per replayed call, each key's pending list regrown after every snapshot, and the generated handler serializing the result and
  events that a replay discards (+1340 B per `[Durable]` call). Now it reuses one call object per key, skips `AsTask` for
  completed handlers, keeps up to 64 pending lists per partition, and `GrainCall.Replaying` makes the generated code skip that
  serialization.

### 6.12 Read-only operations

- `[ReadOnly(MaxStalenessMs)]` reads may be served by any replica whose applied state is at most that old, measured against the
  leader's timestamps carried in heartbeats. They stay available during elections.
- Without the attribute, a read goes to the leaseholder, which serves only after its applied index reaches the commit index of its
  term (linearizable). In the Raft core this is `CanServeLeaseRead`: a valid lease, a commit index whose entry is of the current
  term (the new leader's no-op is committed), and applied index >= commit index.

**As implemented (P3c):**

- `[ReadOnly]` (`MaxStalenessMs = 0`, linearizable) is served by the leaseholder, with everything committed applied and no handoff
  in progress. `[ReadOnly(MaxStalenessMs = N)]` is served by any replica that is not `Recovering`, has everything committed applied,
  and was in sync with its leader within the last `N` ms of **its own monotonic clock**: the last accepted `Append` of a newer round
  of the term's leader after which its commit reached the leader's (`RaftNode.CanServeStaleRead`). No cross-host clock comparison.
- A read is never logged and takes no seq: it serves the **committed** bytes of the key, deserialized into a fresh instance. A
  tentative write (an input acknowledged before commit, a `[Durable]` awaiting commit) is not visible until committed, and what a
  read handler mutates is discarded. The replica's executor only checks readiness and hands back the bytes (immutable, from the
  log); the handler runs outside it, so a slow read never delays the partition.
- Wire: `IGrainsPeer.Read`, body `[key][op id][args]`, with no client id, seq or ack. The operation's kind and staleness come from the
  host's compiled table, never from the request: a write op sent via `Read` answers `Failed` without running, and a read op sent via
  `Invoke` fails inside the unit (its seq is covered). A read never touches session or dedup state.
- Client: `GrainRouter.ReadAsync` sends linearizable reads to the cached leader (else rank order) and rotates stale reads across the
  replicas; `NotLeader`/`Electing` go to the hint or the next replica, a connector failure is a host loss, and it backs off
  `RedirectBackoffMs` after two rounds without an answer. It retries until an answer or cancellation.
- Generator: LSLGR028 (`[ReadOnly]` on a unit that is not replicated), LSLGR029 (also `[Durable]`, no result, or negative staleness).
- Measured (LocalLog, probe 15, 6 rounds): `Read` 47.7 us / 1371 B, `StaleRead` 46.7 us / 1366 B, against `Durable` 120 us / 2.8 KB.
  Write rows against the build before P3c, in alternating order: within noise, same bytes.

## 7. Costs

| Where | Cost |
|---|---|
| Non-keyed operations; `Replicas = 1` units | None (anti-goal) |
| Keyed call on the leader | Activation lookup + turn (G1) + dedup check + lease check at reply + append to the partition batch |
| Serialization | Once per key per batch (coalesced). `Log` mode: none |
| `[Durable]` call | + one commit round trip to the nearest majority (in-datacenter, ~50-200 µs) |
| Wire, keyed requests of replicated units | Requests + 8 B client id + varint seq + varint ack delta (`seq - ack`, usually 1 B); responses: status + varint watermark + leader hint, retry-after or result depending on the status |
| Host-to-host | Batched appends + one coalesced heartbeat per host pair per heartbeat interval (per-partition fields inside; no quiescing of idle partitions yet, 5) |
| Memory | `R` serialized copies of each key's state (followers hold bytes only); dedup outcomes (durable results and failures) not yet acknowledged; event window per subscribed key; client buffer of unconfirmed requests |
| Failover time | Election timeout (~1 s) + one round trip; deserialization is lazy, per key |

## 8. Limits (stated, not hidden)

- **Untrusted input from authenticated clients and peers** (hardening, 2026-12-05): a null key (a string or class key whose MemoryPack
  length is -1) is rejected at the replica's entry points, before the executor, so it fails only that request; inside, it would fault
  the replica, and repeating it marked the partition dead on the host. A snapshot chunk's declared total size is not allocated up
  front: the partial buffer grows with the bytes that arrive (doubling, capped by the declared size), so a peer cannot make a host
  reserve gigabytes with a few bytes. Parked calls are capped per partition (`MaxParked`). `PostgresGrainStorage` keys are
  capped at 2 KB (`MaxKeyBytes`): the key is in the primary key, and a statement that fails would fail its whole write batch. A
  persistent grain whose write or clear fails for any reason (not only an etag conflict) is evicted, and the next call rereads the
  store.

- **Subscriptions**: `EventWindow` retains 256 committed events per key by default, not a byte limit. `SubscriberBuffer` holds 1024
  items per subscription by default, and `MaxSubscriptions` admits at most 10,000 live subscriptions per host by default. Falling
  behind the window ends the stream with `GrainStreamLostException`. The client transport's `MaxStreamBufferBytes` accounts for
  queued arrays plus 32 bytes per response, not the item currently being consumed or transport buffers.
- **Majority of a partition's replicas lost** (2 of 3), for example a whole zone when replicas aren't spread across zones: the
  partition is unavailable until enough of them return.
- **`Durability = LocalLog` (default since P3b, 14)**: every replica's Raft log and snapshots are on its host's disk, written before
  any message that depends on them leaves the host, with an fsync scheduled every `LocalLogFlushMs` (100 ms). Timer scheduling and
  disk latency can delay the fsync, so this interval is not a strict upper bound on the loss window. A process crash or restart, of one
  host or of the whole cluster, loses nothing: a restarted replica is a voter with its data at once. **Loss window:** a power loss
  (or OS crash) can lose the log written since the last completed fsync; acknowledged writes are lost if a majority of a
  partition's replicas lose the relevant data together. `LocalLogSync` closes the window: it
  fsyncs before any message leaves (measured ~+1.1 ms per fsync, two in the path of a `[Durable]` call: leader and follower).
- **`Durability = Memory`** state is lost if a majority of a partition's replicas lose memory before repair. For example, 2 of 3
  crash before the first restarted one has caught up. A restarted replica keeps its persisted Raft hard state and rejoins as a
  **learner**: it neither votes nor counts toward commit until it has caught up with a leader. An empty voter could otherwise elect a
  leader that lacks committed entries. Unrepaired replicas count as unavailable.
  - A restart loses the snapshot as well as the log.
  - A learner's acknowledgements count toward commit only after the restart: its replies carry its incarnation, and the leader
    discards its earlier match on the first reply of a new incarnation (incarnation fence). The learner leaves `Recovering` once
    the leader has echoed that incarnation and its log reaches that leader's commit index of the current term.
  - A partition with a majority of replicas in `Recovering` is unavailable even if one follower with full data survived: no
    leader can be elected. Recovery needs an operator restore from the external snapshots (P4d, section 8).
- **Whole-cluster restart** keeps the state with `LocalLog` (partitions found on disk elect leaders at start, without waiting for a
  call) and loses it with `Memory`. G3 (P4d: external snapshots and an operator restore) is the alternative.
- **Restarted host and planned stops**: a `LocalLog` host votes as soon as it starts, and its peers reconnect on their next send to
  it. A connect to a host that is still down fails at once (also on Windows, where host links disable SYN retransmission: otherwise a
  refused connect retries for ~2 s and held the peer's send queue for the whole `ConnectTimeoutMs`, so a leader just handed to the
  restarted host waited that long for the third host's acknowledgements). A rolling restart should still wait for the restarted
  host's replicas to follow a leader before stopping the next host.
- **Idle keys**: eviction drops the live object on the leader after `ActivationIdleMs` (default 15 min, like Orleans'
  `CollectionAge`) without calls, once nothing of the key is left to commit (no running, queued or unserialized call, nothing staged
  or proposed but unapplied). The serialized state stays in the partition, so nothing is lost: the next call rebuilds the activation
  from the committed bytes. To remove a key's state, an explicit `[Deactivate]` operation does it, or G3 moves it to the store.
- **Stored outcomes per `(client, key)`** (the results of `[Durable]` calls and the failures, kept until the client's ack covers
  them) are capped at `MaxStoredOutcomes` (default 1024), applied in log order on every replica. A client that never acks (a
  generated client always does) keeps only its newest 1024; replaying a seq whose outcome was dropped answers `Expired`, even when
  it was an input that stored nothing, because the two cannot be told apart.
- **Leader and issuing client lost together**: that client's uncommitted inputs are lost.
- **Dedup retention**: a `(client, key)` dedup record expires once `DedupRetentionMs` of log time pass without a new call record for
  that pair (default 10 min). Log time is the leaders' entry timestamps, not wall clocks. Expiry happens at the next sweep, and sweeps
  run every `DedupRetentionMs / 4` of log time, so a record lives up to about `1.25 × DedupRetentionMs`. A replay older than that is
  no longer deduplicated: it is applied again, or it answers `Expired` (never an empty `Ok`): a `[Durable]` replay whose stored
  result is gone, and any replay of a seq between the client's ack and the first seq of a pair record recreated above it (its
  outcome is unknown; an `Ok` there could hide a failure). The confirmation rule (6.6) keeps a live client clear of it, unless the
  client is cut off from every ready leader for longer than the retention.
- **Stale reads** (`[ReadOnly(MaxStalenessMs = N)]`): the bound is measured on the serving replica's clock from when it received the
  leader's message, so the real staleness is up to `N` plus that message's one-way delay. An input acknowledged before commit is not
  visible to any read until it commits (typically one round); read-your-writes needs `[Durable]`.
- **Clocks**: lease safety assumes monotonic clock rates drift by less than `MaxDrift` (for example 1%). Wall-clock
  synchronization is not required.
- **External side effects**: exactly-once only through idempotency keys or the outbox (6.5).
- **Host-list changes** need Raft membership change per affected partition: joint consensus or single-server changes, plus learner
  catch-up. That is phase P4: P4a (the Raft core), P4b (the runtime), P4c (ranges and automatic adjustment) and P4d (G3) are done.
  - P4a, as implemented: single-server changes with learners. `RaftEntryKind.Config` carries the full configuration (voters,
    learners, topology epoch). It takes effect when it is appended and is rolled back if truncated. Every snapshot starts with the
    configuration at its index. Only voters count toward commit, CheckQuorum, lease and votes. A leader proposes a change only with
    the previous one committed, an entry of its own term committed, and at least 3 voters left. It promotes a learner only if it is
    caught up, active and not `Recovering`. A leader that removes itself steps down once the change commits.
  - P4a proof: unit tests and the Raft simulation with 5 nodes and random chained changes. 3000 seeds are safe and 300 recover
    after healing. Four mutations are caught.
  - P4b, as implemented:
    - Bootstrap: a partition's initial configuration is its placement over the founders, removed ones included. Every process
      computes the same one at any epoch. A host refuses to start if the genesis or a replicated unit's `Partitions`/`Replicas`
      differs from its first start (`StatePath.genesis`).
    - Target: placement of `Replicas` over the active hosts. On each tick, a partition's leader takes one step toward it, once the
      previous change has committed: it adds a missing host as a learner, then promotes it (only when caught up), then removes surplus
      voters, then surplus learners. A leader that must leave first hands off leadership to a voter that stays. A leader whose list
      is older than the configuration's epoch changes nothing.
    - Hosts: once the list is no longer the genesis list, founders create all their partitions at start, and a message from any
      listed host creates a replica (passive until a leader adds it). A host whose store is new in a changed cluster starts its
      empty replicas as `Recovering`, so a host that lost its disk cannot vote twice. A removed member keeps receiving appends until
      it acknowledges a round after the removal committed. Its host then frees the replica and drops that partition's messages for
      `4 x ElectionTimeoutMaxMs`. After that, only a message (a leader adding it back) recreates the replica; a client call never
      does, since the founder's bootstrap configuration is stale once the host has left. In a changed cluster, a `Recovering`
      replica that hears no leader for `2 x ElectionTimeoutMaxMs` is freed too: one recreated from the bootstrap configuration by a
      late message believes it is a member and nobody contacts it. Freeing it costs no quorum (it does not vote).
    - API: `GrainsNode.ApplyTopology` and `GrainsClient.ApplyTopology` take the new list; the caller decides how to expose them
      (authenticated and authorized). A removed host can stop once `GrainsNode.LiveReplicas` reaches 0.
    - Proof: 3 to 5 hosts, then a founder is removed, under load in memory, with no write lost or duplicated. Over TCP with mutual
      TLS, a host is added and another removed and stopped, and each `[Durable]` add returns exactly the previous count + 1.
  - Not covered yet: every host and client must take new lists from a single authoritative, versioned source. Two different lists
    with the same epoch are not detected; only certificate identity protects node ids. Removing hosts below `Replicas` leaves partitions with fewer replicas than requested; at least 3 voters
    remain. A founder that loses its disk while the list is still the genesis list rejoins as a voter with term 0 unless `ExistingCluster` is set (below).
  - P4c, as implemented:
    - Ranges: `[Grain(MaxReplicas = N)]` / `GrainUnitOptions.MaxReplicas` (odd, at least `Replicas`, at most `MaxHosts`; LSLGR036),
      `GrainsOptions.MinHosts` and `HostDownMs` (outside the genesis fingerprint).
    - Automatic adjustment: the target is the active hosts by rank minus those down, unless fewer than `max(Replicas, MinHosts)`
      would remain; then the largest odd count between `Replicas` and `MaxReplicas`. Every step still goes through the single-server
      change rules, so the adjustment never shrinks a configuration to dodge a lost quorum.
    - Availability is per host: any well-formed frame refreshes it, and a host pings the active hosts it has not sent anything to in
      `HostDownMs / 4`. A host is down after `HostDownMs` of silence. Per-partition silence oscillated (a host that left the
      configuration stopped being heard and looked available again); the ping lets a host that comes back be heard even if it
      shares no partition. Pinging the hosts it has not heard from instead was wrong: a host that heard another's pings never answered
      them, so without a shared partition it stayed down for the other.
    - Extra replicas are voters, not read learners: a learner does not count toward the quorum and does not replace a host that is
      down. Replicas do not grow with load: more voters make writes slower and the single leader still takes all writes.
    - Sources: `IGrainTopologyProvider` (an explicit list, no discovery), `GrainsTopologyFile` (polls the `"Grains"` section; 1 MB
      cap; malformed or unchanged content is ignored) and `FollowAsync` on nodes and clients (lists that do not follow the current
      one are counted in `RejectedTopologies`).
    - Per-replica availability: the leader also excludes a member that has acknowledged no round for `HostDownMs` even though its host
      is heard (a replica in a fault loop, a learner that never catches up). The exclusion lasts `8 x HostDownMs`; then the member may
      come back as a learner, and if it is still silent it is excluded again (a learner does not count toward the quorum).
  - P4d (G3), as implemented:
    - Export: with `GrainsSetup.Snapshots` (an `IGrainStorage`), every `SnapshotExportMs` a host uploads the latest snapshot of each
      partition it leads. It never replaces a stored snapshot of the same cluster with an equal or higher index, and it writes with
      the etag it read (CAS), so a deposed leader cannot move the store back. Uploads run off the partition executors.
    - Restore: an operator restore (`RestoreSnapshots = true`) runs before the node starts, only on an empty `StatePath`, and
      validates every record first (version, index and term, readable configuration, same genesis, members within the host list).
      Each partition the host is a member of starts from the snapshot, with term = the snapshot's last term and no vote, as a voter
      (also with `Memory`).
    - Procedure: stop the whole cluster, empty `StatePath` on every host, start every host with the restore before any of them
      serves (an empty majority would elect a leader without the state), then remove the flag. Writes committed after the last
      uploaded snapshot are lost; clients must restart. Each export round asks every led partition for a snapshot of what it has
      applied, so a committed write reaches the store within `2 x SnapshotExportMs`. A restore requires `ExistingCluster`.
  - `ExistingCluster` (like etcd's `initial-cluster-state=existing`): set after the first start. A host without state then comes back
    as a learner even with the genesis list, which closes the P2/P3 risk of a founder that lost its disk; and a host emptied by mistake
    and started without a restore cannot form a majority with other empty hosts. Restored hosts vote also in partitions that had no
    snapshot (empty everywhere).
- Rebalancing by load, geo-replication and cross-partition transactions are not covered.
- **Certificates** (production gate 6, 2026-12-06): a host's leaf certificate is rotated with a rolling restart (new leaf from the same CA,
  same SAN). The cluster CA is rotated without downtime with `OtherClusterCas` (follow-up, 2026-12-07): every process trusts both, then
  moves to a certificate of the new one, then drops the old one, each step a rolling restart. There is no revocation (CRL/OCSP): a stolen
  key is retired by rotating its CA.
- **Observability** (gate 6): observable metrics (`GrainsMetrics`), `GrainsNode.CheckHealth()` and optional logs (`GrainsSetup.Logger`,
  `GrainsClient.Create(..., logger)`): events when they happen, problem counters summed per second; nothing in the call path.

## 9. Phases

| Phase | Content | Proof |
|---|---|---|
| P1 (G1) | Single-host keyed activations, per-key turn, turn timeout (30 s default), self-call detection, opt-in `[Reentrant]`/`[Interleave]`, compile-time rules of 4 | Calls on one key never overlap; different keys run in parallel; eviction and recreation |
| P2 | Partitions + rendezvous, Raft core (elections, PreVote/CheckQuorum, leases, snapshots, learner rejoin), State mode, `[Durable]`, ids/dedup/contiguous frontiers, watermark/replay, `NotLeader`/`Electing`, `Failover` event | Deterministic simulation + kill-the-leader test under load |
| P3 | Leadership transfer (planned handoff), resumable subscriptions + `Rewind`, `[ReadOnly]` stale reads, Log mode + diagnostics, `Durability = LocalLog` (then the default) | Rolling restart under load: zero lost or duplicated writes |
| P4 | Host-list changes (membership change, learners), zone-aware placement, G3 snapshots to an external store | Add/remove hosts under load |

**Deterministic simulation testing** (FoundationDB/TigerBeetle style). The Raft core, dedup and watermark logic are a pure state
machine over an injected clock and transport. One test drives thousands of seeded random schedules and replays any one exactly.
The schedules include crashes, restarts with memory loss, pauses longer than the lease, partitions, delay, reordering and
duplicated messages. Invariants checked at every step:
1. At most one leader per term; no reply published outside a valid lease or outside its invocation's start term.
2. Committed entries are never lost or changed while a majority keeps its data.
3. Each request id is applied at most once.
4. A watermark never covers an uncommitted request.
5. With the client alive, every input it sent is eventually applied exactly once.

The P2a simulation covers the Raft invariants (1 and 2: one leader per term, log matching, no lost commit, state machine safety,
lease). The P2b simulation adds publication safety (1) and invariants 3-5 over replicated grain state, dedup, watermark and client
replay; at most once there holds except for the dedup retention limit (8). The kill-the-leader test under load belongs to P2c.

Deferred from P2b to P2c (the P2b API and snapshot path are correct but not yet economic):
- **State serialization once per batch** (7). P2b's `Record` takes the new state bytes on every call, so the host serializes per
  call. P2c moves it to the batch: a staged-state callback, or `SetStagedState` per key before `Flush`.
- **Asynchronous snapshots** (6.2). P2b snapshots synchronously and in O(state) inside `Advance`. P2c triggers them by log bytes
  and serializes off the apply thread over immutable byte references.
  - *As implemented (P3):* `PartitionMachine.SnapshotOffload` receives a `SnapshotJob` captured by `PartitionState.Capture()`:
    O(keys + stored outcomes) reference copies, no byte copies, since state and outcome bytes are immutable memory from the log.
    `PartitionReplica` serializes it on the ThreadPool and posts it back to its executor. `CompleteSnapshot` compacts unless a leader
    snapshot replaced the state in between (generation), or the log no longer covers the index. One job is in flight at a time.
  - The offload is used only when the previous snapshot was at least `PartitionOptions.AsyncSnapshotMinBytes` (256 KB). For small
    states the hop out and back costs more than serializing, and capturing copies every outcome list; measured +5% on Durable_x100
    without the threshold. Below it the snapshot is written inline, as before.
  - Both paths pre-size the buffer to the previous snapshot + 1/8, so it neither doubles on every growth nor pins up to 2x in the log.
    `Capture().Write` and `WriteSnapshot` are checked byte for byte.

The networked implementation wraps the same state machine.

## 10. Decisions taken in this draft (my calls, open to change)

- Multi-Raft over fixed partitions, instead of the first draft's home-made grant protocol.
- Rendezvous hashing of partitions onto hosts, zone-aware.
- Callers are trusted backend processes over mTLS; players go through a gateway.
- Non-durable mutating operations return no value. Values come from `[Durable]` or `[ReadOnly]` operations.
- `Replication = State`, coalesced, as the default. `Log` is opt-in.
- Subscriptions don't hold the key's turn.
- Idle eviction keeps serialized state in the partition; only `[Deactivate]` or G3 removes it.
- Grain-to-grain calls carry derived request ids. External effects use idempotency keys or an outbox.
- The Raft core is written in-house as a pure state machine, rather than taken from a library, so it can be simulated
  deterministically and kept AOT-friendly. This is the biggest cost of the design.

## 11. Resolved questions (decisions delegated by the user)

The user delegated these technical decisions ("take the best technical decisions").

1. **Input/durable split: adopted.**
   - Non-durable mutations return no value; operations that return values are `[Durable]` or `[ReadOnly]`.
   - Why: it is the only option that never shows the client a result that a failover could change.
2. **Durability: memory-only in P2. `Durability = LocalLog` becomes the default once it ships (P3).**
   - Losing all economy data on a full restart is not acceptable for a game, so memory-only stays only for P2.
   - The fsync cost lands only on the commit latency of `[Durable]` calls, with group commit. Inputs reply before commit and are
     unaffected.
   - Raft hard state is persisted from P2 regardless (6.4).
   - Shipped in P3b (user, 2026-11-30): both fsync policies, per unit at compile time. `LocalLog` (default) writes at the barrier
     and schedules fsync every `LocalLogFlushMs` (100 ms, my recommendation, accepted); `LocalLogSync` fsyncs at the barrier. See 8 and 14.
3. **Raft core: written in-house.**
   - It is required for deterministic simulation, Native AOT and having no runtime dependency.
   - Scope is limited to the standard algorithm, implemented as a pure state machine with the paper's invariants as tests.
4. **Client id: carried on every keyed mutation of replicated units.**
   - The project rules forbid handshakes and connection prefaces.
   - It costs 8 bytes plus two varints (seq and ack delta), and only on those operations.
5. **Replica count: odd only (`1`, `3` or `5`), checked at compile time. No witness.**
   - YAGNI: two-host deployments use `Replicas = 1` or add a third host.
   - Section 6.10 is kept as a possible future extension and is out of scope.

## 12. Review findings and their fixes

| Finding (rev. 1) | Fix (rev. 2) |
|---|---|
| Host-pair grants authorized stale per-key ownership after healing | Ownership is per partition through Raft terms. Heartbeats are only coalesced transport (5) |
| Two candidates could both win with the same epoch | Raft votes: one per term per voter, bound to a candidate; PreVote (6.4) |
| Delayed grants and paused invocations could overlap the takeover | Lease measured from the leader's send time; lease checked at reply publication (6.1, 6.3) |
| "Longest tail" could pick a stale-epoch branch | Election restriction, truncation of conflicting suffixes, commit only current-term entries (6.4) |
| Restarted replicas forgot promises and data | Hard state persisted; a replica that lost its log rejoins as a learner that neither votes nor counts toward commit until caught up; limits counted in 8 |
| Highest sequence was not a safe dedup or durability frontier | Ordered application, contiguous frontiers, sparse acknowledgements (6.5) |
| Coalesced state lacked an atomic dedup cut | One entry carries state + every call record + results (6.1) |
| External effects were not exactly-once | Scope stated; derived ids for grain calls; idempotency key or outbox for external ones (6.5) |
| A new leader could confirm a different tentative result | Input operations return no value; `[Durable]` results are committed before reply; the watermark is a log fact (4, 6.6) |
| Handoff had no crash-safe completion point | Raft leadership transfer; a crash falls back to election + replay (6.8) |
| The witness could advance durability | The witness votes only; commit and watermark need both data replicas; stall documented (6.10) |

Second review (rev. 2) and fixes:

| Finding | Fix |
|---|---|
| An invocation that started before a lost-and-regained leadership could commit on stale reads | Invocations are fenced by start term; activations are discarded on losing leadership (6.1 step 7) |
| A restarted voter could vote twice in one term | Raft hard state (`currentTerm`, `votedFor`) is always persisted, fsynced only on change (6.4) |
| `TimeoutNow` could leave the old leader publishing lease reads | The leader relinquishes its lease and fences invocations before the transfer (6.8) |
| The lease formula ignored drift on both sides | Formula `(1 − d)/(1 + d)` (6.3) |
| Derived grain-call ids collided across parent keys | The calling grain is a client with id `(unit, key)` and replicated counters (6.5) |
| Follower-served reads left gaps in the contiguous sequence | Sequences only for mutations; reads and subscriptions use separate ids (6.5) |
| `(term, index)` could not identify individual events | Position `(term, index, ordinal)` (6.9) |
| A replacement `R = 2` leader cannot serve linearizable reads | Documented (6.10) |

P2a implementation rulings (rev. 4), from building and reviewing the Raft core:

| Finding | Ruling |
|---|---|
| Time-based CheckQuorum mistook coarse ticks and pauses for isolation | Round-based CheckQuorum, `K = max(2, ElectionTimeoutMin / HeartbeatInterval)` (6.3) |
| A learner's acks from before its restart could count toward commit | Incarnation fence: per-host persisted counter, echoed by the leader; learner exit at the leader's current-term commit (6.4, 8) |
| A stale-term reply echoed a round that a new leader of the same term could count | Stale-term replies carry no round or index; only post-election rounds count for the lease (6.3) |
| "Applied reaches commit" did not exclude a new leader before its no-op commits | `CanServeLeaseRead`: lease + current-term commit + applied >= commit (6.12) |
| Lease safety relied on unstated deployment assumptions | Caller contract: monotonic clock, identical `ElectionTimeoutMin`/`MaxDrift` per partition (6.3, 6.4) |

## 13. P2c mechanism (rev. 5, decided by the implementer; user delegated)

P2c is split: **P2c1** builds the multi-partition runtime and a client router in the grains runtime, proven in one process
over an in-memory transport; **P2c2** adds the developer surface, the generator partial, the generated `IRaft` transport over
TCP with mutual TLS and the end-to-end test over real sockets. Benchmarks against Orleans follow P2c.

- **No change to LSL framing or core.** For a replicated keyed operation the transport status is always `Success`; the grain
  status travels in the payload:
  - request body = `[clientId:8 LE][seq varint][ack delta varint (Seq - ClientAck >= 1)][key (key codec)][op id: 4 B LE][operation arguments]`;
    the op id is LSL's operation id (FNV-1a of the signature), so adding or renaming operations never makes an old client run
    another one; an unknown id answers `Failed`. Since grains format 1 the operation arguments leave the key out: it travels once,
    in front, and the generated client writes the request without it (`GrainsClientWriter.WriteRequestWriter`);
  - the grains format (`GrainTopology.FormatVersion`, 1) is part of the cluster fingerprint that every frame and call carries, so
    processes of different formats are different clusters (their frames are dropped, their calls rejected, never read with another
    layout; 0 bytes per message), and the host's genesis file records it: a host refuses a `StatePath` written by another format.
    No negotiation: a format change is a new cluster, and migrating its state is the application's job;
  - response body = `[grain status:1][watermark varint]` followed by, per status: `Ok` the result bytes, `Failed` the UTF-8
    error, `NotLeader` the leader's host index + 1 as a varint (0 = unknown), `Electing` `RetryAfterMs` as a varint then the
    leader hint as a varint (host index + 1, 0 = unknown; a new leader not yet ready names itself), `Pending` `RetryAfterMs`
    as a varint only, `Retry`/`Expired` nothing.
  - `[Durable]` is known per operation at compile time, so it is not on the wire.
  - `Failed` carries the handler exception's `Message` to every cluster client: grain exception messages must not hold secrets
    or internal details.
  - The only LSL changes are additive and were approved: an optional `chainPolicy` for Tcp clients with
    `Check = Chain/ChainOrPinned` (the cluster CA as the only trust root, no revocation or downloads) and a connect + handshake
    timeout (`connectTimeoutMs`, 10 s; disposing mid-connect closes the socket), with binary-compatibility overloads.
- **New status `Expired`:** a replayed `[Durable]` call whose stored result has expired (8). The client surfaces it as an error;
  it is never confused with an empty result.
- **Handler failure keeps its mutations,** as in Orleans: the live state object is the truth, the call is recorded `Failed` and
  the entry carries the resulting state. Replays return the same failure.
- **State is serialized once per key per flush:** handlers mutate a live activation; the replica serializes dirty activations
  when it flushes, through a source the machine calls (not per call).
- **One serial executor per partition replica** (a lock-free queue drained by one thread-pool work item at a time). Everything
  touching a partition's `RaftNode`/`PartitionMachine` runs there. Handlers run outside it; their completion is posted back.
  The per-key turn is a per-key FIFO inside the replica: one handler per key at a time, in admission order. An idle activation is
  dropped by the same executor, from a tick, only when the key has no turn and nothing staged or proposed but unapplied (8); its
  sweep is one more deadline of the replica (below), at most every `ActivationIdleMs / 4`.
- **Partitions are created lazily,** on the first client request or the first inbound Raft message from one of the partition's
  voters (messages from any other host are dropped and counted), and only on their replicas. Ticks are deadline-driven: each
  replica arms only its nearest deadline (a leader's next heartbeat, a follower's election deadline, the oldest parked call's
  `GapWaitMs`) in one host-wide priority queue, and one host timer (`TickIntervalMs`, default 10) wakes (flushes and ticks) the
  replicas whose deadline passed. Messages and calls wake a replica on their own. A deadline that moves later (a follower's
  election deadline after each heartbeat) is not re-armed: the armed one fires, the tick finds nothing due and arms the new one.
  Idle, 3 hosts with 1024 live partitions in one process went from ~220k to ~24k thread-pool work items/s (W1).
- **Host-side args ownership:** `PartitionReplica.InvokeAsync`/`GrainUnit.InvokeAsync` borrow `args` only until the returned
  task completes. The task can complete while the handler still runs (caller cancel, fence on a term change, replica fault or
  dispose), so the replica copies `args` once at admission when the call will run (`Execute` or `Parked`); admissions that
  only answer (`NotLeader`, `Electing`, `Pending`, `Retry`, a stored result) never copy. A caller cancel before admission copies
  before the returned task completes. Copying only on the early-completion paths would not help: the running handler already
  holds the borrowed memory.
- **Placement:** a stable 64-bit hash of the key's codec bytes (never `GetHashCode`); `partition = hash mod P`; replicas are the
  top `R` hosts by a mixed hash of `(unit, partition, host address)`, taking distinct zones first. Raft node id = host index + 1.
- **Hard state** `(term, votedFor)` per partition and the per-host incarnation counter go to one append-only file per host,
  group-committed (one fsync per host cycle) before that cycle's messages are sent. Tests use an in-memory store. A host takes
  one incarnation per run, at `Start`, shared by every replica first created in that run; any re-creation of a partition's
  replica (rebuild after a fault) takes a new one, so a fresh empty log never reuses the echo of the replica it replaces.
- **Coalescing:** messages to the same peer from every partition and unit are batched into one transport frame per host cycle:
  `[count varint]([unit varint][partition varint][message])*`. Appends and their responses come from a host-wide message pool:
  the pump returns sent ones once serialized, a replica returns received ones after its step, and the frame is written behind
  a reserved count prefix; the per-peer send queue copies each frame into a delivered array of the same length when it has one.
  A receiver copies a multi-entry message's data into one block (never a slice of the frame, which would pin it in the log).
- **Log repair:** a rejected Append answers the follower's last index that can match the leader (the largest index <= the
  rejected prev whose term is <= the leader's prev term, etcd's `findConflictByTerm`) with its term there; the leader probes from
  its own last index with a term <= that one. A deposed leader with a long suffix of another term catches up in one rejection,
  not one per entry. The hint never drops below the confirmed match, so a lower hint still means a lost log.
- **Leader-host loss:** when the transport sees the connection to a host drop, every follower whose leader is that host moves
  its election deadline to `max(end of stickiness, now) + rank x HeartbeatIntervalMs / 2` (`rank` = its order among the
  remaining voters), if earlier. Only *when* changes: stickiness, CheckQuorum and the lease (6.3) are untouched, a stale notice is
  undone by the next heartbeat, and PreVote stops a campaign against a live leader. Failover F: ~1.5 s -> ~1.1 s (W1).
- **Isolation:** an exception inside a replica's executor discards that replica and rebuilds it (new incarnation): with `Memory`
  from an empty log, as a learner; with `LocalLog` from what its host's log holds (written plus staged), as a voter. Other
  partitions are unaffected. Rebuild budget: at most 3 per partition per 10 s; past that the partition is
  dead on that host until the host restarts (calls answer `Electing(ElectionTimeoutMinMs)`, its messages are dropped and
  counted; the other replicas keep serving it).
- **Host fail-stop:** if the store's `CommitAsync`, `Load` or `NextIncarnation` fails, the host faults once and never retries:
  it stops sending and ticking, and pending and new calls answer `NotLeader(0)`. (At `Start` a failing `NextIncarnation` throws
  from `Start` instead.)
- **Snapshots** trigger when `(entries >= SnapshotEveryEntries || bytes >= SnapshotMinBytes) && bytes >= last snapshot size`
  (entries and bytes counted since the last snapshot), so their cost is amortized O(1) per logged byte. They are still synchronous
  (an open P3 item).
- **Client router:** the same placement function; a cached leader per partition. Per status:
  - `NotLeader(hint)`: switch to the hint; `NotLeader(0)`: the next replica in rank order.
  - `Electing(RetryAfterMs, hint)`: switch to the hint (if any) and wait `RetryAfterMs`. The values: a replica with no known
    leader answers `Electing(HeartbeatIntervalMs / 4, 0)` (an election can end at any moment; waiting `ElectionTimeoutMinMs`, or
    a whole heartbeat, added up to that much to a failover); a new leader not yet ready, and a re-elected leader's fence, answer
    `Electing(HeartbeatIntervalMs / 4, self)`; a dead or faulted replica answers `Electing(ElectionTimeoutMinMs, 0)`.
  - `Pending`: resend that seq only, after `RetryAfterMs`.
  - `Retry`: full replay of the key to the same target.
  - `Failed` surfaces as `GrainCallException` (UTF-8 message); `Expired` as `GrainResultExpiredException`.
  - An attempt timeout (`AttemptTimeoutMs`, swept by the router's timer: it fires between 1x and 1.25x) replays only its key,
    which avoids that host until its next answer; the cached leader and the other keys stay (it may be a slow handler).
  - A hung leader (a half-open host: it accepts and never answers, which TCP keepalive does not see) is checked with a follower:
    an attempt to the cached leader without an answer for `LeaderCheckMs` (250 ms; 0 disables it) is also sent, as is, to the
    next non-suspect follower (rotating), at most once per partition and `LeaderCheckMs`. If the follower still names that
    leader (Raft hears it: a slow handler) or answers `Retry`, nothing changes. If it names another host, is electing, or
    admits the request itself (only a leader answers `Ok`/`Failed`/`Expired`/`Pending`), the partition moves to that host (or
    to "leader unknown"), its keys replay there and the silent leader becomes suspect for `SuspectMs`, so the keys that probe
    the replicas while the partition elects do not go back to it. A failover after a hang therefore follows Raft's election
    (~1.5-2 s with the default Raft) instead of `AttemptTimeoutMs`. Reads do the same with their own request: after
    `LeaderCheckMs` the read also goes to another replica (a read has no effects); a bounded-staleness read takes any replica's
    `Ok`/`Failed`, a linearizable one applies the same verdict. Subscriptions are covered by the client's silence watch below.
  - Silence watch (`GrainsOptions.HostSilenceMs`, 1000 ms; 0 disables it), in `GrainsClient` for every router and placed call: per
    host it keeps the last request sent, the last answer (milliseconds, written only when they change) and the open
    subscriptions. A host with something pending (a request after its last answer, or a subscription) and nothing from it for
    `HostSilenceMs` gets the no-op probe (`Deliver` with no frames); if that is not answered within another `HostSilenceMs`, its
    connection is replaced by a new one and the old one is disposed, which fails everything pending on it, and the host is lost
    as after a connection loss (suspect, partitions moved, reconnection probing). Subscriptions reopen on another replica,
    replicated calls replay (exactly once), placed calls in flight fail with `IOException` (they may have run). An idle
    connection is never probed, and with traffic any answer counts as a sign of life.
  - A connection loss (a connector exception) marks that host's partitions for full replay, tries the next replica and makes
    the host **suspect** for `SuspectMs` (2000 ms, the default `ElectionTimeoutMaxMs`: followers stop naming a dead leader by
    the time their election timer fires, so a stale hint cannot outlive the window) or until it answers. A suspect host is not
    chosen, and a hint naming it counts as "leader unknown": an `Electing` one waits its `RetryAfterMs` as usual, and a
    `NotLeader` one holds the key like `Electing` with no leader, for `SuspectHintHoldMs` (50 ms, never past the end of the
    suspicion), instead of a replay per `RedirectBackoffMs`. A live leader whose connection dropped once is used again within
    `SuspectMs` + `RedirectBackoffMs`.
  - After a full round of the partition's replicas without progress it waits `RedirectBackoffMs` before the next attempt.
  It raises `Failover` when a partition's leader changes. A timer confirms keys whose unconfirmed entries have been idle for
  `DedupRetentionMs / 8`. At the same cadence, a key with nothing in flight, queued or buffered and idle that long drops its
  router state and its session channel shrinks to its last seq: the next call resumes the sequence (restarting at seq 1 could hit
  a stored outcome of the pair).

## 14. P3b mechanism: `Durability = LocalLog` (as implemented)

- **Surface:** `[Grain(Durability = GrainDurability.LocalLog | LocalLogSync | Memory)]` on the contract (LSLGR018 on the class);
  the generator emits it into the unit options. `LocalLog = 0` is the default. `GrainsOptions.LocalLogFlushMs` (100) is the
  host's fsync interval. A store that keeps no logs (`MemoryRaftStateStore`) makes every unit behave as `Memory`.
- **Journal:** `RaftLog` reports each change to an optional `IRaftLogJournal`: `Appended(fromIndex, entries)` (the suffix from
  the first changed index; nothing for an append that matches) and `Restored(snapshot)`. A replica of a `LocalLog` unit stages them
  into the host store; the pump's existing barrier commits the hard state and then the staged log records before any message
  leaves. `LocalLogSync` (or an installed snapshot) fsyncs in that commit; otherwise a timer fsyncs a dirty log every
  `LocalLogFlushMs`, subject to timer scheduling and disk latency.
- **Files:** next to the hard-state file, the directory `StatePath + ".log"` holds segments `wal-{n:D8}.log` (64 MB, rolled with an
  fsync of the full one) of frames `[len][crc payload][crc header][payload]`, one per commit, and snapshot files
  `snap-{unit}-{partition}-{index}.bin` (temp file, fsync, durable rename). Records: `Entries(unit, partition, from, entries)`,
  `Snapshot(unit, partition, index, term, length, crc)` and `InlineSnapshot(unit, partition, index, term, data)`, each with a `Reset`
  flag when it does not depend on anything earlier of its partition.
- **Head segment (2026-12-05):** created with its full size (`SetLength`) and opened twice: one handle writes, the other only fsyncs.
  On Windows a synchronous handle serializes its I/O, and a write that extends the file waits for the metadata flush: with one handle
  and a growing file, every interval fsync (20-130 ms on a laptop SSD under load) stopped the commit, and so every call on the host
  (p99.9 x100 2-5 ms, maxima 140-270 ms). A roll trims the unused tail and fsyncs before the next segment exists, so only the last
  segment can end in something that is not a frame; a clean close trims it too.
- **Snapshots:** a snapshot the log contains (a compaction, or a matching install) is not written: the segments already hold its
  entries. Only one that replaces the log is written in the commit, before the follower answers. Persisting every compaction cost
  2-3 fsyncs per `SnapshotEveryEntries` per replica inside the pump (`Durable_x100` +50%, 3.9 ms tails).
- **Compaction (copy-forward):** the store keeps a mirror of every partition's log. With more than 4 segments, every partition whose
  last `Reset` record is in the oldest segment is re-emitted into the head segment as a `Reset` snapshot record plus its live entries,
  with one fsync; then the oldest segment is deleted. A snapshot of up to 16 KB (and a quarter of a segment for all of them) goes
  inside the frame as `InlineSnapshot`; a larger one is written to its file first if it is newer than the one on disk. Superseded
  snapshot files are deleted after the fsync of the record that replaces them. Before 2026-12-05 every snapshot went to its file with
  its own fsync, inside the commit: 91 active partitions = 260 ms with the host confirming nothing, once per ~4 rolls.
- **Open:** segments in order; a frame that fails its checks ends the replay. A failed frame followed by a valid one, or in a
  segment other than the last, is corruption and fails the open; otherwise the torn tail (or the preallocated zeros, checked without
  scanning for frames) is truncated. Records before a
  partition's first `Reset` are skipped (a partition with skipped records and no `Reset` fails the open), a snapshot file that is
  missing or does not match its record fails the open, and unreferenced snapshot files are deleted.
- **Replicas:** a replica starts, and is rebuilt after a fault, from a copy of what its host's log holds (written plus staged), so
  a rebuild equals a restart. Only a **trusted** log is handed over: every record carries its partition's trust bit, set when the
  partition starts fresh (term 0: it never acknowledged anything) or when a learner leaves `Recovering` (staged before its first
  counting reply). Without a trusted log and with a persisted term (upgrade from `Memory`, a lost WAL directory, a learner that
  crashed before catching up, a unit switched to `Memory` and back) the replica empties its log on disk and rejoins as a learner. A
  `Memory` unit on a store that keeps logs marks its old log untrusted. A trusted log is authoritative even when empty: the node
  is not `Recovering`. At `Start` the host creates the replicas of every partition found on disk, so a whole-cluster restart elects
  leaders without waiting for a call.
- **Segment bound:** the segment limit (4) adapts to live data: if freeing the oldest segment does not lower the count (live data
  larger than the limit), the limit doubles instead of copying forward in a loop, and halves back once the count is a quarter of it.
- **Leadership transfer to a restarted voter:** a follower that knows no leader takes a `TimeoutNow` of its own term (only that
  term's leader sends one). A voter restarted with its log gets the `TimeoutNow` before any `Append` of its new incarnation.
- **Leader fsync in parallel (`LocalLogSync`, Raft 10.2.1):** the pump writes the staged log, sends the leader's `Append` and
  `Snapshot` messages, then fsyncs, and only then sends responses and votes. The leader counts itself toward the majority only up to
  what the store confirms durable (`RaftNode.LogDurable(index, term)`, after each fsync; a notice for an entry since replaced is
  ignored). On becoming leader everything it held as a candidate is durable already (its votes left after that fsync). The
  simulations check that every commit is on disk at a majority, with seeds whose fsync completes after a delay and whose crashes
  lose what was not synced; without the leader's rule they fail in all four simulations.
  Measured (median of 3): `LocalLogSync` `Durable_x100` 11.1 -> 8.25 ms (-26%), `Durable` 2.70 -> 2.46 ms (-9%). The single call
  stays near two fsyncs because the bench runs the 3 hosts on one SSD, where a Windows fsync flushes the whole device cache and
  concurrent ones serialize; with a disk per host they overlap. `LocalLog` and `Memory`: within noise, same bytes.
- **Measured** (probe 15, 3 interleaved rounds, LocalLog vs Memory): `Durable` +13% (+15 us: one write on the leader and one on
  the follower before their messages), `Durable_x100` +18% (max 1.4 ms), `Input_x100` equal, bytes per call equal. `LocalLogSync`:
  `Durable` 2.5 ms, `Durable_x100` 11 ms. Handoff (17.6 ms) and crash failover (1.07 s) unchanged. Memory vs the base before P3b:
  within noise, equal bytes.
