# Performance, Security and Memory Round Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close the five confirmed security findings, bound the ten memory-growth paths, and land the performance items that
measure as a gain, all on `feature/grains`, without regressing any benchmark row.

**Architecture:**
- Each fix lives in the layer that owns the resource:
  - framing bounds in Core (`FrameWriter`) and in Server (`DistributedServerCache`, `ResponseChannel`);
  - per-connection budgets in Server (`ServePipeAsync`, QUIC);
  - entry and key bounds in Grains (`PartitionMachine`, `GrainsNode`);
  - growth caps where each collection lives.
- Every limit is a compile-time constant or an option in an existing options class. Nothing is negotiated at runtime.
- Performance items ship only behind an interleaved A/B with no regression.

**Tech Stack:** C# / .NET 11, xUnit 2.8 + FluentAssertions, BenchmarkDotNet (`LiteSpeedLink.Benchmarks`),
`LiteSpeedLink.Benchmarks.Orleans --probe` driven by `ab.ps1`, the Raft and grain deterministic simulations, and
`LiteSpeedLink.Grains.Chaos\chaos.ps1` (Docker under WSL).

**Spec:**
- The "Findings" section below: an agent audit from 2026-12-08/09. A separate false-positive pass confirmed each security
  finding at ≥ 8/10.
- The POC at `test/POC/L2CachePoc`. Its results are below.

## User decisions (2026-12-09)

- Security: fix all five findings. Phases A, B, C and D are all in scope. Fix SharedMemory too.
- "if it affects memory and performance let me know, don't do nothing": a change whose A/B regresses is not merged. Report it to
  the user with the numbers.
- Everything stays on `feature/grains`: no LSL `dev`, no publish. A SharedMemory branch push needs explicit approval.
- L2: option 1 in the library, plus the opt-in `SignedDistributedCache` decorator (Task 1b runs). The user chose this on
  2026-12-09.
- Execution: subagent-driven. claude-haiku-5.5 implements and claude-opus-5.5 reviews; Tasks 3, 4 and 20 also use an opus
  implementer.

## Findings (spec)

| # | Severity | File | Lines | Vulnerability | Confidence |
|---|----------|------|-------|---------------|------------|
| S1 | 🟠 HIGH | `SourceCrafter.LiteSpeedLink.Grains/Replication/PartitionMachine.cs` | 420-448 | A client-certificate holder can grow a key's Raft entry past any peer frame, which stalls the partition: `RaftLog.Slice` always sends one entry, and `PeerSendQueue` drops frames over `MaxFrameBytes`. No key cap in `UnitEndpoint`. | 8/10 |
| S2 | 🟡 MEDIUM | `SourceCrafter.LiteSpeedLink.Server/Server.Quic.cs` | 74, 186-192, 255-275 | QUIC budgets are per stream, not per connection: 256 streams, each with its own `ByteBudget` and slots. Dedicated streams bypass both. About 1 GB per connection. | 9/10 |
| S3 | 🟡 MEDIUM | `SourceCrafter.LiteSpeedLink.Server/Server.Pipes.cs` | 198-240 | The minimum data rate is computed from the *announced* length, and the whole buffer is rented up front. 4 MB → 4 h 51 min, 16 MB → 19 h 25 min. | 9/10 |
| S4 | 🟡 MEDIUM | `SourceCrafter.LiteSpeedLink.Core/FrameWriter.cs`, `Server/DistributedServerCache.cs` | EndFrame, 22-24 | A response of 256 MB or more wraps the 28-bit length and forges frames for other ids. One over 16 MB drops the connection. L2 bytes are served unchecked. | 9/10 |
| S5 | 🟡 MEDIUM | `SourceCrafter.LiteSpeedLink.Grains.Network/GrainsNode.cs` | 591-616 | A subscription keeps its body and its budget reservation for its whole lifetime, up to 16 MB per connection. | 8/10 |

**Memory**
- MEM-1: a dropped connection never cancels its open streams (`ServePipeAsync` finally).
- MEM-2: the `GrainRouter` queue has no limit during an outage.
- MEM-3: `GrainClientSession._idle` grows forever.
- MEM-4: the `PartitionMachine._writer` and `PartitionReplica._stateWriter` buffers never shrink.
- MEM-5: the SharedMemory host keeps clients that crashed.
- MEM-6: the `RequestContext` batch writer and the SharedMemory `NodeWriter._spill` buffer keep their peak size.
- MEM-7: `PeerSendQueue` reconnects with no backoff.
- MEM-8: `MultiplexedChannel` pooled sinks and enumerators keep stale references.
- MEM-9: `PeerListener.cs:207` never disposes the peer certificate.
- MEM-10: `QuicConnection.cs:58-69` never disposes retired mux channels or the batch timers.

**Performance**
- PG-1: one `Deliver` in flight per peer. A loopback measurement found no gain from 2-4 (`PeerSendQueue.cs:20`); this round
  re-measures under latency.
- PG-2: no Raft append pipelining.
- PG-3: `InlineSnapshotMax` is 16 KB, so snapshot fsyncs land in the commit.
- PG-4: the Linux directory fsync in `CreateSegment` runs inside the commit.
- PG-5: `FlushTick` can overlap itself.
- PG-6: Postgres sends one batch at a time.
- PG-7: payload copies:
  - the client `Concat`;
  - the host `OwnArgs`;
  - the generated `_Result` writer.
- PG-8: Raft frame arrays are allocated at exact size, and catch-up allocates on the large-object heap.
- PL-1: an extra thread-pool hop when another call is in flight.
- PL-2: sync handlers run on the connection's reader.
- PL-3: 4 KB pipe segments mean one TLS record per 4 KB.
- PL-4: an `SslStreamCertificateContext` is built per handshake.
- PL-5: the reader blocks on `_gate` after each read.

## POC results: L2 option 1 vs HMAC (`test/POC/L2CachePoc`, .NET 11, 32 cores)

**What happens to a forged L2 entry**

Setup: host B has an empty L1 and reads an attacker-written L2 entry while another call is in flight on the same connection.
Expected values: 70 for the cached call, 10 for the other call.

