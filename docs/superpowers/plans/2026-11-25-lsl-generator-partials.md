# LSL Generator Partials Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let `SourceCrafter.LiteSpeedLink.Partial*` assemblies stack aspect writers (EF Core visitor style: `override` + `base.WriteX`) on top of LSL's host and client generation, with byte-identical output when none is installed.

**Architecture:** A shared contract (descriptors, `CodeWriter` with core-pattern helpers, `LslHostWriter`/`LslClientWriter` bases with a static reflection boundary) is compiled into both LSL generators and linked by partials. On the LSL side, a registry discovers writers by assembly prefix and an `AspectChain` per container calls them around LSL's existing code, which is cut into aspects. Unbound aspects write straight to LSL's `CodeBuilder` as today.

**Tech Stack:** C# / .NET 10, Roslyn source generators (DI partial model), xUnit + FluentAssertions, in-memory `GeneratorHarness`.

**Spec:** `docs/superpowers/specs/2026-11-25-lsl-generator-partials-design.md` (read it first; this plan argues from it).

## Global Constraints

- Partial assembly prefix: `SourceCrafter.LiteSpeedLink.Partial` (never the DI prefix `SourceCrafter.DependencyInjection.Partial`).
- Only BCL and Roslyn types cross the boundary; contract types, `CodeBuilder` and `CodeWriter` never do.
- With no LSL partial loaded, generated output is byte-for-byte identical (golden test, Task 1).
- No reflection, dynamic dispatch or runtime cost in **generated** code; no change to LSL runtime packages or DI.
- Generators: `net10.0`, `EnforceExtendedAnalyzerRules` (no file I/O, RS1035); Roslyn symbols never outlive a pass.
- Diagnostics: **SCLSL028** (error) writer threw; **SCLSL029** (error) writer type can't be constructed or bound. Category `"SourceCrafter.LiteSpeedLink"`.
- Writer order: `Priority` ascending, default `0`, ties by type full name; first = innermost (directly over LSL).
- Lower layer evaluated at most once per aspect call; a writer that never calls `base` replaces it (no diagnostic).
- Build separately from tests; run long commands as PowerShell jobs with `Wait-Job -Timeout` (project rule). Commits: `[Category] summary` + trailer `Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>`; never commit `test/POC`; do not push.

## Review Focus

- **A writer declaring a local in `WriteBeforeCall` and using it in `WriteResolution` on a host operation with a sync middleware chain**: expected to compile (capture added, `CanAwait=false` in the lambda, `Await` falls back to `.GetAwaiter().GetResult()`). Test in Task 3.
- **A stream operation whose `WriteBeforeCall` takes a `using`**: the disposal must happen after the last item, not when the handler returns the enumerable. Test in Task 3 (runtime counter in Task 6).
- **Two writers on one operation where the outer doesn't call `base`**: inner writer's helpers (e.g. a `__ReqX` it relies on) disappear; output must still compile when the replacement is self-contained. Test in Task 4.
- **Client operation emitted in both async and sync variants with a writer using `w.Token`**: the sync variant must fail with SCLSL028 naming the aspect, not produce `@__token` in a sync method. Test in Task 5.
- **A partial assembly loaded twice (shadow copies)**: writers must run once. Test in Task 3 (load the same test partial path twice through `Assembly.LoadFrom` into two `AssemblyLoadContext`s).

---

## File Structure

