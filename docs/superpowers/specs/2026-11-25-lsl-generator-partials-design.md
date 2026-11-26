# LiteSpeedLink generator partials: design

Date: 2026-11-25. Status: approved by the user; implemented. Plan: `docs/superpowers/plans/2026-11-25-lsl-generator-partials.md`.

## Intent

LiteSpeedLink (LSL) generates hosts and clients as *partials* of the SourceCrafter.DependencyInjection (DI) generator: DI discovers them by assembly name, binds them by reflection and runs them inside its own pass with the container already analysed. This design adds the same idea one level up: **LSL partials** that plug **writer classes** into LSL's own generation.

The model is EF Core's `ExpressionVisitor`: you override `VisitMethodCall` and call `base.VisitMethodCall(node)` to get the default behaviour. Here, LSL's generators are split into **aspects** (one virtual `Write…` method per considerable part of the generated host or client). A partial's writer overrides only the aspects it cares about and calls `base.Write…(…)` to get what the layer below writes: another partial, or LSL's own code. Higher-level generators (the planned Orleans-like grains add-on is the first) write their code directly into LSL's output, with no text replacement afterwards.

Why now: the grains add-on (PLAN.md, "Alternativa a Orleans", items G1/G2) must take a per-key turn before the handler call, resolve the key's instance instead of the scoped handler, and route client calls by key.

**This supersedes a decision recorded in PLAN.md.** PLAN.md says the grains add-on needs no change to LSL (user-registered grain class on the host, a separate generated router on the client). The user then asked for this extension point so higher-level generators can catch LSL's lower generation levels, and approved both host and client interception. The add-on now plugs in through writers on both sides; PLAN.md must be updated accordingly. What still holds from that decision: no change to LSL's runtime packages and no change in output for projects without a partial.

## Goals

1. Both LSL generators (host and client) are organised as a chain of aspect writers. LSL's current code is the bottom layer.
2. They discover `SourceCrafter.LiteSpeedLink.Partial*` assemblies and stack the writer classes found there on top, by priority.
3. A writer receives **descriptors** (immutable structs describing the container, its services, units, operations and types, including type kind) and writes code; it can write before or after the layer below, wrap it, or replace it.
4. A partial can also add files, diagnostics and disposers, as DI partials can.
5. With no LSL partial installed, the generated code is **byte-for-byte identical** to today's.

## Non-goals

- The grains add-on itself.
- Shipping the partial contract to third parties as a NuGet package. The first consumer lives in this repository and links the source file.
- Separate aspects for processors, cache, retries and middleware. They stay inside LSL's default layers; a writer sees their output through `base`.
- Aspects for serialisation on stream operations: the runtime's generic `Enumerate*` does it, there's no generated code to write.
- Changing DI or its partial mechanism.

## Anti-goals (failure even if it works)