| Scenario | Today | Option 1 (size bound) | Option 1 + HMAC |
|---|---|---|---|
| Forged in-range value (999999) | 999999 served | 999999 served | miss, correct 70 |
| 17 MB value | both calls fail (`InvalidDataException`) | miss, correct | miss, correct |
| 256 MB + 4 value (length wraps) | **other call gets forged 666** | miss, correct | miss, correct |

**HMAC cost per L2 operation**

| Value size | Get, today | Get, HMAC | Set, HMAC |
|---|---|---|---|
| 4 B | 9.6 ns / 0 B | 709 ns / 32 B | 556 ns / 64 B |
| 1 KB | 4.5 ns / 0 B | 1.14 µs / 1 KB | 942 ns / 1080 B |
| 64 KB | 32.5 ns / 0 B | 32.9 µs / 64 KB | 32.4 µs / 64 KB |
| 1 MB | 19.5 ns / 0 B | 578 µs / 1 MB | 572 µs / 1 MB |

HMAC also adds 32 B to every stored entry. Option 1 alone costs nothing measurable: 4.6-19.5 ns per Get.

## Global Constraints

**Design**
- Wire, disk and snapshot formats are frozen.
- Golden generated output stays byte-identical. The only exception is Task 21 (`[Blocking]`), which adds output for annotated
  methods only.
- Decisions are made at compile time. No runtime negotiation, version handshake or discovery.
- Bytes on the wire count: no task adds framing bytes to an existing call.
- Wrappers stay `readonly struct`.
- SharedMemory sources stay linked files compiled internal (`SG_CONTEXT`). Never use `InternalsVisibleTo`.
- Tests reach internals by linking the source file into the test project
  (`<Compile Include="..\X\File.cs" Link="Shared\File.cs" />`, the precedent in both test `.csproj`s), or through existing
  `[EditorBrowsable(Advanced)]` diagnostics.

**Tests**
- Every task ships a test that fails without the change.
- Mutation check: revert the fix line, run the test (it must fail), then restore the line.

**Commands**
- Build separately from tests.
- Every command of unknown duration runs as a PowerShell job:
  `$j = Start-Job { ... }; Wait-Job $j -Timeout 900 | Out-Null; Receive-Job $j; Remove-Job $j -Force`.

**Files and commits**
- Files are CRLF; `.sh` files are LF.
- Commit subjects start with `[LSL]` or `[Grains]` and end with the trailer
  `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`.
- **A/B gate** (tasks tagged **A/B**):
  - Grains: `files\ab.ps1 -Base <old bin> -New <new bin> -Log <file> -Pairs 3`, run twice.
  - LSL: the named BenchmarkDotNet suite, before and after.
  - A row more than 3 % slower in both runs, or more bytes per call, means stop: revert, write the table into PLAN.md and report
    it to the user. Do not merge it.
- **Memory gate** (tasks tagged **MEM**): report the `--alloc` numbers before and after (`LiteSpeedLink.Benchmarks --alloc`,
  `LiteSpeedLink.Benchmarks.Orleans --alloc | --alloc-placed | --alloc-stream`).
- **Phase end:**
  - Run every suite: LSL, Grains with `--blame`, Partials, and SharedMemory.
  - Publish `LiteSpeedLink.Grains.AotSmoke` for win-x64 and run it; it must print `OK`.
  - Add one dated entry per task to PLAN.md (Spanish, like the rest of the file).

**Commands**

```powershell
dotnet build D:\Code\MemLink\LiteSpeedLink.slnx -c Debug
dotnet test D:\Code\MemLink\LiteSpeedLink.Tests --no-build --filter "FullyQualifiedName~<Class>.<Method>"
dotnet test D:\Code\MemLink\LiteSpeedLink.Grains.Tests --no-build --filter "FullyQualifiedName~<Class>.<Method>"
dotnet test D:\Code\MemLink\external\SharedMemory\SharedMemory.Tests --no-build --filter "FullyQualifiedName~<Class>"
```

## Review Focus

Each item names an input, the behavior a reasonable user expects, and the test in the owning task that pins it.

1. **A legitimate response exactly at the frame limit.** A content of exactly `Framing.MaxFrameSize` bytes must still be
   delivered; only `MaxFrameSize + 1` is cut. Pinned by Task 1, `ALengthAtTheLimitIsKeptAndOneMoreIsInvalid`.
2. **A slow but honest client on a long-haul link.** A large frame sent steadily at just above `MinDataRateBytesPerSecond` must
   complete. Pinned by Task 2, `AFrameSentJustAboveTheMinimumRateCompletes`.
3. **Many QUIC mux streams sharing one budget.** Under legitimate load they must not deadlock, and a lost wake-up must not
   stall them. Pinned by Task 3, `ConcurrentReserversNeverExceedTheLimitOrHang` and `ManyMuxStreamsShareTheBudgetWithoutStalling`.
4. **A grain key that crosses the entry limit.** Its next call must run against its last committed state, and the partition must
   keep committing other keys. Pinned by Task 4, `AnEntryOverTheLimitFailsOnlyItsBatch`.
5. **An idle client key evicted from the session cap and then used again.** It must never be parked server-side waiting for a
   seq gap. Pinned by Task 9: `AnEvictedKeyResumesAboveTheFloor`, plus the 3000-seed grain simulation with the cap set to 2.

---

## Phase A: security and low-risk fixes

