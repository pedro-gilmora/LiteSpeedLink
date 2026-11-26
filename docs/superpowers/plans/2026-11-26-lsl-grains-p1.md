# LSL Grains P1 (single-host keyed activations) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Orleans-style keyed instances on a single LSL host: one live handler instance per key, one call at a time per key, idle
eviction, opt-in interleaving, delivered as a pluggable package built on the LSL generator partials.

**Architecture:** A runtime library (`SourceCrafter.LiteSpeedLink.Grains`) holds the attributes and a lock-free activation table
`GrainTable<TKey, TGrain>`. A generator partial (`SourceCrafter.LiteSpeedLink.Partial.Grains`, an `LslHostWriter`) rewrites the
host aspects of units whose implementation carries `[Grain]`:
- `Members` declares one table per unit.
- `BeforeCall` enters the key's turn.
- `Resolution` uses the activation's instance instead of the scope.
- `OnContainer` validates the units and registers the tables for disposal.

The client side is unchanged in P1.

**Tech Stack:** .NET 10, C# latest, Roslyn 4.9.2 (partials), xUnit 2.8.1 + FluentAssertions (tests), MemoryPack 1.22.0.

**Spec:** `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md` (phase P1 in section 9; `Replicas = 1` path in
section 4). Partials contract: `docs/superpowers/specs/2026-11-25-lsl-generator-partials-design.md`.

## Global Constraints

- Branch `feature/grains`. Never commit to `dev`/`main`; never push.
- Commits end with the trailer `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`. Subject style: `[Grains] ...`.
- Builds and tests run as separate commands. Each unknown-duration command runs as a PowerShell job awaited with a timeout:
  `$j = Start-Job { ... }; Wait-Job $j -Timeout 900 | Out-Null; Receive-Job $j; Remove-Job $j -Force`.
- No reflection at runtime, no `InternalsVisibleTo`, Native AOT compatible: the runtime project sets `<IsAotCompatible>true</IsAotCompatible>`
  and `<IsTrimmable>true</IsTrimmable>`.
- Zero effect on anything that is not a `[Grain]` unit:
  - Golden output tests (`LiteSpeedLink.Tests/GoldenOutputTest.cs`) must stay green.
  - A compilation that does not list the partial in `LiteSpeedLinkPartials` must generate byte-identical output.
- The partial's assembly name is exactly `SourceCrafter.LiteSpeedLink.Partial.Grains`. It links
  `SourceCrafter.LiteSpeedLink.Helpers\Interop\*.cs` and the DI `CodeBuilder.cs` as source, like
  `LiteSpeedLink.Partials.Tests\TestPartials\TestPartials.props`.
- Attribute full names (namespace `SourceCrafter.LiteSpeedLink`): `GrainAttribute`, `GrainKeyAttribute`, `InterleaveAttribute`.
- Defaults:
  - `GrainAttribute.IdleTimeoutMs = 900_000` (15 min).
  - `GrainAttribute.TurnTimeoutMs = 30_000`.
  - `GrainAttribute.Reentrant = false`.
- Diagnostic ids `LSLGR001`-`LSLGR006`, all errors, category `SourceCrafter.LiteSpeedLink.Grains`. The exact messages are in Task 2.
- Comments in Spanish (repository convention); identifiers in English. Only comment what needs clarification.
- Existing suites must stay green:
  - `LiteSpeedLink.Tests`, except `PostgresAuthorization`, which needs a local PostgreSQL.
  - `LiteSpeedLink.Partials.Tests` (67/67).
  - `LiteSpeedLink.Partials.MismatchTests` (1/1).

## Rulings recorded while planning

- **Self-call detection (listed in spec P1) is dropped.** In P1 a grain can only reach another grain over the wire, where an
  `AsyncLocal` does not flow, so detection would never fire. The turn timeout covers the deadlock (Orleans behaves the same way).
  Cost if wrong: a deadlocked self-call waits for the timeout (30 s) instead of failing immediately.
- **Streams hold the key's turn for their whole enumeration in P1** (the G1 rule in `PLAN.md`). The spec's "subscriptions don't
  hold the turn" (6.9) belongs to the replicated P3 model. `[Interleave]` on a stream operation opts it out.
- **Settings are constructor arguments of `GrainTable`, not a static-abstract policy.** They are read only when an activation is
  created or evicted, never per call, so constant folding buys nothing. The policy type arrives with replication (P2).
