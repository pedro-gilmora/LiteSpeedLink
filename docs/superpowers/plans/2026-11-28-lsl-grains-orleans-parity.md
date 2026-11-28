# LSL Grains: Orleans-parity mode (G2 + G3) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development, lean mode: one implementer per task
> that self-reviews, one review per task, one fix round, one final review.

**Goal:** An LSL mode that works like Orleans, so LSL can be compared with Orleans under identical conditions and shown to
match or beat it.
- One activation per key across a cluster of hosts, with no replication (`Replicas = 1`).
- Grain state is persisted by the grain to an external store, the way Orleans does with `IPersistentState<T>` and
  `WriteStateAsync`.
- After a host crash, the grain reactivates on another host and reloads its state from the store.

The replicated mode (`Replicas = 3`, P2) stays as it is and is the "beyond Orleans" option.

**User decision (2026-11-28):** "keep our work but also make it match exact Orleans conditions so we can reflect same and better";
"we match AND beat it".

**Acceptance criterion:** in every scenario A–E, LSL matches Orleans's behaviour and beats it on latency (single call and
100 concurrent), on allocated bytes per call, and on failover time with Orleans at default settings. Any row that loses is
the subject of the next optimization pass. In scenario F, LSL replicated must beat Orleans with an external store on latency
and failover, at an equal or stronger guarantee.

## Orleans behaviour to match (Orleans 10.x)

- **Placement:**
  - The grain directory gives one activation per grain id.
  - Membership detects dead silos (by default: probe timeout 5 s × 3 missed probes, 2 votes). After that the grain reactivates
    elsewhere.
  - During membership changes duplicate activations can happen briefly. Storage ETags stop both from committing state.
- **State:**
  - `[PersistentState("name", "provider")] IPersistentState<T>` gives `State`, `Etag`, `RecordExists`, `ReadStateAsync`,
    `WriteStateAsync` and `ClearStateAsync`.
  - State is read on activation.
  - A write with a stale ETag throws `InconsistentStateException`, and the grain is deactivated.
- **Calls:**
  - At-most-once by default; a client retry can execute a call twice.
  - One call at a time per activation (non-reentrant).
- **Transport:** client → gateway silo → owner silo (it may forward). TLS is optional (`UseTls`).

## LSL design (implementer's calls, user delegated)

- **Surface:**
  - The grain implements `IPersistentGrain<TState>` with `IPersistentState<TState> State { get; set; }`.
  - The contract keeps `[Grain]` with `Replicas = 1`.
  - Mark a persistent unit with `[Grain(Storage = "name")]`; the name selects an `IGrainStorage` registered on the host by name.
  - No reflection: state codecs are generated with MemoryPack, as in P2c2.
- **`IPersistentState<TState>`:** `TState State`, `string? Etag`, `bool RecordExists`, `ValueTask ReadStateAsync()`,
  `ValueTask WriteStateAsync()`, `ValueTask ClearStateAsync()`.
- **`IGrainStorage`:** `ReadAsync(unit, keyBytes)`, `WriteAsync(unit, keyBytes, bytes, etag)` and `ClearAsync(unit, keyBytes, etag)`.
  - Read returns `(bytes, etag)`; write and clear return the new etag.
  - A stale etag throws `GrainStateConflictException`.
  - Implementations:
    - `MemoryGrainStorage` in the Grains package;
    - `SourceCrafter.LiteSpeedLink.Grains.Storage.Redis` with StackExchange.Redis: a hash per grain, compare-and-set by Lua script;
    - `SourceCrafter.LiteSpeedLink.Grains.Storage.Postgres` with Npgsql: one table, `UPDATE ... WHERE etag = @etag`, insert on
      first write.
- **Activation:**
  - The P1 `GrainTable` creates the instance, sets `State` (a key-bound `PersistentState`) and awaits `ReadStateAsync` before
    the first call, under the key's turn.
  - On `GrainStateConflictException` the activation is evicted, and the failing call surfaces the exception, as in Orleans.