### Task 1: Bound response lengths and L2 values (S4, option 1)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Core\FrameWriter.cs` (`EndFrame`, the padded-length branch)
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs` (`WriteRawFrame` callers, `WriteRawAsync` / `WriteRawSlowAsync`)
- Modify: `SourceCrafter.LiteSpeedLink.Server\DistributedServerCache.cs` (`GetAsync`)
- Test: `LiteSpeedLink.Tests\CompactFramingTest.cs`
- Test: new `LiteSpeedLink.Tests\ResponseBoundTest.cs`

**Interfaces:**
- Produces: `public const int Framing.MaxResponseBody = Framing.MaxFrameSize - Framing.CorrelationIdSize - Framing.StatusSize;`
  in `Framing.cs`. Task 1b and the POC use it.

- [ ] **Step 1: Write the failing tests**
  - `CompactFramingTest.ALengthAtTheLimitIsKeptAndOneMoreIsInvalid`:
    - Use a `FrameWriter` over a `Pipe` writer.
    - A frame with content `MaxFrameSize` must read back through `Framing.TryReadLength` with length `MaxFrameSize`.
    - A frame with content `MaxFrameSize + 1` must make `TryReadLength` throw `InvalidDataException`.
    - Today that second frame reads back as `MaxFrameSize + 1`; with 2^28 + 4 bytes of content it wraps to 4.
  - `ResponseBoundTest.ARawBodyOverTheLimitFailsOnlyItsCall`:
    - Use a TCP host whose `[ServerCache(60_000, Distributed = true)]` op is served from a test `IDistributedCache` holding
      `MaxResponseBody + 1` bytes.
    - The cached call must throw the client's `Failed` error.
    - A concurrent call on the same client must return its correct value, and the connection must stay open: a third call
      succeeds.
  - `ResponseBoundTest.AnL2ValueOverTheLimitIsAMiss`:
    - Same host, with the handler counting its calls.
    - The call must return the handler's value, and the handler count must be 1.

- [ ] **Step 2: Run them to verify they fail.** Expected: the length test reads `16777217`; the raw-body test fails the whole
  connection.

- [ ] **Step 3: Implement**
  - `EndFrame`, padded branch: write `Math.Min(content, Framing.MaxFrameSize + 1)`.
    - A `PipeWriter` cannot take back bytes it already advanced, so the only safe answer for a typed response over the limit is
      an invalid length. The client then drops the connection instead of parsing forged frames.
  - Raw path:
    - Before `WriteRawFrame`, if `body.Length > Framing.MaxResponseBody`, write `ResponseStatus.Failed` with an empty body
      instead.
    - Return `ResponseStatus.Failed` to the handler.
  - `DistributedServerCache.GetAsync`: return `null` when the value is longer than `Framing.MaxResponseBody`.

- [ ] **Step 4: Run the tests to verify they pass.** Also run `CompactFramingTest`, `MessageSizeTest` and
  `ServerCacheGeneratorTest`. Golden output must be unchanged.

- [ ] **Step 5: Run the POC against the fixed library.**
  - Run `dotnet run -c Release` in `test\POC\L2CachePoc`, as a job.
  - The `Today` rows for Oversize17MB and Wrap256MB must now read "correcto".
  - ForgedValue must stay "incorrecto"; only HMAC fixes that.

- [ ] **Step 6: Commit** `[LSL] Responses can no longer wrap the frame length; oversize raw bodies and L2 values fail or miss`.

### Task 1b (conditional, only if the user picks HMAC): signed L2 entries

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Server\SignedDistributedCache.cs`
- Test: `LiteSpeedLink.Tests\ResponseBoundTest.cs`

**Interfaces:**
- Produces: `public sealed class SignedDistributedCache(IDistributedCache inner, ReadOnlyMemory<byte> key) : IDistributedCache`.
  It is an opt-in decorator, registered by the app as its `IDistributedCache`. The generated host is unchanged.

**Design**
- Stored value: `tag(32) ‖ value`.
- The per-entry key is `HMACSHA256(key, utf8(cacheKey))`.
- The tag is `HMACSHA256(perEntryKey, value)`.
- `Get` verifies with `CryptographicOperations.FixedTimeEquals` and returns `null` on a mismatch.
- Use the POC's `PocL2.Seal`/`Open` code as the reference. It has no allocation beyond the returned copy.

**Steps**
- Test `ASignedCacheTurnsAForgedValueIntoAMiss` (the ForgedValue scenario). Run it red, implement, run it green.
- Commit `[LSL] Opt-in signed L2 decorator`.
- Document the measured cost from the table above in the README's cache section.