- **The handler instance comes from the container.** The unit must be registered `Transient` (`[Transient<IContract, Impl>]`),
  and the table caches one instance per key. Any other lifetime gets `LSLGR003`.
- **Async-resolved grain units** (registered with an async factory) are rejected with `LSLGR004` in P1.

## Review Focus

1. **Non-`long` keys** (`string`, `Guid`, a `readonly record struct`) behave like `long` keys. Pinned in Task 3
   (`StringKeysAreIndependent`).
2. **A handler that throws** releases the turn, so the next call on that key proceeds. Pinned in Task 1 (`TurnIsReleasedWhenTheBodyThrows`)
   and Task 3 (`AThrowingCallDoesNotBlockTheKey`).
3. **Cancellation while waiting for the turn** releases the activation reference, so the key can still be evicted later. Pinned in
   Task 1 (`CancelledWaitDoesNotPinTheActivation`).
4. **Stopping the host** disposes every live instance (`IAsyncDisposable` or `IDisposable`). Pinned in Task 1
   (`DisposeAsyncDisposesLiveInstances`) and Task 3 (`StoppingTheHostDisposesGrains`).
5. **Sync contract members** (`int Get(...)`) and async ones (`ValueTask Add(...)`) both take the turn. Pinned in Task 3: the
   contract mixes both, and `CallsOnOneKeyNeverOverlap` drives both.

---