- **Multi-host placement (G2):**
  - The same JSON topology as P2c2.
  - The owner of a key is the rank-0 host of `Placement.Replicas(topology, unit, partition, 1)`.
  - The client routes each call to the owner.
  - On a connection failure, the client marks the owner suspect for `SuspectMs` and sends to the next ranked host, which
    activates the grain and reads its state from the store.
  - Hosts accept any key that reaches them, as Orleans silos accept forwarded calls; ETags protect the state.
  - No Raft, no dedup, no replay: plain at-most-once, like Orleans.
  - The transport reuses the P2c2 grains network: `IGrainsPeer.Invoke` over mTLS, or the same stack without TLS when TLS is off.
- **Configuration:**
  - The `Grains` JSON section as in P2c2.
  - Storage connection strings come from the user's JSON through `[JsonSetting]`.
- **Not in scope:** activation migration, membership protocol, reminders, streams.

## Benchmark matrix (identical conditions: same machine, process, BDN job, binary serializers, payload, key distribution)

| Scenario | LSL | Orleans |
|---|---|---|
| A. 1 host, no TLS | `Replicas = 1`, memory state | 1 silo |
| B. 1 host, mTLS | same + mTLS | 1 silo + `UseTls` (mutual) |
| C. 3 hosts, no TLS | `Replicas = 1` across 3 hosts (G2) | 3 silos, client via a gateway |
| D. 3 hosts, mTLS | C + mTLS | 3 silos + mTLS |
| E. Persistent state | C/D + `WriteStateAsync` to Redis and to Postgres | C/D + `WriteStateAsync` to Redis and to Postgres (official providers) |
| F. Beyond Orleans | `Replicas = 3` + `[Durable]` (no external store) | E (the closest Orleans guarantee) |

**Rows per scenario:**
- Input call that mutates in-memory state.
- State mutation plus `WriteStateAsync` (E) or `[Durable]` (F).
- 1 call, and 100 concurrent calls over distinct keys.
- Failover: abrupt process kill of the key's host, then the time until the next successful call. Orleans is measured with
  default and with tuned membership settings.

**Stores:** Docker containers `lsl-bench-redis` (redis:7, AOF everysec) and `lsl-bench-postgres` (postgres:17, user/password
bench, db `orleans`). Each store is a single node: state the caveat.

---

### Task 1: Persistent state and storage providers

- Files:
  - Grains: `Persistence/IPersistentState.cs`, `IGrainStorage.cs`, `PersistentState.cs`, `MemoryGrainStorage.cs`,
    `GrainStateConflictException.cs`, and `GrainTable` activation hooks.
  - The two storage packages.
  - Generator: `[Grain(Storage)]`, `IPersistentGrain<T>` detection, generated state codec, `GrainTable` wiring, diagnostics
    (Storage on a replicated unit; a missing `IPersistentGrain`).
- Tests:
  - etag conflicts and reactivation with state reloaded, for every store; Redis and Postgres run against the containers and are
    skipped when unreachable;
  - generator diagnostics;
  - P1 end to end with persistent state.
- Commit: `[Grains] Persistent state with Memory, Redis and Postgres storage (Orleans parity)`.

### Task 2: Multi-host placement for Replicas = 1 (G2)

- Files:
  - a router for non-replicated units (owner by rank, suspect window, next ranked host);
  - host invoke over the P2c2 network for P1 units;
  - generated client routing for keyed `Replicas = 1` units when a `GrainsClient` is configured. Without one, the P1 path stays
    byte for byte.
- Tests:
  - 3 hosts with keys spread across them;
  - kill the owner: the next host activates the grain and reads the persisted state;
  - a duplicate activation is caught by the etag;
  - golden output unchanged without a `GrainsClient`.
- Commit: `[Grains] Multi-host placement for single-activation grains (Orleans parity)`.

### Task 3: Parity benchmarks A–F and failover

- Orleans:
  - 1-silo and 3-silo clusters, with and without `UseTls`;
  - Redis (`Microsoft.Orleans.Persistence.Redis`) and ADO.NET Postgres (`Microsoft.Orleans.Persistence.AdoNet` + Npgsql, with
    Orleans' own SQL scripts) storage.
- LSL: the matching configurations.
- Measure scenarios A–F and failover.
- `PLAN.md`: one table with the same conditions per row, plus caveats.
- Commit: `[Grains] Orleans parity benchmarks A-F`.

After Task 3, optimization passes iterate against this matrix; each change is measured and kept only if it helps.