### Task 2: Base the minimum data rate on received bytes and grow the body buffer as bytes arrive (S3) — A/B, MEM

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs:198-240` (`filling`, `rateLength`)
- Create: `SourceCrafter.LiteSpeedLink.Server\BodyFill.cs`
- Test: `LiteSpeedLink.Tests\SecurityHardeningTest.cs`
- Test: new `LiteSpeedLink.Tests\BodyFillTest.cs`

**Interfaces:** none new. `ServePipeAsync`'s signature is unchanged.

- [ ] **Step 1: Write the failing tests**
  - `SecurityHardeningTest.AnAnnouncedLargeFrameIsCutByTheRateOfWhatArrived`:
    - Settings: `minDataRate: 240`, `dataRateGraceMs: 500`, `partialFrameTimeoutMs: -1`.
    - The client announces a 4 MB body, sends the header and then 1 byte per second.
    - The connection must close within 3 s. Today the deadline is 5 s + 4 MB / 240 B/s, about 4.8 h.
  - `SecurityHardeningTest.AFrameSentJustAboveTheMinimumRateCompletes`:
    - Settings: `minDataRate: 240`, `dataRateGraceMs: 500`.
    - The client sends a 4 KB body at about 400 B/s, in 400 B chunks every second. The call must return its echo.
  - `BodyFillTest.AStalledLargeBodyHoldsOnlyWhatArrived` (new `LiteSpeedLink.Tests\BodyFillTest.cs`, linking
    `..\SourceCrafter.LiteSpeedLink.Server\BodyFill.cs`):
    - `Start` with announced 4 MB and 1 KB available leaves `Buffer.Length` ≤ 64 KB.
    - Appending up to 4 MB in 100 KB chunks ends with the exact bytes and `Length` equal to 4 MB.
    - A body of 64 KB or less rents once, at its announced size.

- [ ] **Step 2: Run them to verify they fail.**

- [ ] **Step 3: Implement**
  - `rateLength`: use `filled` while filling; otherwise use the bytes of the partial frame in `buffer`. The deadline becomes
    grace + received / rate, which matches QUIC (`Server.Quic.cs:211-221`).
  - `filling` for announced bodies over 64 KB:
    - Rent `Math.Min(fillLength, Math.Max(64 * 1024, available))`.
    - Double the buffer as bytes arrive: rent the new one, copy, return the old one.
    - Bodies of 64 KB or less keep today's single rent.
  - Extract the fill logic into a new file, `SourceCrafter.LiteSpeedLink.Server\BodyFill.cs`, as
    `internal sealed class BodyFill`. Its members:
    - `Start(int announced, ReadOnlySequence<byte> available)`
    - `bool Append(ref ReadOnlySequence<byte> buffer)`, which returns true when the body is complete
    - `byte[] Buffer` and `int Length`
    - `Return()`
  - `ServePipeAsync` uses `BodyFill`. Tests link the file, the same pattern as `ByteBudget` in Task 3.

- [ ] **Step 4: Run the new tests, then all of `SecurityHardeningTest` and `MessageSizeTest`, to verify they pass.**

- [ ] **Step 5: A/B and MEM.**
  - Run `LiteSpeedLink.Benchmarks TcpConcurrency` and `Features` before and after. Large-payload rows can pay up to one extra
    copy of the body.
  - Report `--alloc` before and after.
  - A regression on the large rows means: keep the rate fix, drop the growing buffer, and report.

- [ ] **Step 6: Commit** `[LSL] Slow-body deadline from received bytes; large bodies grow as they arrive`.

### Task 3: One budget per QUIC connection (S2) — A/B

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Server\ByteBudget.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs` (`ServePipeAsync`: new internal overload)
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Quic.cs` (`HandleConnectionAsync`, `HandleStreamAsync`,
  `ServeQuicStreamAsync`)
- Test: new `LiteSpeedLink.Tests\ByteBudgetTest.cs`, which links `..\SourceCrafter.LiteSpeedLink.Server\ByteBudget.cs`
- Test: `LiteSpeedLink.Tests\SecurityHardeningTest.cs`

**Interfaces:**
- Produces:
  - `internal static Task ServePipeAsync<THandler>(PipeReader, PipeWriter, THandler, CancellationToken, ByteBudget budget,
    SemaphoreSlim slots, ...)`. It uses the caller's budget and slots and does not dispose them. The public overload creates
    its own pair and delegates.
  - `public const int MaxReceivingDedicatedStreams = 4` in `Server.Quic.cs`.

- [ ] **Step 1: Write the failing tests**
  - `ByteBudgetTest.ConcurrentReserversNeverExceedTheLimitOrHang`:
    - Budget limit 1 MB; 8 tasks run 20 000 `EnterAsync`/`Release` cycles each, with sizes from 1 B to 256 KB.
    - The peak in use must stay ≤ limit, and the run must finish in under 20 s.
    - Today two reservers can overshoot, and a second waiter can miss its wake-up and hang.
  - `SecurityHardeningTest.QuicMuxStreamsShareOneConnectionBudget`:
    - Two mux streams on one `QuicConnection` (two `_mux` channels) each send a 3 MB `Upload` to a handler that waits on a
      gate.
    - The second handler must not start within 500 ms. After the gate opens, both complete.
  - `SecurityHardeningTest.ADedicatedStreamWaitsForTheConnectionBudget`: the same test with a `[DedicatedStream]` op.
  - `SecurityHardeningTest.ManyMuxStreamsShareTheBudgetWithoutStalling`:
    - 4 mux channels × 64 concurrent 256 KB echoes, 10 rounds.
    - Everything must finish under 30 s, with no `TimeoutException`.

- [ ] **Step 2: Run them to verify they fail.**

- [ ] **Step 3: Implement**
  - `ByteBudget`:
    - `TryEnter` becomes a CAS loop.
    - `_waiting` becomes a waiter count, and `Release` wakes every registered waiter with `_released.Release(n)`.
    - The uncontended fast path stays one atomic operation per enter and per release.
  - QUIC connection:
    - Create one `ByteBudget(MaxBufferedBytesPerConnection)`, one `SemaphoreSlim(MaxInFlightPerConnection)` and one
      `SemaphoreSlim(MaxReceivingDedicatedStreams)` per connection, and dispose them when the connection ends.
    - Mux streams use the internal overload.
  - Dedicated stream:
    1. Wait on `receiving` before the first body read.
    2. At FIN, `await budget.EnterAsync(length)` and `await slots.WaitAsync`.
    3. Rent and copy the body.
    4. Release `receiving`.
    5. Release the budget and the slot when the handler completes, like `Dispatch`.

- [ ] **Step 4: Run the new tests plus `QuicFirstChanceTest`, `QuicPoolCancellationTest` and `SecurityHardeningTest` to verify
  they pass.**

- [ ] **Step 5: A/B.** Run `LiteSpeedLink.Benchmarks QuicComparison` and `TcpConcurrency` before and after. TCP must not move:
  the CAS replaces an add.

- [ ] **Step 6: Commit** `[LSL] QUIC buffers against one budget per connection, dedicated streams included`.

### Task 4: Bound grain entries and keys (S1, S5)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Replication\PartitionMachine.cs` (`Flush`; new `Reject`)
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Replication\IStagedStateSource.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\PartitionReplica.cs` (implements `Discard`)
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Network\GrainsNode.cs` (`UnitEndpoint.InvokeAsync`, `ReadAsync`, `Subscribe`)
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Network\IGrainsPeer.cs:39`
- Modify: `docs\security\grains-threat-model.md:17`
- Test: `LiteSpeedLink.Grains.Tests\Replication\PartitionMachineTest.cs`
- Test: `LiteSpeedLink.Grains.Tests\Cluster\WireTest.cs`
- Test: `LiteSpeedLink.Grains.Tests\Network\NetworkTest.cs`

**Interfaces:**
- Produces:
  - `public const int PartitionMachine<TKey,TCodec>.MaxEntryBytes = 16 * 1024 * 1024 - 8 - 4096;`
    - This is `Framing.MaxMessageSize - 4096`, but the Grains core project does not reference LSL Core, so it is spelled out with
      a comment. `WireTest` pins the equality.
  - `void IStagedStateSource<TKey>.Discard(TKey key);` with this contract: the key's live state no longer matches what will
    commit. Drop the activation once nothing of the key is uncommitted, and hold the key's next turns until then.
  - `public const int GrainsNode.MaxKeyBytes = 2048;`, the same limit as the Postgres key column.

**Behavior when an entry is over the limit (the decision)**
- Fail only that key's batch, and do it before `Propose`:
  - Every ticket in the batch gets `CallStatus.Failed` with the message `Grain entry of {n} bytes exceeds {MaxEntryBytes}.`,
    published at once because nothing was proposed.
  - The batch's (client, key) counters return to the values they had before those calls.
  - The source gets `Discard(key)`.
- The partition keeps leading and committing other keys.
- Why not the existing fatal `Serialize` path: rebuilding the replica would make every new leader re-execute the same retried
  call and die. One authenticated client would cause endless leader churn.
- If restoring the counters is impossible without touching the commit path, stop. Report it as BLOCKED with the reason; do not
  fall back to the fatal path.

- [ ] **Step 1: Write the failing tests**
  - `PartitionMachineTest.AnEntryOverTheLimitFailsOnlyItsBatch`. Setup: a staged source that serializes key A to
    `MaxEntryBytes + 1` bytes and key B to 8 bytes, in the same `Flush`.
    - A's tickets publish `Failed` and the message contains `exceeds`.
    - The log grows by exactly one entry, B's.
    - `Discard(A)` was called once.
    - A's next call is admitted, with no parked call.
  - `PartitionReplicaTest.ADiscardedKeyRestartsFromCommittedState`:
    - On a replica cluster, a call on key A whose state serializes over `MaxEntryBytes` fails with `Failed`.
    - The next call on A sees A's last committed state.
    - Meanwhile, a call on key B in the same partition commits.
  - `WireTest.TheLargestEntryFitsOnePeerFrame`:
    - Assert `PartitionMachine<long, LongCodec>.MaxEntryBytes == Framing.MaxMessageSize - 4096`.
    - Then encode an AppendEntries frame with one `MaxEntryBytes` entry through the real
    peer codec. Assert `frame.Length <= Framing.MaxMessageSize - 64`; that is `PeerSendQueue.MaxFrameBytes`, which is internal,
    so restate it in the test with a comment pointing to it.
  - `NetworkTest.AKeyOverTwoKilobytesIsRejected`: on a string-keyed unit, a 2049-byte key throws or fails before the replica
    (`rejectedCalls` + 1), and a 2048-byte key succeeds.
  - `NetworkTest.ASubscribeBodyOver64KbClosesTheConnection`: a raw `Subscribe` with a 65 537-byte body is refused by the size
    check, and a normal subscribe still works on a new client.

- [ ] **Step 2: Run them to verify they fail.**

- [ ] **Step 3: Implement**
  - The size check in `Flush` comes right after `KeyEntryCodec.Write`. When it fires, call `Reject(key, batch, now)` and
    `continue`; the key is still removed from `_staged` and from `_stagedOrder`.
  - `PartitionReplica.Discard`: add the key to a `_discard` set. When the key is not in `CollectUnsettled`, remove the
    activation (the `EvictIdle` rule); until then the key's turns wait.
  - `UnitEndpoint`: after `TCodec.Read`, throw `InvalidDataException` when the bytes consumed for the key exceed
    `MaxKeyBytes`.
  - `IGrainsPeer.Subscribe`: `[MaxMessageSize(64 * 1024), Stream(Batch = 0)]`.
  - Threat model: say that Deliver, Invoke and Read bodies go up to 16 MB, Subscribe up to 64 KB, keys up to 2 KB and entries
    up to `MaxEntryBytes`.

- [ ] **Step 4: Run the tests, then `PartitionMachineTest`, `PartitionReplicaTest`, `WireTest`, `WireFuzzTest` and
  `NetworkTest`, to verify they pass.**

- [ ] **Step 5: Run the simulations.** Run the 3000-seed `GrainSimulationTest` and `RaftSimulationTest` (3 and 5 voters).
  Expected: all green.

- [ ] **Step 6: Commit** `[Grains] Oversized grain entries fail their batch instead of stalling the partition; 2 KB keys,
  64 KB subscribe`.

### Task 5: Cancel open streams when a connection drops (MEM-1)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs` (`ResponseChannel`: new `CancelStreams`; `ServePipeAsync`
  finally)