| File | Responsibility |
|---|---|
| `SourceCrafter.LiteSpeedLink.Helpers/Interop/LslPartialDescriptors.cs` (new, shared) | Enums, descriptor `readonly record struct`s, `EmissionContext`, `LslCodec` (encode/decode to `object?[]`) |
| `SourceCrafter.LiteSpeedLink.Helpers/Interop/LslCodeWriter.cs` (new, shared) | `CodeWriter` and its core-pattern helpers |
| `SourceCrafter.LiteSpeedLink.Helpers/Interop/LslWriters.cs` (new, shared) | `LslWriterBase` (priority, `ContractVersion`, static boundary), `LslHostWriter`, `LslClientWriter`, `PartialOutput`, `LslPartialLoadTrigger` |
| `SourceCrafter.LiteSpeedLink.Helpers/LslPartialRegistry.cs` (new, LSL only) | Discovery, dedup, ordering, binding, bind failures |
| `SourceCrafter.LiteSpeedLink.Helpers/AspectChain.cs` (new, LSL only) | Per-container writer instances, `OnContainer`, aspect invocation, memoised lower layer, SCLSL028 |
| `SourceCrafter.LiteSpeedLink.Helpers/Generator.props` (modify) | Compile `Interop\*.cs` into both generators |
| `SourceCrafter.LiteSpeedLink.Helpers/ServiceHandlersGenerator.cs` (modify) | Build `ContainerDescriptor`, create `AspectChain`, SCLSL028/029 descriptors |
| `SourceCrafter.LiteSpeedLink.ServerGenerator/ServiceHandlers.GenerateServiceHost.cs` (modify) | Host aspects |
| `SourceCrafter.LiteSpeedLink.ClientGenerator/ServiceHandlers.GenerateServiceClient.cs`, `SourceCrafter.LiteSpeedLink.Helpers/ServiceHandlers.Raw.cs`, `ServiceHandlers.Pipelines.cs` (modify) | Client aspects and capture plumbing |
| `LiteSpeedLink.Tests/GoldenOutputTest.cs`, `LiteSpeedLink.Tests/Golden/**` (new) | Byte-identity guard |
| `LiteSpeedLink.Partials.Tests/` (new project) | Contract unit tests, in-memory harness tests, real-loader tests |
| `LiteSpeedLink.Partials.Tests/TestPartials/TestPartials.props` + `PartialA/`, `PartialB/`, `PartialThrow/` (new projects) | Test partials |
| `LiteSpeedLink.Partials.MismatchTests/` + `TestPartials/PartialMismatch/` (new projects) | SCLSL029 in isolation |

All new projects are added to `LiteSpeedLink.slnx`.

---

### Task 1: Golden output guard

**Files:**
- Create: `LiteSpeedLink.Tests/GoldenOutputTest.cs`, `LiteSpeedLink.Tests/Golden/<Case>/input.txt`, `LiteSpeedLink.Tests/Golden/<Case>/<generated hint>.txt`

**Interfaces:**
- Produces: `GoldenOutputTest.MatchesGolden(string caseName)`; refresh with env `LSL_GOLDEN_UPDATE=1`. Later tasks run it after every refactor step.

- [ ] **Step 1: Write the test**

`[Theory]` over the case folder names (discovered from `Path.Combine(Path.GetDirectoryName(CallerFilePath()), "Golden")`). For each case: read `input.txt`; an optional first line `// options: key=value;key=value` becomes the `globalOptions` of `GeneratorHarness.Run` (and `// msconfig` enables `msConfig`). Keep only generated sources whose name contains `.host` or `.client`. Assert `r.Errors.Should().BeEmpty()`, then the set of file names equals the `*.txt` names (excluding `input.txt`) and each text is equal **ordinally** (`Should().Be(expected)`, no normalisation). With `LSL_GOLDEN_UPDATE=1` set, write the files instead and pass.

Cases (input copied from the named test; each must contain its marker in some output file, asserted by a second `[Fact] GoldenCasesCoverTheirFeature`):

| Case | Source | Marker |
|---|---|---|
| `MemoryHost` | `MemoryStreamHostTest` first source | `MemoryRequestContext` |
| `MemoryStreams` | `MemoryStreamHostTest` stream source | `EnumerateAsync` |
| `TcpMutualPinned` | `SecurityHardeningTest.Source`, Tcp, `Tls = TlsMode.Mutual, Check = CertificateCheck.Pinned` | `CertificateCheck.Pinned` |
| `QuicDedicated` | `DedicatedStreamTest` Quic | `__connection.Dedicated` |
| `UdpAmplification` | `SecurityHardeningTest.Source`, Udp + `AllowUntrustedPeers = true, MaxAmplification = 10` | `maxAmplification: 10` |
| `LocalLinux` | `LocalConnectionTest.Source`, options `build_property.TargetFramework=net10.0-linux` | `LocalSocket.GetPath` |
| `MiddlewareHost` / `MiddlewareClient` | `MiddlewareGeneratorTest.HostSource` / `ClientSource` | `__host` / `__provider` |
| `RetryHost` / `RetryClient` | `RetryAttributeTest.HostSource` / `ClientSource` | `for (` |
| `ServerCache` | `ServerCacheGeneratorTest.Source`, `CONN=Tcp` | `ReturnRawAsync(__cached)` |
| `CacheKeys` | `CacheKeyGeneratorTest.Source("client")` | `__cacheKey` |
| `Processors` | the passing source in `PipelineDiagnosticsTest` with a server and a client processor | `Pipeline` |
| `AsyncResolvedUnit` | new: Memory host with `[Scoped<ICalc>(source: nameof(CreateCalcAsync))]`, `static ValueTask<ICalc> CreateCalcAsync()` | `(await ` |
| `Hosting` | `HostingTest.Source`, Tcp | `Endpoint` |