### Task 1: Grains runtime library

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Grains/SourceCrafter.LiteSpeedLink.Grains.csproj`, imports `..\Package.props`, `net10.0`.
  Description: `LiteSpeedLink grains: keyed handler instances with one call at a time per key.`
- Create: `SourceCrafter.LiteSpeedLink.Grains/GrainAttributes.cs`
- Create: `SourceCrafter.LiteSpeedLink.Grains/GrainTable.cs`
- Create: `LiteSpeedLink.Grains.Tests/LiteSpeedLink.Grains.Tests.csproj`, an xUnit test project like `LiteSpeedLink.Partials.Tests`
  (net10.0, xunit 2.8.1, FluentAssertions).
- Create: `LiteSpeedLink.Grains.Tests/GrainTableTest.cs`
- Modify: `LiteSpeedLink.slnx`: add both projects.

**Interfaces:**
- Produces, all `public` in namespace `SourceCrafter.LiteSpeedLink`:
  - `[AttributeUsage(AttributeTargets.Class, Inherited = false)] sealed class GrainAttribute : Attribute`, with properties
    `int IdleTimeoutMs { get; set; } = 900_000`, `int TurnTimeoutMs { get; set; } = 30_000` and `bool Reentrant { get; set; }`.
  - `[AttributeUsage(AttributeTargets.Parameter)] sealed class GrainKeyAttribute : Attribute`.
  - `[AttributeUsage(AttributeTargets.Method)] sealed class InterleaveAttribute : Attribute`.
  - `sealed class GrainTable<TKey, TGrain> : IAsyncDisposable where TKey : notnull where TGrain : class`:
    - `GrainTable(int idleTimeoutMs, int turnTimeoutMs)`
    - `ValueTask<GrainTurn<TGrain>> EnterAsync<THost>(TKey key, THost host, Func<THost, TGrain> create, bool exclusive, CancellationToken token)`
    - `int Count { get; }`, the live activations.
    - `int EvictIdle()`, which evicts idle activations now and returns how many. The timer calls it; tests call it directly.
    - `ValueTask DisposeAsync()`
  - `readonly struct GrainTurn<TGrain> : IDisposable`, with `TGrain Grain { get; }` and `void Dispose()`. `Dispose` releases the
    turn when the turn was exclusive, and the activation reference always.

- [ ] **Step 1: Write the failing tests** in `GrainTableTest.cs`, using a `Probe` grain class that counts concurrent entries
  (`Interlocked`) and records `Disposed`:
  - `SameKeyReturnsTheSameInstance`: two sequential `EnterAsync(1, ...)` give the same `Grain`, and `Count == 1`.
  - `CallsOnOneKeyNeverOverlap`: 100 concurrent exclusive entries on key 1, each holding the turn for `Task.Delay(1)` while it
    tracks the concurrency. The maximum observed concurrency is 1.
  - `DifferentKeysRunInParallel`: two exclusive entries on keys 1 and 2, each held until a shared
    `TaskCompletionSource` is set. Both are entered before it is set (`TCS` released only after both hold).
  - `NonExclusiveEntryIgnoresTheTurn`: while key 1's exclusive turn is held, `EnterAsync(1, ..., exclusive: false)` completes.
  - `TurnTimeoutThrows`: the table is created with `turnTimeoutMs: 50`. A second exclusive entry while the first is held throws
    `TimeoutException`, and the message contains the key.
  - `TurnIsReleasedWhenTheBodyThrows`: `using (await EnterAsync(...)) throw ...` inside `Assert.ThrowsAsync`, then the next
    exclusive entry completes within 1 s.
  - `CancelledWaitDoesNotPinTheActivation`: a waiter is cancelled while the turn is held. After the holder disposes,
    `EvictIdle()` with `idleTimeoutMs: 1` (after `Task.Delay(20)`) returns 1, and `Count == 0`.
  - `IdleActivationIsEvictedAndDisposed`: with `idleTimeoutMs: 1`, enter and dispose, `Task.Delay(20)`, then `EvictIdle()`
    returns 1, the probe is `Disposed`, and the next `EnterAsync` creates a new instance (not the same reference).
  - `ActiveActivationIsNotEvicted`: while a turn is held, `EvictIdle()` returns 0.
  - `DisposeAsyncDisposesLiveInstances`: two keys are live. After `DisposeAsync()`, both probes are disposed. The probe
    implements `IAsyncDisposable`; a second probe type that implements only `IDisposable` is also disposed.
- [ ] **Step 2: Run the tests to verify they fail**
  Run: `dotnet test LiteSpeedLink.Grains.Tests --nologo` (after a separate `dotnet build`). Expected: compile errors or failures.
- [ ] **Step 3: Implement** `GrainAttributes.cs` and `GrainTable.cs`.
  - A `ConcurrentDictionary<TKey, Activation>` holds the activations.
  - `Activation` has:
    - `TGrain Grain`
    - `SemaphoreSlim Turn` (1,1)
    - `int Refs`, where `-1` means evicted
    - `long LastUsed` (`Environment.TickCount64`)
  - Entering: get or add, then a CAS loop that increments `Refs` unless it is `-1`, in which case remove and retry.
  - Exclusive entry then calls `Turn.WaitAsync(turnTimeoutMs, token)`:
    - On `false`, decrement `Refs` and throw `TimeoutException($"Grain '{key}': turn not acquired within {turnTimeoutMs} ms.")`.
    - On cancellation, decrement `Refs` and rethrow.
  - `GrainTurn.Dispose` updates `LastUsed`, releases `Turn` if the entry was exclusive, and decrements `Refs`.
  - `EvictIdle` evicts an activation when `Refs` moves from `0` to `-1` (CAS) and `TickCount64 - LastUsed > idleTimeoutMs`. It then
    removes the entry and disposes the grain: `IAsyncDisposable`, else `IDisposable`, fire-and-forget with exceptions swallowed.
  - A `System.Threading.Timer` calls `EvictIdle` every `Math.Max(idleTimeoutMs / 2, 1000)` ms.
  - `DisposeAsync` stops the timer and disposes every grain, awaiting the async ones.
  - Mark the `Refs`-less eviction race with a `ponytail:` comment only if one remains.
- [ ] **Step 4: Run the tests to verify they pass**, using the same commands. Expected: all `GrainTableTest` tests pass.
- [ ] **Step 5: Commit** `[Grains] Runtime: grain attributes and lock-free per-key activation table with turns and idle eviction`.

### Task 2: Grains generator partial (host writer, validation, diagnostics)

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Partial.Grains/SourceCrafter.LiteSpeedLink.Partial.Grains.csproj`
  - Roslyn component, net10.0, `Microsoft.CodeAnalysis.CSharp` 4.9.2 with `PrivateAssets=all`.
  - `EnforceExtendedAnalyzerRules`, `IsRoslynComponent`.
  - Links the interop sources and `CodeBuilder.cs`, as `TestPartials.props` does.
  - `IsPackable=false`; Task 4 packs it.
  - `AnalyzerReleases.Shipped.md`/`AnalyzerReleases.Unshipped.md` as `AdditionalFiles`, with the six ids under "New Rules".