- Test: `LiteSpeedLink.Tests\StreamCancellationTest.cs`

**Interfaces:**
- Produces: `internal void ResponseChannel.CancelStreams()`. It cancels every CTS in `_streams` and runs inline, because the
  reader is gone.

- [ ] **Step 1: Write the failing test** `StreamCancellationTest.ADroppedConnectionCancelsItsOpenStreams`.
  - Setup: a server stream that yields one item and then awaits `Task.Delay(-1, token)`.
  - The client reads one item, then closes its socket without disposing the enumerator.
  - The handler's token must fire within 2 s.
- [ ] **Step 2: Run it to verify it fails.** Expected: it times out.
- [ ] **Step 3: Implement.** Call `responses.CancelStreams()` in the finally, before `inflight.DrainAsync()`.
- [ ] **Step 4: Run `StreamCancellationTest` and `IdleConnectionTest` to verify they pass.**
- [ ] **Step 5: Commit** `[LSL] A dropped connection cancels its open streams`.

### Task 6: Pooled-object hygiene in LSL (MEM-8, MEM-10, MEM-6 LSL part) — MEM

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Server\BufferWriters.cs`
  - It is internal. The Grains core project and the tests link it with
    `<Compile Include="..\SourceCrafter.LiteSpeedLink.Server\BufferWriters.cs" Link="Shared\BufferWriters.cs" />`, because
    Grains does not reference Server or Core.
- Modify: `SourceCrafter.LiteSpeedLink.Client\MultiplexedChannel.cs` (pooled sink return and enumerator dispose)
- Modify: `SourceCrafter.LiteSpeedLink.Client\QuicConnection.cs:58-69`
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs` (`RequestContext._batches`)
- Test: `LiteSpeedLink.Tests\ClientDisposalTest.cs`

**Interfaces:**
- Produces: `internal static class BufferWriters { public static void ResetOrShrink(ref ArrayBufferWriter<byte> writer); }`.
  Task 7 uses it through the linked file; Task 10 uses a copy, because SharedMemory is its own repository.
  - Rule: when the capacity is over 64 KB and the previous use wrote less than a quarter of it, replace the writer with a new
    one sized to that previous use. Otherwise call `ResetWrittenCount()`.
  - So a steady big writer keeps its buffer, and a one-off spike is released after the next small use.

- [ ] **Step 1: Write the failing tests**
  - `ClientDisposalTest.ACompletedCallLeavesNoReferenceInThePool`: make 10 calls whose result object is tracked with a
    `WeakReference`, then force a full GC. The reference must be dead.
  - `ClientDisposalTest.DisposingAQuicConnectionDisposesRetiredChannels`: retire a mux channel (the existing retirement path),
    then dispose. Assert that the retired channel's batch timer is disposed, through the existing test hook or a new
    `[EditorBrowsable(Advanced)]` count.
  - `BufferWritersTest.AOneOffSpikeIsReleasedAndASteadySizeIsKept`.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement.**
  - On return to the pool: `_core.Reset()`, `_batch = default`, `_cancel = default`.
  - Dispose retired mux channels and the batch timers in `DisposeAsync`.
  - Use `ResetOrShrink` for `_batches`.