- [ ] **Step 2: Generate the golden files from the current generators**

Build `LiteSpeedLink.Tests` (job, separately), then run `LSL_GOLDEN_UPDATE=1 dotnet test LiteSpeedLink.Tests --no-build --filter FullyQualifiedName~GoldenOutputTest`. Expected: files written.

- [ ] **Step 3: Run without the variable**

Run: `dotnet test LiteSpeedLink.Tests/LiteSpeedLink.Tests.csproj --no-build --filter FullyQualifiedName~GoldenOutputTest`. Expected: all PASS. Then hand-edit one golden file, rerun, expect FAIL, revert.

- [ ] **Step 4: Full suite**: `dotnet test LiteSpeedLink.Tests --no-build`, expected 231 + new, all PASS.

- [ ] **Step 5: Commit** `[Tests] Golden output guard for host and client generation`.

---

### Task 2: Shared contract

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Helpers/Interop/LslPartialDescriptors.cs`, `Interop/LslCodeWriter.cs`, `Interop/LslWriters.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Helpers/Generator.props` (add `<Compile Include="$(MSBuildThisFileDirectory)Interop\*.cs" Link="Interop\%(Filename)%(Extension)" />`)
- Create: `LiteSpeedLink.Partials.Tests/LiteSpeedLink.Partials.Tests.csproj` (xUnit like `LiteSpeedLink.Tests`; links `..\SourceCrafter.LiteSpeedLink.Helpers\Interop\*.cs` and DI's `Solution\Utils\CodeBuilder.cs`; references `Microsoft.CodeAnalysis.CSharp` 5.3.0), `LiteSpeedLink.Partials.Tests/CodeWriterTest.cs`

**Interfaces (namespace `SourceCrafter.LiteSpeedLink.Generation`, all public unless noted):**
- Produces:
  - `enum PartialSide : byte { Host, Client }`; `enum LslTransport : byte { Memory, Udp, Tcp, Quic, Uds }`; `enum LslLifetime : byte { Singleton, Scoped, Transient }`; `enum LslAsyncKind : byte { None, ValueTask, Task }`; `enum OperationShape : byte { Unary, Void, Stream }`; `enum HostAspect { Usings, Start, Dispatch, Members, Scope, RequestRead, BeforeCall, Resolution, Invocation, Response }`; `enum ClientAspect { Connection, UnitAccessor, ConnectionChoice, CallShape, RequestWriter, ResponseReader }`.
  - `readonly record struct TypeDescriptor(string FullName, ITypeSymbol? Symbol, TypeKind Kind, bool IsRecord, bool IsValueType, bool IsNullable)`
  - `readonly record struct ServiceDescriptor(TypeDescriptor Export, TypeDescriptor Implementation, string Key, LslLifetime Lifetime, LslAsyncKind AsyncKind, string? MemberName, bool MemberIsMethodShaped)`
  - `readonly record struct ContainerDescriptor(PartialSide Side, string? Namespace, string ClassName, string FullName, INamedTypeSymbol Symbol, Compilation Compilation, AnalyzerConfigOptions GlobalOptions, LslTransport Transport, bool FromLocal, int Tls, int Check, string? ConnectionTypeFullName, ImmutableArray<ServiceDescriptor> Services)` (`ConnectionTypeFullName`: client only, the `__connection` field type; needed for writer-added members)
  - `readonly record struct UnitDescriptor(TypeDescriptor Contract, string Name, ServiceDescriptor? Service, string? PropertyName, string? ClientClassName)` (`Name` = contract name without the leading `I`)
  - `readonly record struct ParameterDescriptor(string Name, TypeDescriptor Type, RefKind RefKind, bool OnWire)`
  - `readonly record struct OperationDescriptor(UnitDescriptor Unit, long OpId, string MethodName, IMethodSymbol Method, ImmutableArray<ParameterDescriptor> Parameters, TypeDescriptor Return, OperationShape Shape, bool IsAwaitable)`
  - `readonly record struct EmissionContext(string Self, bool InLambda, bool CanAwait, bool IsAsyncVariant, string? Token, string? Connection)`
  - `static class LslCodec` with `object?[] Encode(in X)` / `X DecodeX(object?[])` for every descriptor and `EmissionContext` (layout is the builder's; round-trip is tested).
  - `sealed class CodeWriter`: `internal CodeWriter(ContainerDescriptor container, EmissionContext context, Func<string> lower)`; `ContainerDescriptor Container`; `string Self`, `bool InLambda`, `bool CanAwait`, `bool IsAsyncVariant`; `string Lower` (memoised); `string Token`; `string Connection`; `CodeWriter Append(string)`, `Line(string)`, `Blank()`; `string Await(string expr)`; `CodeWriter Using(string local, string expr, bool asyncDisposable)`; `string Member(string name)`; `string Local(string name)`; `string Resolve(in ServiceDescriptor service)`; `internal string Text`; `internal IReadOnlyList<string> Captures`. Renders through a private `CodeBuilder` at depth 0.
  - `abstract class LslWriterBase`: `public const int ContractVersion = 1;` (`#if LSL_CONTRACT_MISMATCH` → `0`, used only by Task 7); `public virtual int Priority => 0`; `public virtual void OnContainer(in ContainerDescriptor container, PartialOutput output) { }`; `public static string __Write(object writer, int aspect, object?[] descriptor, object?[] context, Func<string> lower, List<string> captures)`; `public static object?[][] __OnContainer(object writer, object?[] container)` (rows `{"file", name, code}`, `{"diagnostic", Diagnostic}`, `{"disposer", member, "1"|"2"}`).
  - `abstract class LslHostWriter : LslWriterBase` with `public virtual void Write<Aspect>(in ContainerDescriptor c, CodeWriter w)` for `Usings, Start, Dispatch, Members` and `Write<Aspect>(in OperationDescriptor op, CodeWriter w)` for `Scope, RequestRead, BeforeCall, Resolution, Invocation, Response`; each base body is `w.Append(w.Lower)`.
  - `abstract class LslClientWriter : LslWriterBase` with `WriteConnection(in ContainerDescriptor, CodeWriter)`, `WriteUnitAccessor(in UnitDescriptor, CodeWriter)`, and per-operation `WriteConnectionChoice, WriteCallShape, WriteRequestWriter, WriteResponseReader`; same base bodies.
  - `sealed class PartialOutput`: `AddSource(string fileName, string code)`, `ReportDiagnostic(Diagnostic d)`, `AddDisposer(string member, bool asyncDisposable)`.
  - `[DiagnosticAnalyzer(LanguageNames.CSharp)] sealed class LslPartialLoadTrigger` (no rules, as DI's `PartialLoadTrigger`).

- [ ] **Step 1: Write failing tests** in `CodeWriterTest.cs` (construct `CodeWriter` directly; the contract is linked into the test assembly):
  - `Await_CanAwait` → `Await("x()")` is `"await x().ConfigureAwait(false)"`; `Await_Sync` → `"x().GetAwaiter().GetResult()"` (pattern from `ServiceHandlers.Pipelines.cs:101`).
  - `Using_Async_CanAwait` → text `"await using var __t = e;"`; `Using_Disposable` → `"using var __t = e;"`; `Using_Async_CannotAwait` throws `InvalidOperationException`.
  - `Member_Host_InLambda` with `Self="__host."` → `"__host.__x"` and `Captures` contains `"__host"`; `Member_Client_InLambda` → `"__provider.__x"`, captures `"__provider"`; outside a lambda, no capture.
  - `Local_InLambda` → returns name, captures it; outside → no capture.
  - `Resolve` for: property sync (`"Calc"`), method-shaped (`"GetCalc()"`), async with `CanAwait` (`"(await GetCalc().ConfigureAwait(false))"`), async without (`"GetCalc().GetAwaiter().GetResult()"`), with `Self` prefix applied.
  - `Token_None` throws; `Connection_OnHost` throws.
  - `Lower_IsEvaluatedOnce` (counter in the `Func<string>`; read `Lower` twice → 1 call).
  - `Codec_RoundTrips` for every descriptor and `EmissionContext` (symbols `null`).
- [ ] **Step 2: Build the test project (job), run `dotnet test LiteSpeedLink.Partials.Tests --no-build`**: expected FAIL (types missing → build fails first; that's the red).
- [ ] **Step 3: Implement the three contract files** per the Interfaces block. `__Write` decodes, dispatches on `aspect` to the virtual, returns `w.Text` and appends `w.Captures` to `captures`.
- [ ] **Step 4: Build both generators and the test project (job), run tests**: expected PASS; then `GoldenOutputTest` PASS (nothing wired yet).
- [ ] **Step 5: Commit** `[Generators] LSL partial contract: descriptors, CodeWriter core patterns, writer bases`.

---

### Task 3: Registry, chain, and the first host aspects (`BeforeCall`, `Resolution`)

**Files:**
- Create: `SourceCrafter.LiteSpeedLink.Helpers/LslPartialRegistry.cs`, `SourceCrafter.LiteSpeedLink.Helpers/AspectChain.cs`
- Modify: `SourceCrafter.LiteSpeedLink.Helpers/ServiceHandlersGenerator.cs` (descriptor building, chain creation, SCLSL028/029, `AnalyzerReleases.Unshipped.md`), `SourceCrafter.LiteSpeedLink.ServerGenerator/ServiceHandlers.GenerateServiceHost.cs` (around 305-320 and 555-580)
- Create: `LiteSpeedLink.Partials.Tests/TestPartials/TestPartials.props`, `TestPartials/PartialA/`, `PartialB/`, `PartialThrow/` projects; `LiteSpeedLink.Partials.Tests/PartialHarness.cs`, `HostAspectTest.cs`, `RegistryTest.cs`

**Interfaces:**
- Consumes: Task 2 contract.
- Produces:
  - `static class LslPartialRegistry { internal static IReadOnlyList<WriterBinding> Writers { get; } internal static IReadOnlyList<(string TypeName, string Reason)> Failures { get; } }`; `sealed class WriterBinding { string TypeName; PartialSide Side; int Priority; bool Overrides(int aspect); bool OverridesOnContainer; object Create(); string Write(object w, int aspect, object?[] d, object?[] ctx, Func<string> lower, List<string> captures); object?[][] OnContainer(object w, object?[] c) }`. Discovery mirrors DI's `PartialGeneratorRegistry` (rescan on count change, dedup by full name); binding reads `ContractVersion` via `FieldInfo.GetRawConstantValue` on the type's `LslWriterBase` and requires `1`; override detection: the type's `Write<Aspect>`/`OnContainer` `DeclaringType.FullName` isn't the base's.
  - `sealed class AspectChain { static AspectChain Create(in ContainerDescriptor c, PartialContribution contribution); bool Intercepts(int aspect); IReadOnlyList<string> Write(int aspect, CodeBuilder target, object?[] descriptor, in EmissionContext ctx, Action<CodeBuilder> lower, Location? location) }`. `Create` reports SCLSL029 for every `Failures` entry, instantiates the side's writers, runs `OnContainer` and forwards files/diagnostics/disposers to `contribution`. `Write`: if no writer overrides `aspect`, invoke `lower(target)` directly; else render `lower` lazily into a depth-0 `CodeBuilder` (memoised), wrap writers innermost → outermost, append the outermost text with `target.Append`, return the union of captures. A writer that throws → SCLSL028 (`"'{0}' threw in {1} for {2}: {3}"`: type, aspect, operation, exception message) and its layer is skipped (its lower text is used).
- Test partials (all link `..\..\..\SourceCrafter.LiteSpeedLink.Helpers\Interop\*.cs` and DI's `CodeBuilder.cs` via `TestPartials.props`, `net10.0`, `EnforceExtendedAnalyzerRules`, `Microsoft.CodeAnalysis.CSharp` 4.9.2 private):
  - `SourceCrafter.LiteSpeedLink.Partial.TestA` (`Priority 0`), acts on operations with an attribute named `MarkA`: `WriteBeforeCall` = base + `w.Line("var __a = global::PartialProbe.Counters.Enter(\"" + op.MethodName + "\");")` (and, for streams, `w.Using("__a", "global::PartialProbe.Counters.EnterScope(...)", false)`); `WriteResolution` = `w.Append("global::PartialProbe.Counters.Pass(" + w.Local("__a") + ", " + w.Lower + ")")`. `OnContainer` adds file `PartialProbe.TestA` (`// added by TestA`), an Info diagnostic `LSLTA01`, a disposer `__probeA` (and the file declares `private readonly global::PartialProbe.Disposable __probeA = new();` in the container).
  - `SourceCrafter.LiteSpeedLink.Partial.TestB` (`Priority 1`), on `MarkB`: `WriteBeforeCall` = base + `Counters.Hit("B")` line; `WriteRequestRead` reads `w.Lower` then calls base (memo test); on `MarkReplace`: `WriteResolution` = `"new " + op.Unit.Service!.Value.Implementation.FullName + "()"` without base.
  - `SourceCrafter.LiteSpeedLink.Partial.TestThrow`, on `MarkThrow`: `WriteBeforeCall` throws `InvalidOperationException("boom")`.
  - `PartialHarness` = copy of `GeneratorHarness` that also `LoadFrom`s the three partials (paths via `AssemblyMetadata`) and adds a `PartialProbe` source shared with Task 6's `RealLoader/Probe.cs` (same text): attributes `MarkA, MarkB, MarkReplace, MarkThrow, MarkAwait, MarkAll, MarkContainer, MarkToken`; `static class Counters { int Enter(string op); IDisposable EnterScope(string op); T Pass<T>(int token, T value); void Hit(string name); T Route<T>(T connection); int Count(string name); bool ScopeOpen { get; } void Reset(); }`; `sealed class Disposable : IDisposable`.

- [ ] **Step 1: Write failing tests** (`HostAspectTest`, sources based on `MiddlewareGeneratorTest.HostSource`/`RetryAttributeTest.HostSource` with marks added):
  - `BeforeCallAndResolution_Plain`: host text contains `var __a = global::PartialProbe.Counters.Enter("Add");` before `global::PartialProbe.Counters.Pass(__a, ___scope.`; no errors.
  - `BeforeCall_IsOutsideRetryLoop`: index of `Counters.Enter` < index of the retry `for (`.
  - `Resolution_InsideSyncMiddleware_CapturesLocal`: with a sync middleware chain, the lambda capture list contains `__a`, no errors (Review Focus 1).
  - `Resolution_AsyncResolvedUnit`: `AsyncResolvedUnit` source + `MarkA` → `Pass(__a, (await `; no errors.
  - `BeforeCall_Stream_ScopeCoversEnumeration`: stream op with `MarkA` → the `using var __a` is inside the method that enumerates (assert it precedes the enumeration loop/`EnumerateAsync` call within the same method body); no errors (Review Focus 2).
  - `MemorySyncPath_BecomesAsync`: Memory host, op with `MarkA` whose writer awaits (add to TestA: on `MarkAwait`, `w.Line(w.Await("global::System.Threading.Tasks.Task.Yield()") + ";")`) → that op's handler is `async`, others unchanged vs golden `MemoryHost`.
  - `AwaitingBeforeCall_KeepsMiddlewareVariant`: same `MarkAwait` op with a sync server middleware → the middleware invocation text equals the one generated without the mark (only the handler signature becomes async).
  - `Stacking_AInnerBOuter`: op with `MarkA` and `MarkB` → `Counters.Enter` line precedes `Counters.Hit("B")`.
  - `Replace_WithoutBase`: `MarkReplace` → `new global::Probe.Impl().Add(`, no `___scope.Calc.Add`, no errors.
  - `BaseTwice_LowerOnce`: `MarkB` on an op with params → exactly one `__Req` helper for it; no CS0111.
  - `Throwing_GivesSCLSL028`: `MarkThrow` → `HasDiagnostic("SCLSL028")`, message contains `TestThrow`, `BeforeCall`, `boom`.
  - `OnContainer_AddsFileDiagnosticDisposer`: sources contain a file with `// added by TestA`; diagnostic `LSLTA01`; the container's `Dispose` mentions `__probeA`.
  - `Unmarked_IsIdentical`: an unmarked golden input (`MemoryHost`) run through `PartialHarness` equals the golden text.
  - `RegistryTest.LoadedTwice_RunsOnce`: load TestA from a copy in a second `AssemblyLoadContext`; `Counters.Enter` appears once (Review Focus 5).
- [ ] **Step 2: Build (job), run `dotnet test LiteSpeedLink.Partials.Tests --no-build --filter "FullyQualifiedName~HostAspectTest|FullyQualifiedName~RegistryTest"`**: expected FAIL.
- [ ] **Step 3: Implement** registry, chain, descriptors from `ServiceProviderInfo` in `ServiceHandlersGenerator.AnalyzeContainer` (`OnWire` per spec: host excludes `CancellationToken`, `TryResolveAnnotatedParameter` matches, `ILogger`; client excludes `CancellationToken`, `out`), SCLSL028/029 descriptors (add both to `AnalyzerReleases.Unshipped.md`), and route `WriteBeforeCall` (emission point: after scope creation and processors/cache lookup, before `GetMiddlewares`/retry emission; `Self=""`, `CanAwait=true`, `Token="__token"`) and `WriteResolution` (replaces `AppendResolution` **and** the `(await …)` wrapper at lines 561-567; context from the call site: `Self = provider or self`, `InLambda = chain is {Count:>0}`, `CanAwait = mwAsync || chain is null`). Returned captures go into the `captures` list near line 574 (a capture `"__host"` maps to `("this", "__host")`). For streams, make the before-call `using` scope cover enumeration where the stream is emitted, or stop and report.
- [ ] **Step 4: Run** the filtered tests (PASS), `GoldenOutputTest` (PASS, byte-identical), full `LiteSpeedLink.Tests` (PASS).
- [ ] **Step 5: Commit** `[Generators] LSL partial registry and aspect chain; host BeforeCall and Resolution aspects`.

---

### Task 4: Remaining host aspects

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.ServerGenerator/ServiceHandlers.GenerateServiceHost.cs`
- Modify: `TestPartials/PartialA` (new marks below), `LiteSpeedLink.Partials.Tests/HostAspectTest.cs`

**Interfaces:**
- Consumes: `AspectChain.Write`, `HostAspect`.
- Produces: every `HostAspect` routed through the chain.

- [ ] **Step 1: Write failing tests** (TestA gains, on mark `MarkAll`: each remaining per-op aspect = base wrapped in `/*<Aspect>{*/` … `/*}<Aspect>*/` comments; container aspects keyed by a container attribute `MarkContainer` do the same):
  - `EachHostAspect_WrapsItsSegment`: for `Scope, RequestRead, Invocation, Response, Usings, Start, Dispatch, Members`, the output contains `/*X{*/` and `/*}X*/` with the expected fragment between them (Scope: `CreateScope()`; RequestRead: `__Req`; Invocation: `.Add(`; Response: `Return`; Usings: `using global::`; Start: `public static`; Dispatch: `switch`; Members: the writer-added member). No errors.
  - `Replace_SelfContained_Compiles` (Review Focus 3): `MarkReplace` + `MarkB` on one op (B outer replaces Resolution, inner A's `__a` unused) → no errors.
- [ ] **Step 2: Build (job), run filtered**: FAIL.
- [ ] **Step 3: Route each remaining aspect** at the seam that emits it today; container aspects receive the `ContainerDescriptor`; `WriteMembers` is emitted once before the class closes.
- [ ] **Step 4: Run** filtered + `GoldenOutputTest` + full `LiteSpeedLink.Tests`: PASS.
- [ ] **Step 5: Commit** `[Generators] Remaining host aspects`.

---

### Task 5: Client aspects

**Files:**
- Modify: `SourceCrafter.LiteSpeedLink.ClientGenerator/ServiceHandlers.GenerateServiceClient.cs`, `SourceCrafter.LiteSpeedLink.Helpers/ServiceHandlers.Raw.cs`, `ServiceHandlers.Pipelines.cs`
- Modify: `TestPartials/PartialA`, `PartialB`; Create: `LiteSpeedLink.Partials.Tests/ClientAspectTest.cs`

**Interfaces:**
- Consumes: Task 3 chain.
- Produces: every `ClientAspect` routed; captures plumbed into raw/processed lambdas (`Raw.cs` ~440, 462-464, 482-483; `Pipelines.cs` ~417-431) and surviving the `EmitMiddlewares` name filter (`Raw.cs` 283).
- Test partials: TestA on `MarkA`: `WriteConnectionChoice` = `"global::PartialProbe.Counters.Route(" + w.Lower + ")"`. TestB on `MarkB`: `WriteConnectionChoice` = `w.Member("__altConnection")`, `OnContainer` (client side) adds `partial class <Client> { internal <ConnectionTypeFullName> __altConnection => __connection; }`; on `MarkToken`: `WriteConnectionChoice` = base + uses `w.Token` (appended as a comment) to hit Review Focus 4. Other client aspects wrapped with `/*X{*/…/*}X*/` on `MarkAll`.

- [ ] **Step 1: Write failing tests**:
  - `ConnectionChoice_Raw_Processed_Stream`: `MarkA` on a raw op, a processed op (client processor) and a stream op → each method contains `Counters.Route(__connection` in both async and sync variants; no errors.
  - `ConnectionChoice_TypedPath`: stream op with a `ref` param + `MarkA` → `Counters.Route(`.
  - `ConnectionChoice_Member_KeepsProvider_InLambdas`: `MarkB` on ops with client middleware and a client processor → `__provider.__altConnection`, nested class ctor keeps `__provider`, lambda captures include `__provider`; no errors.
  - `Token_InSyncVariant_GivesSCLSL028` (Review Focus 4): `MarkToken` → `SCLSL028` naming `ConnectionChoice`.
  - `EachClientAspect_WrapsItsSegment`: `Connection` (`__connection =`), `UnitAccessor` (`__servicesLock`), `CallShape` (`GetRawAsync(`), `RequestWriter` (`__Req0`), `ResponseReader` (`__Res0`).
- [ ] **Step 2: Build (job), run filtered**: FAIL.
- [ ] **Step 3: Route** `conn` (GenerateServiceClient.cs ~183) through `WriteConnectionChoice` per variant (`IsAsyncVariant`, `Token = "@__token"` only for async variants, `Connection` = the default `conn`), and the other aspects at their seams; keep the `__provider` removal check (line ~497) operating on the final text.
- [ ] **Step 4: Run** filtered + `GoldenOutputTest` + full `LiteSpeedLink.Tests`: PASS.
- [ ] **Step 5: Commit** `[Generators] Client aspects`.

---

### Task 6: Real-loader end-to-end tests

**Files:**
- Modify: `LiteSpeedLink.Partials.Tests/LiteSpeedLink.Partials.Tests.csproj` (add as analyzers: `SourceCrafter.DependencyInjection` package analyzer, both LSL generator projects and `TestPartials/PartialA` with `OutputItemType="Analyzer" ReferenceOutputAssembly="false"`; runtime refs: Abstractions, Client, Server, MemoryPack, DI Metadata)
- Create: `LiteSpeedLink.Partials.Tests/RealLoader/Probe.cs` (the `PartialProbe` source from Task 3, compiled for real), `RealLoader/EndToEndTest.cs`

- [ ] **Step 1: Write failing tests** (real `[ServiceHost]`/`[ServiceClient]` pairs declared in `EndToEndTest.cs`):
  - `MemoryHost_BeforeCallRuns_AndSyncPathTurnedAsync`: Memory host + client, op with `MarkA`+`MarkAwait`; call it 3 times → `Counters.Count("Add") == 3`, result correct.
  - `TcpHost_WithMiddlewareAndRetry`: Tcp (`Tls = TlsMode.None, AllowUntrustedPeers = true`), server middleware + `[ServerRetry(2)]`, op with `MarkA` whose handler throws `TimeoutException` once → result correct, `Counters.Count` == 1 (before-call ran once, outside the retry).
  - `Stream_ScopeDisposedAfterLastItem`: stream op with `MarkA` → `Counters.ScopeOpen` is true while enumerating and false after completion.
  - `Client_RouteUsed`: client op with `MarkA` → `Counters.Count("route") == 1` per call.
- [ ] **Step 2: Build (job)**: FAIL (counters absent) or test FAIL.
- [ ] **Step 3: Fix wiring** until the project builds with the real loader (this proves discovery and `LslPartialLoadTrigger` under Roslyn).
- [ ] **Step 4: Run** `dotnet test LiteSpeedLink.Partials.Tests --no-build`: all PASS.
- [ ] **Step 5: Commit** `[Tests] LSL partials end to end under the real analyzer loader`.

---

### Task 7: Contract mismatch (SCLSL029) in isolation

**Files:**
- Create: `LiteSpeedLink.Partials.Tests/TestPartials/PartialMismatch/` (assembly `SourceCrafter.LiteSpeedLink.Partial.TestMismatch`, `DefineConstants` `LSL_CONTRACT_MISMATCH`, one empty `LslHostWriter`), `LiteSpeedLink.Partials.MismatchTests/` project with its own harness copy loading only that partial, `MismatchTest.cs`

- [ ] **Step 1: Write failing test** `Mismatch_GivesSCLSL029_OnEveryContainer`: a source with one host and one client → two `SCLSL029` diagnostics (one per container), message contains `TestMismatch` and `ContractVersion`.
- [ ] **Step 2: Build (job), run**: FAIL until the registry reports failures through `AspectChain.Create` (already designed in Task 3; fix if missing).
- [ ] **Step 3: Run** both partial test projects and `LiteSpeedLink.Tests`: PASS.
- [ ] **Step 4: Commit** `[Tests] SCLSL029 for mismatched LSL partials`.

---

### Task 8: Documentation and plan upkeep

**Files:**
- Modify: `README.md` (short "Extending the generators" section: what an LSL partial is, the assembly prefix, `override` + `base.WriteX`, link to `SourceCrafter.LiteSpeedLink.Helpers/Interop/`), `PLAN.md` (rewrite "Alternativa a Orleans" G1/G2 to plug in through writers, superseding "no LSL change"; add an item for this work with test counts), `.github/skills/litespeedlink-services/SKILL.md` diagnostics table (SCLSL028, SCLSL029)

- [ ] **Step 1: Edit** the three files.
- [ ] **Step 2: Build the full solution (job)**: `Compilación correcta`, no new warnings besides the existing SCLSL024 in KestrelPoc and RS2000 ones.
- [ ] **Step 3: Run** `LiteSpeedLink.Tests`, `LiteSpeedLink.Partials.Tests`, `LiteSpeedLink.Partials.MismatchTests`: all PASS.
- [ ] **Step 4: Commit** `[Docs] LSL generator partials`.
