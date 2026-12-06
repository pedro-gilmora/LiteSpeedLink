# LSL Grains P3d: resumable streams with `Rewind` Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A replicated grain publishes events from its handlers. A client subscribes to one key's events with
`IAsyncEnumerable<GrainEvent<TEvent>>`. Writes to the key are never blocked, the subscription survives failover, and the client
receives `Rewind` when it saw tentative events that the new leader never had.

**Architecture:**
- Events ride in the same log entry as the key's state, so they commit or are lost together with it.
- The leader pushes them to subscribers when the entry is proposed (tentative), or when it is applied (`[Durable]` stream,
  committed only).
- Every replica keeps a bounded per-key window of committed events in the replicated state, so a new leader can resume a
  subscriber from its last position.

**Tech Stack:** C# 15 / .NET 11, Roslyn generator partial (`SourceCrafter.LiteSpeedLink.Partial.Grains`), MemoryPack, xUnit +
FluentAssertions, deterministic simulation, `NetworkTest`, `LiteSpeedLink.Benchmarks.Orleans`.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` §6.9, §4, §8, §9 (P3).

## User decisions (2026-12-02)

- Streams come before Log mode and diagnostics.
- The stream element is `GrainEvent<TEvent>` with `Position`, `Value` and `IsRewind`.
- `abstract class Grain<TState>`, with a `State` property, replaces `IGrainState<TState>` for replicated units.
- `abstract class Grain<TState, TEvent> : Grain<TState>` adds `protected void Publish(TEvent e)`.
- One event type per grain; use a union for several kinds of event.
- A grain is a `sealed class`, never a struct. The host resolves one instance per call and the state lives outside it, so a struct
  would only be boxed.

## Decisions (mine; user delegated "performance, memory and cybersecurity")

**Position**
- `GrainPosition(long Term, long Index, int Ordinal)`: the Raft entry's term and index, and the event's number within that
  entry (across every call batched into it).
- Every element also carries `Committed`, the leader's commit index when it was sent. The client keeps the highest value it saw.

**Resume**
- The client resubscribes with `(last position, committed seen)`, and the new leader handles it in one of three ways:
  - **Its log has `(Term, Index)`:** by Log Matching, the subscriber's history is a prefix of this log, so the leader continues after
    `Ordinal`.
  - **Otherwise:** everything up to `committed seen` is committed, so by Leader Completeness it is in this log identically. The leader
    sends `Rewind(to = the last event position with Index <= committed seen)`, then replays every event after it. Some replayed
    events may equal ones the subscriber discarded. That is rollback-netcode semantics: discard after the position, then reapply.
  - **The window no longer covers the resume point:** the stream ends with `GrainStreamLostException`. The client reads state and
    subscribes again from now. It never sees a silent gap.

**Committed-only streams**
- `[Durable]` on the stream operation means committed only: events are pushed at apply, one commit later, and are never rewound.
- I reuse `[Durable]` rather than add an attribute, because it already means "committed before you see it".

**The stream method body never runs**
- The generated host serves the subscription from the window.
- The grain still implements the interface member, and the base class gives it a one-liner:
  `=> Subscription()`, where `protected static IAsyncEnumerable<GrainEvent<TEvent>> Subscription()` throws
  `NotSupportedException`.

**Publish**
- `Publish` adds the event to a `List<TEvent>` that the generated code assigns before the handler and clears in `finally`. A publish
  after the handler returns throws `InvalidOperationException`.
- The generated code serializes the list after the handler, with the codec chosen at compile time. There's no generic MemoryPack
  call at runtime, so no IL3050.
- If the handler throws, its events are kept, consistent with state: its mutations are kept too (spec §6.1).

**Wire cost**
- `KeyEntry` format tag 1 stays byte-for-byte the same when there are no events. Tag 2 adds `[count][len][bytes]...`, so units
  without events pay 0 bytes.
- Snapshot format 3 adds the windows. Its reader still accepts format 2 (LocalLog stores from P3b).

**Window**
- `PartitionOptions.EventWindow` (256) events per key, counted in events, not bytes.
- Event bytes are `Keep`-referenced from the entry, like state.
- The window is replicated deterministically, because it is applied in log order.

**Backpressure**
- Each subscription has a bounded channel of `PartitionOptions.SubscriberBuffer` (1024) items.
- When it overflows, the stream ends with `Overflow`, and the client resumes from its last position, within the window.
- A slow subscriber never blocks the partition.

**Security**
- A subscription is an operation of the host's compiled table, and only stream operations are accepted.
- The body is parsed with the same bounds as calls.
- Unknown flag bits and malformed positions are rejected. A position ahead of this leader's log is allowed: the old leader may have
  emitted several tentative events that this leader never received, requiring Rewind rather than rejection.
- `GrainsOptions.MaxSubscriptions` (10,000 per host) caps live subscriptions. Over the cap the host replies `Failed`, so a client
  cannot exhaust memory.
- Subscriptions are served only on the leader. A follower answers `NotLeader(hint)`.

**Leadership loss**
- Every subscription of the partition ends with `NotLeader(hint)`, and the client resubscribes to the hint.

## C# 15 unions: where they pay off (review requested by the user)

C# 15 (`net11.0` default) has `union` declarations and `closed` hierarchies.
- A generated `union` is a struct holding one `object?`: it boxes value-type cases, and case classes are allocated as usual.
- `closed` is compile-time only: exhaustiveness checking, with no runtime cost.

| Where | Use | Why |
|---|---|---|
| User event types (`TEvent`) | **Yes**: `union RoomEvent(Said, Left)`, or `closed partial record RoomEvent` with `[MemoryPackUnion]` | Exhaustive `switch` on the client. The tag is 1 byte, as with `[MemoryPackUnion]`. Task 2 adds the codec, since MemoryPack does not know C# unions. |
| Operation args and results of any LSL contract | Later | Needs the same codec in LSL's raw path (`ServiceHandlers.Raw.cs`). It is out of grains scope. |
| `GrainEvent<T>` itself (event vs rewind) | **No** | As a union, every element would allocate a case object. A struct with `IsRewind` allocates nothing. |
| Internal types (`RaftMessage`, `GrainReply`, `IExecutorWork`, `CallStatus`) | **No** | An enum plus a struct or class is cheaper than `object?` plus type tests. `closed` would only add exhaustiveness to `IExecutorWork` (it would have to become an abstract class), for no measurable gain. |

Advice for users: give a union **reference-type** cases (records). A value-type case boxes on every publish. Task 2's generator
reports LSLGR032 as info when it sees one.

## Global Constraints

- Every change is measured A/B against the previous commit: no more than +3% time, and no added bytes per call, on the existing
  `Lsl_*` rows.
- Everything known at compile time is decided by the generator: whether the operation is a stream, whether it is committed only,
  and the event codec. No runtime branching or reflection; Native AOT clean (AotSmoke).
- No `InternalsVisibleTo`. Infrastructure the generated code needs is `public` plus `[EditorBrowsable(Never)]`.
- Grains tests: Docker up for the store tests. Simulations: `RAFT_SIM_SEEDS=3000`.

## Review Focus

1. **A resume point that has left the window** (a long disconnect): `GrainStreamLostException`, never a silent gap.
   Owned by Task 4, test `ResumeOutsideTheWindowIsLost`.
2. **Publish, then throw:** the events are kept with the mutations. Owned by Task 3, test `EventsOfAFailedHandlerAreKept`.
3. **Publish from a task that outlives the handler:** throws, and nothing leaks outside the log. Owned by Task 1, test
   `PublishOutsideACallThrows`.
4. **A slow subscriber:** its stream ends with Overflow and resumes without loss, while writes keep their latency. Owned by Task 4,
   test `SlowSubscriberOverflowsAndResumes`.
5. **A hostile subscribe body** (a non-stream op, unknown flags, a huge index, more than the subscription cap): `Failed`, without
   allocating by attacker-controlled sizes. Owned by Task 5, test `SubscribeRejectsHostileBodies`.

---

### Task 1: `Grain<TState>` and `Grain<TState, TEvent>` base classes

**Files:**
- Modify:
  - `SourceCrafter.LiteSpeedLink.Grains/GrainAttributes.cs`: replace `IGrainState<TState>` with the classes;
  - `SourceCrafter.LiteSpeedLink.Partial.Grains/GrainModel.cs`: LSLGR011 now means "must derive from `Grain<TState>`";
  - `GrainsHostWriter.cs`: the `Unit` handler body;
  - `AnalyzerReleases.Unshipped.md`.
- Modify every replicated grain in tests, samples and the bench (`: IGrainState<X>` becomes `: Grain<X>`, and the `State`
  property is removed).
- Test: `LiteSpeedLink.Grains.Tests/Generator/*` (the existing generator tests) and `GrainBaseTest.cs` (new).

**Interfaces:**
- Produces:
  - `public abstract class Grain<TState> { public TState State { get; set; } = default!; }`;
  - `public abstract class Grain<TState, TEvent> : Grain<TState>`, with:
    - `protected void Publish(TEvent e)`;
    - `protected static IAsyncEnumerable<GrainEvent<TEvent>> Subscription()`;
    - `[EditorBrowsable(Never)] public List<TEvent>? PublishedEvents { get; set; }`.

- [ ] Step 1: Test `PublishOutsideACallThrows`. With `PublishedEvents = null`, `Publish` throws `InvalidOperationException`. With
  a list assigned, it appends in order.
- [ ] Step 2: Run it and expect a compile failure.
- [ ] Step 3: Implement the classes.
  - The generated handler writes `__grain.State = __call.State;` and reads it back in `finally`, with no interface cast.
  - Units that derive from `Grain<,>` also assign a reused `List<TEvent>` (cleared in `finally`) and set `PublishedEvents = null`.
- [ ] Step 4: Migrate the grains, then build the solution and run the generator tests and the full grains suite. Expect all green.
- [ ] Step 5: Probe A/B on the `Lsl_*` rows. Expect equal or better: there's no interface cast anymore.
- [ ] Step 6: Commit `[Grains] P3d.1: Grain<TState> base class replaces IGrainState<TState>`.

### Task 2: Event codec, including C# unions

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Partial.Grains/GrainsCode.cs` (`Wire.KindOf`, `Write`, `Read`, and a new `Wire.EventCodec`).
- Modify: `GrainModel.cs` (LSLGR032 info for a union case that is a value type).
- Test: the generator tests, and `Network/EventCodecTest.cs` (compiles a sample union and a `closed` `[MemoryPackUnion]` record).

**Interfaces:**
- Produces a generated `private readonly struct <Unit>_Event : IStateCodec<TEvent>`, the same shape as `StateCodec`.
  - A type with `[System.Runtime.CompilerServices.Union]` is written as `[case index byte][case via Write]`. The case index is the
    order of the union's single-parameter public constructors in declaration order.
  - An abstract or `closed` `[MemoryPackUnion]` type goes through `WriteValue`/`ReadValue`. Before relying on that, check that
    `WritePackable` does not compile for abstract types; if it does, keep `Packable`.

- [ ] Step 1: Test `UnionEventRoundTrips`: `union E(A, B)` round-trips both cases, and an unknown case index throws
  `InvalidDataException`. Test `ClosedRecordEventRoundTrips`.
- [ ] Step 2: Run the tests and expect them to fail.
- [ ] Step 3: Implement. Detect a union by the attribute's full name, which works with any Roslyn version.
- [ ] Step 4: Run the tests and expect them to pass.
- [ ] Step 5: Commit `[Grains] P3d.2: event codec for C# unions and MemoryPack unions`.

### Task 3: Events in the log entry and the replicated window

**Files:**
- Modify:
  - `Replication/KeyEntry.cs`: `KeyEntry.Events`, format tag 2;
  - `Replication/PartitionState.cs`: windows, `Apply(in entry, long term, long index)`, snapshot format 3;
  - `Replication/PartitionOptions.cs`: `EventWindow`, `SubscriberBuffer`;
  - `Replication/PartitionMachine.cs`: pass term and index to `Apply`; recording a call carries its events.
- Test: `Replication/KeyEntryTest.cs`, `PartitionStateTest.cs`, `PartitionMachineTest.cs`.

**Interfaces:**
- Produces:
  - `KeyEntry<TKey>.Events : ReadOnlyMemory<ReadOnlyMemory<byte>>`;
  - `PartitionState.TryGetEvents(TKey key, GrainPosition after, List<StreamEvent> into) : EventsFrom`, where
    `EventsFrom` is `{ Found, Rewound(GrainPosition to), Lost }`;
  - `readonly record struct StreamEvent(GrainPosition Position, ReadOnlyMemory<byte> Data)`;
  - `GrainPosition` (in `SourceCrafter.LiteSpeedLink.Grains`, public).

- [ ] Step 1: Tests:
  - `EntryWithoutEventsIsByteIdenticalToFormat1`: the exact bytes before and after;
  - `EventsRoundTripAndKeepOrdinals`;
  - `WindowKeepsTheLastEventWindowEventsPerKey`;
  - `SnapshotFormat3CarriesWindowsAndFormat2StillReads`;
  - `EventsOfAFailedHandlerAreKept`, at machine level, a record with `Failed` plus events.
- [ ] Step 2: Run the tests and expect them to fail.
- [ ] Step 3: Implement. Add `Capture()` and `PartitionSnapshotView` support for windows; the byte-equality test with
  `WriteSnapshot` stays.
- [ ] Step 4: Run the partition tests, then the grain simulations at 3000 seeds. Expect them green.
- [ ] Step 5: Probe A/B and expect the same bytes on every existing row. Commit
  `[Grains] P3d.3: events in the log entry and a replicated per-key window`.

### Task 4: Leader-side subscriptions in the replica

**Files:**
- Modify:
  - `Cluster/GrainCall.cs`: the call's serialized events;
  - `Cluster/PartitionReplica.cs`: registry, `SubscribeAsync`, tentative push at propose, committed push at apply, ending on
    leadership loss;
  - `Replication/PartitionMachine.cs`: a hook that fires with each proposed entry's term and index.
- Test: `Cluster/PartitionReplicaTest.cs`.

**Interfaces:**
- Produces:
  - `PartitionReplica.Subscribe(TKey key, GrainPosition? after, long committedSeen, bool committedOnly) : SubscribeResult`, with
    `{ Status, LeaderHint, ChannelReader<StreamItem>? Items }`;
  - `readonly record struct StreamItem(StreamItemKind Kind, GrainPosition Position, long Committed, ReadOnlyMemory<byte> Data)`,
    where `Kind` is `Event`, `Rewind`, `NotLeader`, `Lost` or `Overflow`.

- [ ] Step 1: Tests:
  - `SubscriberSeesTentativeEventsInOrder`;
  - `CommittedOnlySubscriberSeesEventsAfterCommit`;
  - `ResumeAfterFailoverRewindsUncommittedEvents`: cut the leader after a tentative publish, then resume on the new leader, and
    expect `Rewind` then the committed events;
  - `ResumeOutsideTheWindowIsLost`;
  - `SlowSubscriberOverflowsAndResumes`;
  - `LeadershipLossEndsSubscriptionsWithHint`.
- [ ] Step 2: Run the tests and expect them to fail.
- [ ] Step 3: Implement. Subscriber lists are touched only on the executor. A push is `TryWrite`; when it fails, the item is
  `Overflow` and the channel completes. With no subscribers on the key, the path costs one dictionary lookup per entry, and it is
  skipped entirely for units without events (a compile-time flag on the unit).
- [ ] Step 4: Run the tests, then the full suite. Expect green.
- [ ] Step 5: Commit `[Grains] P3d.4: leader subscriptions with resume, Rewind and overflow`.

### Task 5: Wire and network

**Files:**
- Modify:
  - `SourceCrafter.LiteSpeedLink.Grains.Network/IGrainsPeer.cs`: `IAsyncEnumerable<byte[]> Subscribe(long epoch, int unit, byte[] body)`,
    `IPeerSink.OnSubscribe`;
  - `GrainsNode.cs`: `GrainOperation(Stream, CommittedOnly)`, dispatch, subscription cap;
  - `Cluster/GrainWire.cs`: the subscribe body and item codecs;
  - `GrainsOptions.cs`: `MaxSubscriptions`.
- Test: `Cluster/WireTest.cs`, `Network/NetworkTest.cs`.

**Interfaces:**
- The body is `[key][op i32 LE][flags][optional after][optional start][committed seen]`, where bit 0 selects an event position and
  bit 1 an initial frontier. The first stream frame is a `GrainReply` admission response with the initial frontier, then successful
  subscriptions yield items.
- An item is `[kind][term][index][ordinal][committed][payload if Event]`, with the status hint in `index` for `NotLeader`.

- [ ] Step 1: Tests:
  - `SubscribeBodyRoundTripsAndRejectsUnknownFlags`;
  - `SubscribeRejectsHostileBodies`: a non-stream op, a write op, malformed cursor fields, and the cap reached. A cursor beyond
    `LastIndex + 1` is valid and must allow `Rewind` after an old leader emitted a longer tentative suffix;
  - `NetworkSubscriptionSurvivesLeaderLoss`: three hosts, a room grain publishing under load, kill the leader. Expect the
    subscriber's final event list, after applying each `Rewind`, to equal the events of the committed log for that key.
- [ ] Step 2: Run the tests and expect them to fail.
- [ ] Step 3: Implement.
- [ ] Step 4: Run the tests and expect them to pass. Commit `[Grains] P3d.5: subscriptions over IGrainsPeer`.

### Task 6: Router, generated client and host, simulation invariant

**Files:**
- Modify:
  - `Cluster/IGrainConnector.cs` (`SubscribeAsync`);
  - `Cluster/GrainRouter.cs` (`SubscribeAsync`: the resubscribe loop, NotLeader hint, connection loss, Overflow);
  - `GrainsClientWriter.cs` and `GrainsHostWriter.cs` (stream operations);
  - `GrainModel.cs` (LSLGR010 is narrowed to streams that don't use `GrainEvent<TEvent>` of the grain's `TEvent`; LSLGR031 is a
    stream operation with parameters other than the key and a token);
  - `Replication/Simulation/GrainSimulation.cs` (subscribers per key and the invariant).
- Test: `GrainRouterTest.cs`, the generator tests, `GrainSimulationTest.cs`, and a sample `RoomGrain` in `NetworkTest`.

**Interfaces:**
- `GrainRouter.SubscribeAsync(TKey key, int op, GrainPosition? after, CancellationToken token) : IAsyncEnumerable<StreamItem>`.
  It surfaces only `Event` and `Rewind`, and throws `GrainStreamLostException` on `Lost`.
- The generated client method returns `IAsyncEnumerable<GrainEvent<TEvent>>`.
- `GrainEvent<TEvent>` is `readonly record struct (GrainPosition Position, TEvent Value, bool IsRewind)`, in `Grains`, public.

- [ ] Step 1: Tests:
  - `RouterResubscribesToHintWithLastPosition`;
  - `RouterSurfacesRewindThenEvents`;
  - generator tests for LSLGR010, LSLGR031 and the emitted client;
  - simulation invariant: every subscriber's view equals the committed events of its key, and committed-only subscribers never
    receive `Rewind`.
- [ ] Step 2: Run the tests and expect them to fail.
- [ ] Step 3: Implement.
- [ ] Step 4: Run the 3000-seed simulations (Raft and grain), the full suite, the Linux checks and the AOT smoke test (with a stream
  operation added to AotSmoke). Expect green.
- [ ] Step 5: Bench. Add `Lsl_Publish` (input plus one event to one subscriber, latency to delivery) and an Orleans streams
  counterpart if the parity project has one. The existing rows should be within 3% with the same bytes.
- [ ] Step 6: Docs: spec §6.9 "As implemented", §4 surface, §8 limits (window, overflow, Lost); PLAN; update the union table if
  measurements change it. Commit `[Grains] P3d.6: generated subscriptions, router resume, simulation invariant`.