- [ ] **Step 4: Run the tests to verify they pass.**
- [ ] **Step 5: MEM.** Run `LiteSpeedLink.Benchmarks --alloc` before and after; it must be the same or lower.
- [ ] **Step 6: Commit** `[LSL] Pooled sinks and retired QUIC channels release what they held`.

### Task 7: Grains buffers, peer certificate and flush re-entry (MEM-4, MEM-9, PG-5)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Replication\PartitionMachine.cs:62` (`_writer` becomes non-readonly)
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\PartitionReplica.cs` (`_stateWriter`)
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Network\PeerListener.cs:207`
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\RaftLogFiles.cs:563` (`FlushTick`)
- Test: `LiteSpeedLink.Grains.Tests\Cluster\RaftLogFilesTest.cs`
- Test: `LiteSpeedLink.Grains.Tests\Replication\PartitionMachineTest.cs`

**Interfaces:**
- Consumes: `BufferWriters.ResetOrShrink` (Task 6).
  - Add `<Compile Include="..\SourceCrafter.LiteSpeedLink.Server\BufferWriters.cs" Link="Shared\BufferWriters.cs" />` to
    `SourceCrafter.LiteSpeedLink.Grains.csproj`.
  - Follow the existing shrink precedent in Grains: `RaftLogFiles.cs:309` and `OutboundPump.cs:250`.

- [ ] **Step 1: Write the failing tests**
  - `RaftLogFilesTest.OverlappingFlushTicksFsyncOnce`: block the first tick inside its fsync through the store's fault hook,
    then fire a second tick. The fsync count must be 1.
  - `PartitionMachineTest.AOneOffLargeEntryReleasesTheWriter`: one 1 MB entry, then ten 100 B entries. The writer's capacity
    must be ≤ 64 KB.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement.**
  - `FlushTick`: `if (Interlocked.Exchange(ref _flushing, 1) == 1) return;`, and reset the flag in `finally`.
  - Call `ResetOrShrink` in both places. Replace `_stateWriter` only at the start of `Serialize`: the memory it returned stays
    valid until it is proposed, as `IStagedStateSource` requires.
  - `using` on the peer certificate in `PeerListener`.
- [ ] **Step 4: Run `RaftLogFilesTest`, `PartitionMachineTest` and `NetworkTest` to verify they pass.**
- [ ] **Step 5: Commit** `[Grains] Writers shrink after spikes; flush ticks never overlap; peer certificates disposed`.

**Phase A end:** run the phase-end gate (Global Constraints), then the A/B over the whole phase: `ab.ps1` twice, plus
`--alloc`.

---

## Phase B: bounded growth

### Task 8: Bound the router queue during an outage (MEM-2)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\GrainRouterOptions.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\GrainRouter.cs:181-203`
- Create: `SourceCrafter.LiteSpeedLink.Grains\GrainRouterFullException.cs`
- Test: `LiteSpeedLink.Grains.Tests\Cluster\GrainRouterTest.cs`

**Interfaces:**
- Produces:
  - `public int GrainRouterOptions.MaxPendingCalls { get; init; } = 100_000;`
  - `public sealed class GrainRouterFullException(int limit) : InvalidOperationException`.
  - `CallAsync` throws it synchronously, before taking a seq, when the router-wide pending count is at the limit.

- [ ] **Step 1: Write the failing tests**
  - `GrainRouterTest.CallsOverTheLimitFailFastDuringAnOutage`: `MaxPendingCalls = 10`, no reachable host. The 11th call throws
    `GrainRouterFullException`.
  - `GrainRouterTest.ThePendingCountReturnsToZeroAfterRecovery`: after the hosts come back, the first 10 calls complete, the
    pending count is 0, and new calls succeed.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement.** Keep a router-wide `_pending` counter: increment it under `_gate` where the waiter is added, and
  decrement it where each waiter completes.
- [ ] **Step 4: Run `GrainRouterTest` and `PlacedRouterTest` to verify they pass.**
- [ ] **Step 5: Commit** `[Grains] Router fails fast past MaxPendingCalls`.

### Task 9: Cap a client session's idle keys, with a floor (MEM-3)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Replication\GrainClientSession.cs:40-60` and `TryCompact`
- Test: `LiteSpeedLink.Grains.Tests\Replication\GrainClientSessionTest.cs`
- Test: `LiteSpeedLink.Grains.Tests\Replication\Simulation\GrainSimulation.cs` (a seed variant with the cap set to 2)

**Interfaces:**
- Produces:
  - `public GrainClientSession(ulong clientId, int maxIdleKeys = 65_536)`.
  - `long _floor`: the highest last seq of any evicted key.

**Behavior**
- When `_idle` is full, evict any one entry and raise `_floor` to at least its last seq.
- `Next` for a key found in neither `_channels` nor `_idle` starts its channel at `_floor`
  (`Last = Dropped = Received = Watermark = _floor`).
- The first request therefore carries `seq = _floor + 1` and `ack = _floor`, the same mechanism compaction already uses. Hot
  keys never pay extra varint bytes; only evicted keys do.

- [ ] **Step 1: Write the failing tests**
  - `GrainClientSessionTest.TheIdleSetNeverExceedsItsCap`: cap 2, then compact 5 keys. The idle count must be ≤ 2.
  - `GrainClientSessionTest.AnEvictedKeyResumesAboveTheFloor`: the evicted key's next request must have
    `seq > its old last seq` and `ack == seq - 1`.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the 3000-seed `GrainSimulationTest`, with every fourth seed using `maxIdleKeys: 2`.** Expected: all green,
  with no parked call left at the end.
- [ ] **Step 5: Commit** `[Grains] Client sessions cap idle keys with a seq floor`.

### Task 10: SharedMemory forgets crashed clients and shrinks its spill buffer (MEM-5, MEM-6 SharedMemory part)

This task works in its own repository, `external\SharedMemory`.
- Create the branch `fix/crashed-clients` there and commit on it.
- Then bump the submodule pointer in LSL.
- Pushing the SharedMemory branch needs the user's approval; ask before pushing.