- Create: `SourceCrafter.LiteSpeedLink.Partial.Grains/GrainModel.cs`
- Create: `SourceCrafter.LiteSpeedLink.Partial.Grains/GrainsHostWriter.cs`
- Create: `LiteSpeedLink.Grains.Tests/GeneratorTest.cs`
- Modify: `LiteSpeedLink.Grains.Tests/LiteSpeedLink.Grains.Tests.csproj`, to link `..\LiteSpeedLink.Partials.Tests\PartialHarness.cs`.
  It also needs the same `AssemblyMetadata` items as `LiteSpeedLink.Partials.Tests.csproj` (`DiGenerator`, `LslServerPartial`,
  `LslClientPartial`) plus `LslPartial:SourceCrafter.LiteSpeedLink.Partial.Grains` pointing at the partial's bin dll. The partial
  is a `ProjectReference` with `ReferenceOutputAssembly=false`, and the harness compilation references the Grains runtime
  assembly (`typeof(GrainTable<,>).Assembly.Location`).
- Modify: `LiteSpeedLink.slnx`: add the partial project.

**Interfaces:**
- Consumes: Task 1 attribute full names and `GrainTable<TKey, TGrain>.EnterAsync`.
- Produces: `public sealed class GrainsHostWriter : LslHostWriter`, with `Priority => 0`, overriding:
  - `WriteMembers`: the lower layer, then one line per valid grain unit `U` (`U` = `UnitDescriptor.Name`):
    `private readonly global::SourceCrafter.LiteSpeedLink.GrainTable<TKey, TImpl> __grains_U = new(IdleTimeoutMs, TurnTimeoutMs);`
  - `WriteBeforeCall`: the lower layer, then, for valid grain operations that are not interleaved and not reentrant:
    `w.Using("__grain", w.Await(w.Member("__grains_U") + ".EnterAsync(" + w.Local(key) + ", this, static __h => __h.<Member><()?>, true, " + w.Token + ")"), false)`.
    Interleaved or reentrant operations pass `false` as the exclusive flag.
  - `WriteResolution`: for valid grain operations, `w.Local("__grain") + ".Grain"`; otherwise the lower layer.
  - `OnContainer`: reports diagnostics and calls `output.AddDisposer("__grains_U", true)` per valid unit.
- `GrainModel` decides validity once per unit, keyed by the contract symbol. Invalid units get diagnostics and are left
  untouched by the writer, so they compile as plain LSL. The rules (`{0}` = unit name, `{1}` = method name):
  - `LSLGR001`: `Operation '{1}' of grain unit '{0}' must have exactly one [GrainKey] parameter.`
  - `LSLGR002`: `Grain unit '{0}' uses different [GrainKey] types across its operations.`
  - `LSLGR003`: `Grain unit '{0}' must be registered Transient (one instance per key is kept by the grain table).`
  - `LSLGR004`: `Grain unit '{0}' is resolved asynchronously; async factories are not supported for grains yet.`
  - `LSLGR005`: `The [GrainKey] parameter of '{1}' in '{0}' must travel on the wire (not a CancellationToken, [Service] or out parameter).`
  - `LSLGR006`: `Grain unit '{0}' has invalid timeouts: IdleTimeoutMs and TurnTimeoutMs must be positive.`
- A unit is a grain unit when the `Implementation.Symbol` of its `ServiceDescriptor` carries `GrainAttribute`. The key parameter
  is found from `ParameterDescriptor`/`IMethodSymbol` attributes. `TImpl` is the implementation's `FullName`, and `TKey` the key
  parameter type's `FullName`. When the container doesn't expose the member, that is the same failure class as `LSLGR003`:
  report `LSLGR003`.

- [ ] **Step 1: Write the failing tests** in `GeneratorTest.cs`, with sources compiled by `PartialHarness.Run`. The sources are a
  TCP host (`Tls = TlsMode.None, AllowUntrustedPeers = true`) and a contract `ICounter : IServiceUnit` with
  `ValueTask Add([GrainKey] long id, int n)`, `int Get([GrainKey] long id)` and `[Interleave] int Peek([GrainKey] long id)`.
  `[Grain] Counter : ICounter` is registered `[Transient<ICounter, Counter>]`.
  - `GrainOperationsEnterTheTurn`:
    - No errors.
    - The host source contains `__grains_Counter = new(900000, 30000)`.
    - `__Add_`'s body contains `.EnterAsync(id, this,` with `true,`.
    - `__Peek_`'s body has `false,`.
    - Resolution is `__grain.Grain.Add(`.
  - `NonGrainUnitsAreUntouched`: a second plain unit `[Scoped<IEcho, Echo>]` in the same host has no `EnterAsync` in its handler.
  - `NotOptedInIsIdentical`: `PartialHarness.RunNotOptedIn(source).Host` contains no `__grains_`.
  - `MissingKeyReportsLSLGR001`, `MixedKeyTypesReportLSLGR002`, `ScopedRegistrationReportsLSLGR003`,
    `AsyncFactoryReportsLSLGR004`, `TokenKeyReportsLSLGR005`, `ZeroTimeoutReportsLSLGR006`: each asserts
    `result.HasDiagnostic(id)` and that the host source has no `__grains_` for that unit.