- Any change in generated output, public API or runtime behaviour for projects without an LSL partial.
- Runtime cost, reflection or dynamic dispatch in **generated** code. The chain runs at compile time; what it produces is plain code (project rule: everything decided at compile time).
- A partial that fails to apply without an error. Missing a writer changes semantics (for grains: no per-key turn), so any partial failure stops the build. (A writer that deliberately doesn't call `base` is a replacement, not a failure.)
- Changes to LSL's runtime packages. Only the generators change.

## How it works

### The type-identity constraint

Roslyn loads each analyzer directory in its own `AssemblyLoadContext`. LSL and a partial each compile their **own copy** of the shared contract file, so its types (descriptors, writer base classes, LSL's internal `CodeBuilder`) are different `Type`s on each side, even with the same name: an instance of one can't be cast to the other. Only BCL types and Roslyn types (`ISymbol`, `Compilation`, `TypeKind`, ...) are shared, because the host process loads them once. DI solves the same problem by binding by name with reflection (`external/SourceCrafter.DependencyInjection/SourceCrafter.DependencyInjection/ServiceProviders.Partials.cs`, `Solution/Interop/PartialGenerationContracts.cs`).

So: each side uses structs and classes **internally**; across the boundary only their **fields** travel (strings, ints, bools, Roslyn symbols and enums, `object`, delegates over BCL types), and each side rebuilds its own structs from them.

### Discovery and binding

Mirror DI's `PartialGeneratorRegistry`:

- Scan `AssemblyLoadContext.All` for loaded assemblies whose name starts with `SourceCrafter.LiteSpeedLink.Partial`, rescanning while the count changes (Roslyn loads analyzers lazily). Deduplicate types by assembly simple name and full name (shadow copies).
- **Opt-in per compilation:** a discovered writer, and any SCLSL029 failure of its assembly, applies to a compilation only if its assembly simple name is listed in the MSBuild property `LiteSpeedLinkPartials` (read as `build_property.LiteSpeedLinkPartials`; `;` or `,` separated, trimmed, exact ordinal match; empty or missing = no partials). A partial package's build props appends to it (`$(LiteSpeedLinkPartials);<name>`) and declares `<CompilerVisibleProperty Include="LiteSpeedLinkPartials" />`. The compiler server and the IDE keep analyzer assemblies loaded across projects, so "loaded" alone doesn't mean "referenced by this project". A listed name that matches no loaded partial assembly is SCLSL029 on every container ("listed in LiteSpeedLinkPartials but not loaded"): a missing partial changes semantics. With nothing listed, the container isn't even described.
- Each partial assembly carries a load trigger like DI's `PartialLoadTrigger` (an analyzer with no rules), or Roslyn never loads it.
- A writer class is a public, non-abstract type with a parameterless constructor deriving (by full name) from `LslHostWriter` or `LslClientWriter`.
- **Order (my call):** `Priority` ascending, default `0`, ties broken by type full name. The first writer sits directly on top of LSL's code; each next one wraps the previous. So a lower priority is closer to LSL (inner), a higher one is outer and its `base` reaches the lower ones.
- **Binding:** for each aspect method the class **overrides** (detected by reflection: the most derived definition isn't the base's, and its base definition is the base's virtual), LSL binds the boundary entry for that aspect once per type, as a delegate that takes the writer instance as `object` (the base class exposes a static entry per aspect for this). Aspects the class doesn't override are never bound: the layer below runs unchanged and costs nothing. An aspect hidden with `new` instead of overridden would never run (LSL calls the virtual): SCLSL029 ("hides WriteX with new instead of override"). The aspect enums are append-only; reordering or removing a value requires bumping `ContractVersion`.
- **Instances:** one writer instance per container per pass, so a writer can hold per-container state without locking.
- A type that derives from a writer base but can't be constructed or bound (e.g. built against an older contract) is a **build error** (SCLSL029), reported on every container. Never a silent skip.

LSL's own generator assemblies are named `SourceCrafter.DependencyInjection.Partial.LiteSpeedLink.*`: they don't match the new prefix and can't discover themselves. A partial assembly must not use the DI prefix.

### Descriptors

`readonly record struct`s defined in the shared contract file (my call: `SourceCrafter.LiteSpeedLink.Helpers/Interop/LiteSpeedLinkPartialContracts.cs`, compiled into both LSL generators through `Generator.props`, linked by partial projects). Roslyn symbols in them are valid only during the generation pass, as in DI.

| Descriptor | Content |
|---|---|
| `TypeDescriptor` | Full name (`global::`), `ITypeSymbol`, `TypeKind` (class, struct, interface, enum, delegate...), `IsRecord`, `IsValueType`, `IsNullable` |
| `ServiceDescriptor` | One per DI registration of the container (my call: the whole table, not only units, so a partial can resolve any registered service): export and implementation `TypeDescriptor`, key, lifetime, async kind, DI member name, method-shaped. Built from DI's `ServiceInfo` rows LSL already receives |
| `ContainerDescriptor` | Side (host/client), namespace, class name, full name, `INamedTypeSymbol`, `Compilation`, global options, effective transport (after resolving `Local`), whether it came from `Local`, `Tls`, `Check`, services |
| `UnitDescriptor` | Contract (`TypeDescriptor`); host: its `ServiceDescriptor`; client: unit property name, nested client class name |
| `ParameterDescriptor` | Name, `TypeDescriptor`, ref kind, `OnWire`: whether this side sends/reads it, as each side decides today. Host: not a `CancellationToken`, not resolved through DI lifetime attributes (`TryResolveAnnotatedParameter`, `GenerateServiceHost.cs` line 379), not an `ILogger`, not `out` (the host never reads them). Client: not a `CancellationToken`, not `out` (`ServiceHandlers.Raw.cs` line 410) |
| `OperationDescriptor` | Unit, op id (as `GetServiceId` computes it), method name, `IMethodSymbol`, parameters, return `TypeDescriptor`, shape (unary with result, void, stream), awaitable |

### The writer and its emission context

Each aspect has the author-facing signature `WriteX(in <Descriptor> d, CodeWriter w)`. `CodeWriter` is the partial side's copy of a small writer (its own type, never crosses) that carries, **per aspect call**:

- **`Self`:** how to reach the container at that point (`""` or `"__host."` on the host; `"__provider."` on the client). It differs between aspects of the same operation: on the host, the handler body has no `__host`, but the call inside a middleware lambda does (`GenerateServiceHost.cs` line 558). It's the same for every host aspect at the same place: `""` in the handler body, `"__host."` inside the middleware lambda, never the request scope.
- **`Scope`:** host only: how to reach the request scope (`"___scope."`) where one exists (the per-operation aspects after `WriteScope`, when the unit is a cached scoped service), `null` elsewhere and on the client. Inside a middleware lambda, using it requests its capture, as LSL already captures it.
- **`InLambda`** and **`CanAwait`:** whether the code lands inside a static lambda and whether `await` is legal there (e.g. a sync middleware chain on the host; each client operation is emitted twice, async and sync, `Raw.cs` lines 462 and 482, `ServiceHandlers.Pipelines.cs` lines 419-431, so client aspects are called once per variant).
- **`Capture(name)`:** inside a lambda, asks LSL to add a local or `this` to that lambda's capture list (host middleware lambda, `GenerateServiceHost.cs` around line 574; client raw/processed lambdas, `Raw.cs` around 440, 462-464, 482-483 and `Pipelines.cs` around 417-431). Capture lists are also filtered by name in the shared `EmitMiddlewares` (`Raw.cs` line 283); requested captures must survive that filter.
- **The lower layer (`next`)**, which the base implementation of `WriteX` invokes. `base.WriteX(d, w)` writes the lower layer's text into `w`.

**`next` is memoised and lazy.** LSL's default code has side effects while it writes (it emits helper members such as `__ReqX`/`__ResX` readers and writers and cache helpers, and flips flags like `Exchange(ref separateParams)`, `GenerateServiceHost.cs` line 384). Calling it twice would duplicate members (CS0111) or change separators. So each aspect call evaluates the lower layer **at most once**, on first `base` call, and returns the same text if called again. A writer that never calls `base` replaces that aspect, and the lower layer's side effects for it (e.g. its helper member) don't happen: that's intended.

### Core patterns in `CodeWriter` (user requirement)

The writer covers every aspect, and also every **core pattern LSL emits that varies with the context**, so a writer states intent and `CodeWriter` emits the right variant. Writers never branch on async/sync, lambda/no lambda, or how a member is shaped. LSL's own default layers use the same helpers when they're refactored into aspects, so there's one implementation of each pattern. At least:

| Helper | Varies with | Emits |
|---|---|---|
| `Await(expr)` | `CanAwait`, async/sync variant | `await expr.ConfigureAwait(false)` where awaiting is legal; the sync form LSL already uses for that path otherwise (the builder takes it from the existing sync emission, never invents one) |
| `Using(local, expr)` | disposability (`Disposable`/`AsyncDisposable`), `CanAwait` | `using var` / `await using var` (as LSL does for scopes, `GenerateServiceHost.cs` around line 305) |
| `Member(name)` | `Self`, `InLambda` | `Self + name`, requesting the `this`/`__host` capture when inside a lambda |
| `Local(name)` | `InLambda` | the name, requesting its capture when inside a lambda |
| `Resolve(ServiceDescriptor)` | method-shaped vs property, async kind, lifetime, `Self`, `Scope` | the container access LSL emits today (`AppendResolution` plus the `(await …)` wrapper, lines 561-567, 793-798): scoped services through `Scope` when it exists, everything else through `Self` |
| `Token` | side and variant | the cancellation token name in scope (`__token` on the host, `@__token` on the client async variant; none on sync variants, where the helper reports that it isn't available) |
| `Connection` | client: `[DedicatedStream]` on QUIC | the default connection expression (`__connection` / `__connection.Dedicated`) |

Adding a variant later means adding it to the helper, not to every writer. A helper asked for something illegal in its context (e.g. `Token` in a sync variant) throws, which surfaces as SCLSL028 with the aspect and operation.

### Writing code across the boundary

`CodeBuilder` re-indents every appended line at its current depth, and `Line`/`Blank` depend on what's already in the buffer (`Solution/Utils/CodeBuilder.cs` lines 44, 124, 215). So:

- Fragments cross as `string`s **rendered at depth 0**, with no leading line break; LSL appends them with its own `CodeBuilder`, which applies the current indentation.
- `next` crosses as a `Func<string>` (lazy, memoised as above).
- With **no writer bound** for an aspect, LSL writes directly to its builder as today (no string round trip). That's what keeps output identical with no partial installed, and costs nothing.
- With a writer that only calls `base` and adds nothing, the code is the same but whitespace may differ (my call: identity is guaranteed only for unbound aspects; with writers, the guarantee is "compiles and behaves the same").

### Aspects

Each aspect is a virtual method on the writer base class; the base implementation calls the lower layer.

| | Container level | Per operation |
|---|---|---|
| **Host** (`LslHostWriter`) | `WriteUsings` (usings and type attributes), `WriteStart` (`Start` methods), `WriteDispatch` (the op-id `switch`), `WriteMembers` (extra members of the container) | `WriteScope` (scope creation), `WriteRequestRead` (deserialising the request: the `var (…) = __ReqX(…)` statement and its reader helper), `WriteBeforeCall` (statements right before the call), `WriteResolution` (the handler expression), `WriteInvocation` (the call itself), `WriteResponse` (writing the reply and its writer helper; with `[ServerCache]` it covers only the raw return, `ReturnRaw(__cached)`: the `__ResX` writer helper and the `__cached = __ResX(...)` statement stay cache machinery) |
| **Client** (`LslClientWriter`) | `WriteConnection` (connection field and constructors), `WriteUnitAccessor` (the unit property) | `WriteConnectionChoice` (the connection expression), `WriteCallShape` (the method body calling the connection), `WriteRequestWriter` and `WriteResponseReader` (the `__ReqN`/`__ResN` helper methods of raw and processed operations; streams have none) |

Where client operations really go (`GenerateServiceClient.cs` lines 188-192): every non-stream operation is emitted by the **raw** path (`Raw.cs` line 400) or the **processed** path (with client processors); streams by the **stream** path; the remaining **typed** path only runs for streams with `ref`/`out` parameters (`GenerateServiceClient.cs` line 509). Aspects attach to the raw, processed and stream paths; the typed path gets `WriteConnectionChoice` only.

Aspect boundaries are cut where LSL's code already has seams; the builder places each one, and the golden test enforces identical output. Fixed placement rules:

- **`WriteBeforeCall` (my call): in the handler body, before the middleware chain**, after request deserialisation, server processors, the server cache lookup and scope creation, and **outside** any retry loop (only the handler call is retried today). There, `CanAwait` is always true: an awaiting writer makes the operation async by itself, because `EndOperation` (`GenerateServiceHost.cs` lines 757-765) already turns a handler async, and leaves the Memory sync path, when its body contains `await `. It must not change the middleware variant (`mwAsync`, line 556). Rationale: authorisation runs as server processors, which already ran; middleware wraps only the handler call; so a grain's turn covers the middleware and the call, and a call rejected by a processor never takes the turn.
- **`WriteResolution` and `WriteInvocation`** land where the call text is built, which is inside the middleware lambda when a chain exists (`Self = "__host."`, `InLambda`, `CanAwait` per the chain; `""` with no chain). A local declared in `WriteBeforeCall` and used here must be captured (`w.Capture`).
- **`WriteResolution`** covers the **whole** resolution expression, including the `(await ….ConfigureAwait(false))` wrapper LSL adds when the unit resolves asynchronously (`GenerateServiceHost.cs` lines 561-567). The resolution of parameters annotated with DI lifetime attributes (line 379) is not an aspect.
- **Streams:** whatever `WriteBeforeCall` declares must live until the stream has finished (grains hold the per-key turn for the whole stream). The builder checks how stream operations are emitted and makes that scope cover the enumeration, or stops and reports that it can't.
- **Client:** the nested client class gets the container as `__provider` and LSL drops that parameter when no member uses it (`GenerateServiceClient.cs` around line 497). Writer output that uses `__provider` keeps it; verified by a test.

### Example (grains, illustrative)

```csharp
// in the grains partial assembly (SourceCrafter.LiteSpeedLink.Partial.Grains)
public sealed class GrainHostWriter : LslHostWriter
{
    public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
    {
        base.WriteBeforeCall(op, w);                       // whatever lower layers write
        if (GrainKey(op) is { } key)
            w.Using("__turn", w.Await($"{w.Member($"__{op.Unit.Name}Grains")}.EnterAsync({key.Name}, {w.Token})"));
    }

    public override void WriteResolution(in OperationDescriptor op, CodeWriter w)
    {
        if (GrainKey(op) is null) { base.WriteResolution(op, w); return; }
        w.Append(w.Local("__turn") + ".Instance");         // captured automatically inside a middleware lambda
    }
}
```

Generated host, today and with the writer:

```csharp
var (cartId, sku, qty) = __Req123(__context.Body.Span);
var ___result = await ___scope.Cart.Add(cartId, sku, qty).ConfigureAwait(false);
```
```csharp
var (cartId, sku, qty) = __Req123(__context.Body.Span);
using var __turn = await __CartGrains.EnterAsync(cartId, __token).ConfigureAwait(false);
var ___result = await __turn.Instance.Add(cartId, sku, qty).ConfigureAwait(false);
```

### Additional output

Besides aspects, a writer can add files, diagnostics and disposers through a container-level hook on the base class (`OnContainer(in ContainerDescriptor, contribution view)`), forwarded to the DI `PartialContribution` LSL already uses (`AddSource`, `ReportDiagnostic`, `AddDisposer`). One writer class per side, one mechanism.

### Diagnostics

New ids after SCLSL027 (the highest today, in `ServiceHandlersGenerator.cs`). Add the new ones to `AnalyzerReleases.Unshipped.md`; that file currently stops at SCLSL021 (022-027 are missing, a pre-existing gap outside this work).

- **SCLSL028, error:** a writer threw while generating; names the writer type, the aspect, the operation and the exception. Generation of that container continues without that writer (it's dropped for the rest of the container), but the error stops the build.
- **SCLSL029, error:** a type in an LSL partial assembly derives from a writer base but can't be constructed or bound (e.g. contract mismatch, an aspect hidden with `new`), or a name listed in `LiteSpeedLinkPartials` matches no loaded partial assembly; names the type (or the listed name) and the reason.

Writers on the same aspect compose through `base`; a writer that doesn't call `base` replaces the lower layers on purpose (like not calling `base` in an EF Core visitor). Neither is a diagnostic (my call).

## Proof required (project rule: every plan item ships with a test or POC)

Partials are discovered from every loaded assembly and stay loaded for the life of a test process, so test partials are separated by **project** (my call):

| Project | Loads | Proves |
|---|---|---|
| `LiteSpeedLink.Tests` (existing) | No LSL partial | Byte-for-byte golden test + existing suite |
| `LiteSpeedLink.Partials.Tests` (new) | Well-behaved test partials and a throwing one, each acting only on operations with its own marker attribute | Real loader, generated text, stacking, SCLSL028 |
| `LiteSpeedLink.Partials.MismatchTests` (new, small) | Only a mismatched partial | SCLSL029 (it fires on every container, so it can't share a process) |

1. **Byte-for-byte guarantee (in `LiteSpeedLink.Tests`):** before touching the generators, capture the generated host and client sources for a representative set of existing test sources (all transports, processors, middleware, cache, retries, streams, Memory sync path, async-resolving unit) and commit them; assert the refactored generators produce identical text.
2. **`LiteSpeedLink.Partials.Tests`:**
   - **Real loader:** the project references the DI generator, both LSL generators and a well-behaved test partial **as analyzers**, declares real hosts and clients with marked operations, and runs calls end to end: the host `WriteBeforeCall` code runs (e.g. increments a counter the test checks) and the client uses the connection chosen by `WriteConnectionChoice`. Cover a Memory host (sync path becomes async) and a Tcp host with middleware and retry.
   - **In-memory harness** (a copy of `GeneratorHarness` that also loads the test partials): each `CodeWriter` core-pattern helper emits the right variant in each context (async/sync, inside/outside a lambda, method-shaped/property, sync resolution vs `(await …)`), and an illegal request gives SCLSL028; generated text for each per-operation host aspect, including with middleware (captures, `Self` differing between the handler body and the middleware lambda, never the scope) and retry (before-call outside the loop), an async-resolving unit and a stream; client connection choice in raw, processed and stream methods, async and sync variants, with client middleware, and `__provider` kept when used; two stacked writers on one aspect compose in priority order through `base`; `base` called twice yields the lower layer once (no CS0111); a writer that doesn't call `base` replaces the lower layer; added files, diagnostics and disposers in the output; the throwing writer gives SCLSL028.
3. **`LiteSpeedLink.Partials.MismatchTests`:** a writer built against a different contract gives SCLSL029.
4. The existing suite stays green (231/231 at the time of writing).

## Constraints

- Generators target `net10.0` with `EnforceExtendedAnalyzerRules` (no file I/O in analyzers; RS1035).
- Roslyn symbols must not outlive a generation pass (the incremental cache would hold the whole `Compilation`).
- Generator-only change in the LSL repository; DI isn't touched. Release flow unchanged.
- Keep PLAN.md updated as work progresses (project rule), including rewriting the "Alternativa a Orleans" section to say the add-on plugs in through writers.

## Left to the builder

- The exact boundary encoding of descriptor fields and aspect calls, as long as it binds by name and reflection, and only BCL and Roslyn types cross.
- Exact cut points of each aspect in the existing generators, under the fixed rules above and the golden test.
- Names inside the contract file, as long as the author-facing API is `override` + `base.WriteX(d, w)`.
- A short "Extending the generators" note in README.md pointing at the contract file (my call: add it now).