**Files:**
- Modify: `external\SharedMemory\...\MemChannel.cs:1077, 1100-1102, 1145-1151`
- Modify: the `NodeWriter._spill` buffer
- Test: `external\SharedMemory\SharedMemory.Tests\MemChannelHardeningTests.cs`

- [ ] **Step 1: Write the failing tests**
  - `MemChannelHardeningTests.AClosedClientDropsItsPartialFrame`.
  - `MemChannelHardeningTests.AReplyWriteTimeoutClosesTheClient`.
  - `MemChannelHardeningTests.ASpillSpikeIsReleased`: same rule as `BufferWriters.ResetOrShrink`, copied here because
    SharedMemory cannot reference Core.
- [ ] **Step 2: Run them to verify they fail.**
- [ ] **Step 3: Implement.**
  - (a) Drop `_partial` on Close.
  - (b) Post a Close when a reply write times out.
  - (c) Shrink the spill buffer.
  - The named-mutex liveness check is out of scope (YAGNI): (b) already frees a dead client on its next reply.
- [ ] **Step 4: Run `MemChannelHardeningTests` to verify they pass, then build LSL with the bumped pointer.** Run the LSL
  `MemoryConcurrency` benchmark A/B.
- [ ] **Step 5: Commit** in SharedMemory, then `[LSL] Bump SharedMemory: crashed clients released`.

### Task 11: Peer reconnect backoff (MEM-7)

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Network\PeerSendQueue.cs` (the failed-`Deliver` path)
- Test: `LiteSpeedLink.Grains.Tests\Network\PlacedRouterTest.cs` (`FakePeers`)

**Behavior**
- After a failed connect or Deliver, the next attempt waits `min(100 ms × 2^(failures-1), 1000 ms)`.
- The wait resets on the first success.
- Trade-off: a peer that rejoins can be reached up to 1 s later. Raft's heartbeat (100 ms) and election timeout (1-2 s) absorb
  that, but **report the numbers from `--failover` / `--probe-freeze` before and after**.

- [ ] **Step 1: Write the failing test** `PlacedRouterTest.ADeadPeerIsRetriedWithBackoff`: in 2 s against a closed port, count
  the connect attempts. Expected: ≤ 6 (100 + 200 + 400 + 800 + 1000 ms). Today there are hundreds.
- [ ] **Step 2: Run it to verify it fails.** **Step 3: Implement** with the existing reusable CTS. **Step 4: Run it to verify
  it passes**, plus `NetworkKillTheLeaderTest`.
- [ ] **Step 5: Measure.** Run `LiteSpeedLink.Benchmarks.Orleans --failover` and `--probe-freeze` before and after. If recovery
  is more than 10 % worse, stop and report.
- [ ] **Step 6: Commit** `[Grains] Peer reconnects back off up to 1 s`.

**Phase B end:** run the phase-end gate.

---

## Phase C: measured performance

Each task here is kept only when its A/B shows a gain or a neutral result together with fewer bytes. Otherwise, revert it and
record the table in PLAN.md as "measured and dropped".

### Task 12: Snapshots and segment creation off the commit path (PG-3, PG-4) — A/B

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Cluster\RaftLogFiles.cs:35, 465, 596`
- Test: `LiteSpeedLink.Grains.Tests\Cluster\RaftLogFilesTest.cs`

**Changes**
- `InlineSnapshotMax = 1024 * 1024`.
- `CreateSegment`'s directory fsync moves to the first `FlushTick` after creation. Recovery must still find the segment, so
  the next fsync of the log covers it.

**Steps**
- Tests:
  - `RaftLogFilesTest.ASnapshotUnder1MbIsInline`.
  - `RaftLogFilesTest.CrashRightAfterSegmentCreationRecovers`, using the existing crash-cut harness.
- Run red, implement, run green.
- Run `ab.ps1` twice.
- Commit `[Grains] Inline snapshots to 1 MB; directory fsync off the commit`.

### Task 13: Cache the server certificate context (PL-4) — A/B

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Core\TlsPolicy.cs` (`ForServer`)
- Test: `LiteSpeedLink.Tests\SecurityHardeningTest.cs`

**Changes**
- Build `SslStreamCertificateContext.Create(cert, additional, offline: true)` once per listener and reuse it in every
  `SslServerAuthenticationOptions`.
- In Pinned mode, the chain policy is offline.

**Steps**
- Test `SecurityHardeningTest.TheServerCertificateContextIsBuiltOnce`: two `ForServer` results for the same listener share the
  same `ServerCertificateContext` instance.
- Measure the connect rate with a new BenchmarkDotNet `[Benchmark] ConnectTls` in `TcpConcurrencyBenchmarks`.
- Commit `[LSL] One certificate context per listener`.

### Task 14: 16 KB writer segments (PL-3, writer side only) — A/B, MEM

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs` (`PipeWriter.Create(stream, new StreamPipeWriterOptions(minimumBufferSize: 16 * 1024))`)
- Modify: the client `WriteAsync`
- Modify: `WriteRawFrame`, which asks for a contiguous span
- Test: `LiteSpeedLink.Tests\TcpFramingTest.cs`

**Decision**
- The reader stays at 4 KB, because 16 KB on both sides would cost +12 KB per idle connection.
- The writer's buffer exists only while something is being written.

**Steps**
- Test `TcpFramingTest.ALargeResponseLeavesIn16KbWrites`: a counting stream wrapper sees writes ≥ 16 KB for a 1 MB response.
- Run `TcpConcurrency`, `Streaming` and `Comparison` before and after.
- Report the per-connection memory from `--leak`.
- Commit `[LSL] 16 KB write segments (one TLS record per 16 KB)`.