- [ ] **Step 2: Run** (build, then test): expect failures.
- [ ] **Step 3: Implement** `GrainModel.cs` and `GrainsHostWriter.cs`.
  - Read attribute arguments from `AttributeData.NamedArguments` (`IdleTimeoutMs`, `TurnTimeoutMs`, `Reentrant`).
  - The member access in the static lambda is `"static __h => __h." + MemberName + (MemberIsMethodShaped ? "()" : "")`.
- [ ] **Step 4: Run the tests to verify they pass.** Also run `LiteSpeedLink.Tests` (golden) and `LiteSpeedLink.Partials.Tests` and
  confirm they still pass.
- [ ] **Step 5: Commit** `[Grains] Generator partial: per-key turn and activation for [Grain] units, LSLGR001-006`.

### Task 3: End-to-end on a real host (real Roslyn loader)

**Files:**
- Modify: `LiteSpeedLink.Grains.Tests/LiteSpeedLink.Grains.Tests.csproj`:
  - Set `<LiteSpeedLinkPartials>SourceCrafter.LiteSpeedLink.Partial.Grains</LiteSpeedLinkPartials>` and
    `<CompilerVisibleProperty Include="LiteSpeedLinkPartials" />`.
  - Wire the DI generator (package `SourceCrafter.DependencyInjection` 2.26.329.330, `SourceCrafter.DependencyInjection.Metadata`
    2.26.329.330), the Server and Client generators, and the partial as `OutputItemType="Analyzer" ReferenceOutputAssembly="false"`.
    These references are what make the real loader run.
  - Add project references to Abstractions, Client, Server and Grains, plus MemoryPack 1.22.0.
  - Follow the analyzer wiring and the `NoWarn RS1036` of `LiteSpeedLink.Partials.Tests.csproj`.
- Create: `LiteSpeedLink.Grains.Tests/EndToEndTest.cs`

**Interfaces:**
- Consumes: Tasks 1-2.

- [ ] **Step 1: Write the failing tests.** Put them in a non-parallel collection, each starting `CounterHost.Start(0)` and a
  `CounterLink` client over TCP `127.0.0.1`.
  - Contract `ICounter : IServiceUnit` with:
    - `ValueTask Add([GrainKey] long id, int n)`
    - `int Get([GrainKey] long id)`
    - `[Interleave] int Peek([GrainKey] long id)`
    - `ValueTask Slow([GrainKey] long id, int ms)`
    - `ValueTask Fail([GrainKey] long id)`, which throws `InvalidOperationException`
    - `IAsyncEnumerable<int> Ticks([GrainKey] long id, int count, CancellationToken token)`

    `[Grain] Counter` keeps `total` and an overlap detector (an `Interlocked` counter around every member body). A static
    registry counts instances created and disposed.
  - A second contract `INamed : IServiceUnit`, `ValueTask Set([GrainKey] string name, int v)` + `int Read([GrainKey] string name)`,
    on `[Grain] Named`.
  - Host: `[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true), ServiceProvider, Transient<ICounter, Counter>, Transient<INamed, Named>] partial class CounterHost`.
    Client: `[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None), ServiceUnit<ICounter>, ServiceUnit<INamed>, ServiceProvider] sealed partial class CounterLink`.
  - The tests:
    - `StatePersistsPerKey`: `Add(1, 2)` and `Add(1, 3)` give `Get(1) == 5`, and `Get(2) == 0`.
    - `CallsOnOneKeyNeverOverlap`: 100 concurrent calls mixing `Add(7, 1)` and `Get(7)`. The maximum overlap is 1, and
      `Get(7) == 50` when there were 50 `Add`s.
    - `DifferentKeysRunInParallel`: `Slow(1, 300)` and `Slow(2, 300)` run concurrently and complete in under 550 ms.
    - `InterleavedOperationRunsDuringATurn`: while `Slow(3, 500)` runs, `Peek(3)` returns in under 250 ms.
    - `AThrowingCallDoesNotBlockTheKey`: `Fail(4)` throws on the client, then `Add(4, 1)` and `Get(4) == 1` complete within 1 s.
    - `StringKeysAreIndependent`: `Set("a", 1)` and `Set("b", 2)` give `Read("a") == 1` and `Read("b") == 2`.
    - `StreamHoldsTheTurn`: while `Ticks(5, 3)` is enumerated with a pause between items, an `Add(5, 1)` started mid-stream only
      completes after the stream ends.
    - `StoppingTheHostDisposesGrains`: run `CounterHost` in a Generic Host through the Hosting package:
      `builder.Services.AddLiteSpeedLink(new CounterHost.Endpoint { Port = freePort })`, where `freePort` comes from a
      `TcpListener` bound to port 0 and stopped immediately. Call 3 keys, then `await app.StopAsync(); app.Dispose();`. The
      registry shows 3 disposed: the host singleton's disposal reaches the grain tables through `AddDisposer`. This needs
      project references to `SourceCrafter.LiteSpeedLink.Hosting` and `Microsoft.Extensions.Hosting` 10.0.12.