### Task 15: Reader hand-off without blocking, and no extra hop (PL-1, PL-5) — A/B

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Client\MultiplexedChannel.cs:619-623`
- Modify: `SourceCrafter.LiteSpeedLink.Server\Server.Pipes.cs:519-535, 977-984`
- Test: `LiteSpeedLink.Tests\ConcurrencyTest.cs`, or the nearest existing concurrency test class

**Decisions**
- PL-5: the reader never waits on `_gate` after a read. When the gate is taken, it queues the frames, and the gate holder
  drains them (the existing `DrainQueued`).
- PL-1: when the reader's frame completes a call whose continuation is already async, it completes inline. Do not queue a
  second work item.

**Steps**
- Test `ConcurrencyTest.TheReaderKeepsReadingWhileAWriterHoldsTheGate`: hold the gate through a test hook, send 100 frames, and
  assert they are all read before the gate is released.
- Run `TcpConcurrency` and `Comparison`.
- Commit `[LSL] Reader never blocks on the write gate`.

### Task 16: Fewer payload copies and pooled catch-up frames (PG-7, PG-8) — A/B, MEM

**Files:**
- Modify: the client `Concat` path
- Modify: the host `OwnArgs`
- Modify: the generated `_Result` writer in `SourceCrafter.LiteSpeedLink.Partial.Grains`. This is a golden change; update the
  golden files in the same commit.
- Modify: the Raft frame allocation in `SourceCrafter.LiteSpeedLink.Grains.Network`
- Test: the existing golden tests in `LiteSpeedLink.Grains.Tests\GeneratorTest.cs`

**Rule**
- One commit per copy removed. Each commit carries its own `--alloc` / `--alloc-placed` delta in its message.
- PG-8: reuse catch-up frame arrays through the existing exact-length spare pattern (`PeerSendQueue` `_sendFrames` spares).
  - Do not use `ArrayPool`: `Deliver` serializes the whole array, so a larger rented array would change the wire.
  - If exact-length reuse shows no gain, drop PG-8 and record the measurement.

**Steps**
- Test `RaftLogTest.CatchUpFramesComeFromThePool`: a 2 MB catch-up through `InMemoryNetwork`. Assert there are no LOH
  allocations during the catch-up, using `GC.GetGCMemoryInfo` or the gen2 count before and after.
- Run `ab.ps1` twice and `--alloc*`.

### Task 17: Postgres batches in flight (PG-6) — A/B

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Storage.Postgres` (the batch sender)
- Test: `LiteSpeedLink.Grains.Tests\Persistence\StorageTests.cs` (`PostgresGrainStorageTest`)

**Changes**
- Add `MaxBatchesInFlight` (default 1, which keeps today's behavior) to the type the Postgres storage already takes its
  settings from. Do not create a new options class.
- Measure with 2 and 4. Raise the default only if p99 improves.
- **Flag to the user:** each in-flight batch holds one pooled connection.

**Steps**
- Test `PostgresGrainStorageTest.BatchesInFlightKeepPerKeyOrder` (`[PostgresFact]`): 4 in flight, 1000 writes to 10 keys. The
  last value per key wins.
- Commit `[Grains] Postgres: optional batches in flight`.

**Phase C end:** run the phase-end gate.

---

## Phase D: cross-zone

### Task 18: A latency baseline in chaos (D0)

**Files:**
- Modify: `LiteSpeedLink.Grains.Chaos\chaos.ps1` (new `[int]$LatencyMs = 0`)
- Modify: the chaos Dockerfile (`iproute2`) and the container start (`--cap-add NET_ADMIN`)
- Modify: the entry script, which runs `tc qdisc add dev eth0 root netem delay ${LATENCY_MS}ms` when the value is > 0

**Steps**
- Check: `chaos.ps1 -Rate 2000 -LatencyMs 20 -Seconds 120` reports a p50 that is ≥ 2 × 20 ms higher than with `-LatencyMs 0`.
- Record both reports in PLAN.md as the baseline for Tasks 19-20.
- Commit `[Grains] chaos: -LatencyMs netem baseline`.

### Task 19: A window of Deliver calls in flight per peer (PG-1) — A/B under latency

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains.Network\PeerSendQueue.cs`
- Modify: `GrainsOptions` (`PeerWindow`, default 1)

**Changes**
- Up to `PeerWindow` Deliver calls in flight.
- Frames keep their order: lots are taken in order, and Raft tolerates reordered deliveries.

**Steps**
- Test `NetworkTest.APeerWindowKeepsTheLogIdentical`: window 4, 10 000 durable calls. Assert identical logs and states on all
  hosts.
- Measure `chaos.ps1 -LatencyMs 20` with windows 1, 2 and 4. Raise the default only if p99 improves by ≥ 10 %.
- Commit `[Grains] Optional Deliver window per peer`.

### Task 20: Raft append pipelining (PG-2) — A/B under latency, opus implementer

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains\Raft\RaftNode.cs:710-730, 1317-1339`
- Modify: `RaftOptions` (`MaxInflightAppends`, default 1)

**Changes**
- With more than one append allowed, the leader advances `next[peer]` optimistically after each send, up to N unacknowledged
  appends.
- On a reject or a timeout it falls back to `match + 1` (§5.3).

**Steps**
- Tests:
  - `RaftReplicationTest.PipelinedAppendsReplicateInOrder`.
  - `RaftReplicationTest.ARejectInsideTheWindowRewindsToMatch`.
- Run the 3000-seed `RaftSimulationTest` and `GrainSimulationTest`, with N = 1 and N = 4 on alternate seeds.
- Run `chaos.ps1 -LatencyMs 20` with N = 1, 2 and 4.
- Commit `[Grains] Optional Raft append pipelining`.

### Task 21: `[Blocking]` sync handlers (PL-2)

**Files:**
- Create: `LiteSpeedLink.Abstractions\BlockingAttribute.cs` (`[AttributeUsage(AttributeTargets.Method)] public sealed class BlockingAttribute : Attribute`)
- Modify: the server generator. For a sync method marked `[Blocking]`, the emitted dispatch runs the handler on the thread pool
  instead of inline on the reader.
- Test: `LiteSpeedLink.Tests\ServerCacheGeneratorTest.cs`-style generator test, plus an end-to-end test

**Rule**
- Unmarked methods emit exactly today's code; the golden output is unchanged.

**Steps**
- Tests:
  - `BlockingAttributeTest.ABlockingHandlerDoesNotStallTheConnection`: a `[Blocking]` handler sleeps 500 ms while a second
    call on the same connection returns within 100 ms.
  - `BlockingAttributeTest.UnmarkedHandlersEmitTheSameCode`.
- Commit `[LSL] [Blocking] runs a sync handler off the connection reader`.

**Phase D end:** run the phase-end gate. Then push `feature/grains` once the user says so; never push `dev`.