- [ ] **Step 2: Run** (build, then test). Expected: the tests fail before the wiring is complete, or pass if Tasks 1-2 are already
  correct. Any failure here is a defect of Tasks 1-2 and is fixed there.
- [ ] **Step 3: Fix whatever the tests expose**, keeping the Task 2 tests green.
- [ ] **Step 4: Run all grains tests, and also `LiteSpeedLink.Tests` and `LiteSpeedLink.Partials.Tests`.** Expected: green, with
  only `PostgresAuthorization` failing.
- [ ] **Step 5: Commit** `[Grains] End-to-end: keyed state, per-key turns, interleave, string keys, streams, disposal on a TCP host`.

### Task 4: Packaging, CI and docs

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.Grains/SourceCrafter.LiteSpeedLink.Grains.csproj`:
  - Pack the partial's dll at `analyzers/dotnet/cs`, through a `ProjectReference` with `ReferenceOutputAssembly=false` plus a
    `None` item, the way `Generator.props` packs `$(OutputPath)$(AssemblyName).dll`.
  - Pack `build/SourceCrafter.LiteSpeedLink.Grains.props` at `build/`.
- Create: `SourceCrafter.LiteSpeedLink.Grains/build/SourceCrafter.LiteSpeedLink.Grains.props`:
  - Appends `SourceCrafter.LiteSpeedLink.Partial.Grains` to `LiteSpeedLinkPartials` (`$(LiteSpeedLinkPartials);...`).
  - Declares `<CompilerVisibleProperty Include="LiteSpeedLinkPartials" />`.
- Modify: `.github/workflows/dev.yml`:
  - Add `SourceCrafter.LiteSpeedLink.Grains/SourceCrafter.LiteSpeedLink.Grains.csproj` to the Package list.
  - Add a test step for `LiteSpeedLink.Grains.Tests/LiteSpeedLink.Grains.Tests.csproj -c Release`.
- Modify: `README.md`: a "Grains (keyed instances)" section of at most 25 lines, covering:
  - the package, `[Grain]`, `[GrainKey]`, `[Interleave]`, `Reentrant`
  - the Transient registration rule
  - turn timeout and idle eviction defaults
  - the P1 scope: single host, no replication yet; see the design spec
- Modify: `.github/skills/litespeedlink-services/SKILL.md`: one table row in "Operation features" for grains, and the
  `LSLGR001`-`006` fixes in "Common mistakes".
- Modify: `PLAN.md`: mark G1 done (`[x]`), with test names and the P1 rulings above.

- [ ] **Step 1: Verify packaging**:
  `dotnet pack SourceCrafter.LiteSpeedLink.Grains -c Release -o $env:TEMP\grains-pack`, then list the nupkg entries with
  `[IO.Compression.ZipFile]::OpenRead(...)`. Expected entries: `lib/net10.0/SourceCrafter.LiteSpeedLink.Grains.dll`,
  `analyzers/dotnet/cs/SourceCrafter.LiteSpeedLink.Partial.Grains.dll` and `build/SourceCrafter.LiteSpeedLink.Grains.props`.
- [ ] **Step 2: Edit the docs and CI** as listed.
- [ ] **Step 3: Run the full build of `LiteSpeedLink.slnx`, then all test projects.** Expected: green, with only
  `PostgresAuthorization` failing.
- [ ] **Step 4: Commit** `[Grains] Package (runtime + partial + opt-in props), CI test/pack steps, README, skill and PLAN`.
