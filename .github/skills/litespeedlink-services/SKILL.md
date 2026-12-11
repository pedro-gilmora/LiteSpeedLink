---
name: litespeedlink-services
description: Use when a C# project references SourceCrafter.LiteSpeedLink packages, or when defining an RPC contract (IServiceUnit), a generated host ([ServiceHost]) or client ([ServiceClient]), adding processors, retry, middleware, caching or streams to operations, or fixing SCLSL* diagnostics. Don't decompile the generators or web-search the API: the idioms are here.
---

# LiteSpeedLink: contracts, hosts and clients

Compile-time RPC. A C# interface is the contract; generators emit the host dispatcher and a typed client from it. Host and client must be generated from the **same contract** at compile time: there is no negotiation, versioning or discovery at runtime. Hosts and clients are SourceCrafter.DependencyInjection containers (read skill `sourcecrafter-dependency-injection`). Security and transports: skill `litespeedlink-security`. ASP.NET Core / Generic Host: skill `litespeedlink-hosting`.

## Packages per project

| Project | Packages |
|---|---|
| Contracts (shared) | `SourceCrafter.LiteSpeedLink.Abstractions` |
| Host | `...Server` + `...ServerGenerator` (+ contracts) |
| Client | `...Client` + `...ClientGenerator` (+ contracts) |

```csharp
using SourceCrafter.LiteSpeedLink;                  // IServiceUnit, ServiceHost, ServiceClient, ServiceUnit<T>, TlsMode, processors...
using SourceCrafter.DependencyInjection.Attributes; // ServiceProvider, Singleton, Scoped, Transient, Hosted
```

## Core pattern

```csharp
// Contract (shared project)
public interface IInventory : IServiceUnit
{
    int GetStock([ServerProcessor<NonEmptySku>] string sku);       // validated on the host, before the handler
    ValueTask<bool> ReserveAsync(string sku, int quantity);
    IAsyncEnumerable<string> LowStock(int threshold, CancellationToken token);
}

// Host: one container scope per request, so the handler is usually Scoped
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual)]
[ServiceProvider]
[Singleton<NonEmptySku>]                       // processors live in the container of the side that runs them
[Singleton<StockStore>]
[Scoped<IInventory, InventoryService>]
public partial class InventoryHost;

// Client: the class name must NOT be "<Contract without I>Client" (that's a generated nested type: CS0542)
[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual)]
[ServiceUnit<IInventory>]
[ServiceProvider]
public sealed partial class InventoryRemote;

var listener = InventoryHost.Start(5400, cert, cts.Token);          // TcpListener
await using var remote = new InventoryRemote("localhost", 5400, cert);
int stock = await remote.Inventory.GetStockAsync("APPLE");           // property = contract name without 'I'
bool ok = await remote.Inventory.ReserveAsync("APPLE", 3);           // async members are called as declared
await foreach (var sku in remote.Inventory.LowStock(5, token)) { }   // same signature as the contract
cts.Cancel(); listener.Stop();                                        // shutdown: cancel open requests, stop accepting

// Processor: runs on the side named by the attribute, before the handler; anything but Success short-circuits
public sealed class NonEmptySku : IPipeline<string>
{
    public (ResponseStatus, string) Process(string sku)
        => string.IsNullOrWhiteSpace(sku) ? (ResponseStatus.Failed, sku) : (ResponseStatus.Success, sku.Trim());
}
```

## Generated surface

| Transport | Host start (returns) | Stop | Client ctor |
|---|---|---|---|
| Tcp | `X.Start(port[, cert][, token])` → `TcpListener` | `token` cancel + `Stop()` | `(host, port[, cert])` |
| Quic | `await X.StartAsync(port, cert[, token])` → `QuicListener` | `await DisposeAsync()` | `(host, port, cert)` |
| Udp | `X.Start(port[, token])` → `UdpClient` | `Dispose()` | `(host, port)` |
| Memory / Local | `X.Start(name)` | `Dispose()` / `DisposeAsync()` | `(name)` |

- The certificate parameter exists only when the TLS mode needs one (skill `litespeedlink-security`).
- Clients are `IAsyncDisposable`. Each sync contract member also gets an `*Async` overload with a `CancellationToken`; `out`/`ref` come back as a tuple.
- A handler exception reaches the client as `InvalidOperationException("Execution failed on <remote>: ...")`.
- Tcp/Uds clients resume the callers of one socket read together by default (`ClientContinuations.PerRead`: ~2.4x faster than `Async` at 100 in flight; a blocking caller hands the rest of the read to another pool thread after ~20 ms). `[ServiceClient(..., Continuations = ClientContinuations.Async)]` resumes each caller on its own work item (callers that block for long); `Inline` only when code after `await` never blocks (it runs on the connection reader).

## Operation features (attributes on contract members)

| Feature | Attribute | Notes |
|---|---|---|
| Validate / transform / authorize | `[ServerProcessor<T>]` / `[ClientProcessor<T>]` on a parameter or `[return: ...]` | `T : IPipeline<TIn[, TOut]>` (or `IAsyncPipeline`, `IAsyncValuePipeline`) returning `(ResponseStatus, TOut)`; register `T` in that side's container (**SCLSL013**). Not `Success` short-circuits: server side → the client gets `InvalidOperationException` ("Execution failed on <remote>: REASON: Pipeline 'T' returned Failed."; no custom message); client side → `PipelineRejectedException` before sending. A type-changing chain changes the wire/client signature. |
| Retry on `TimeoutException` | `[ClientRetry(3, 50)]` or `[ServerRetry(3)]` | Handlers must be idempotent. Both on one op: **SCLSL015**. Not on streams (**SCLSL016**). |
| Around the call | `[ClientMiddleware<T>]` / `[ServerMiddleware<T>]` | `T : IMiddleware` (sync ops) / `IAsyncMiddleware` (async ops), registered in the container. |
| Cache | `[ClientCache(ms)]` (typed, skips the network) / `[ServerCache(ms)]` (bytes → bytes, shared by all callers: never cache caller-specific data), `[CacheKey]` on parameters; `[ServerCache(ms, Distributed = true)]` adds an L2 shared by all host instances via the container's `IDistributedCache` | Not on streams, `void`, `out`/`ref` (**SCLSL017**). `Distributed` without a registered `IDistributedCache` is **SCLSL030**; an L2 error counts as a miss. |
| Streams | `IAsyncEnumerable<T>` / `IEnumerable<T>` result, `[Stream(Batch = 16, MaxDelayMs = 1)]` | Take a `CancellationToken` and mark it `[EnumeratorCancellation]` in the implementation. Breaking out of `await foreach` stops the host producer. |
| Large messages | `[MaxMessageSize(bytes)]` | Default 4 MB per request, max 16 MB (**SCLSL023**). |
| Handler that blocks its thread | `[Blocking]` on the operation | Tcp/Uds/Quic/Udp hosts run it on the thread pool after reading its arguments, so it doesn't hold the connection's other requests (one pool thread per call in progress). Unmarked handlers run on the reader until their first `await` (cheapest for short work). No effect on Memory hosts (already on the pool). |
| Big responses / long streams on QUIC | `[DedicatedStream]` | Own QUIC stream instead of the shared pool. |
| Keyed grains | `[Grain]` unit (`Transient<IContract, Impl>`, host `ServiceProvider(exportTransients: true)`), `[GrainKey]` on one parameter per operation, `[Interleave]` on a method | One instance per key, one call at a time per key. The **host** project must reference `SourceCrafter.LiteSpeedLink.Grains` itself (same version, next to `...ServerGenerator`): `build/` and `analyzers/` don't flow through a ProjectReference, and without them `[Grain]` is silently ignored. Contracts projects may reference it too (for the attributes). Turn timeout 30 s: the caller gets `InvalidOperationException` ("Execution failed on <remote>", message "turn not acquired within … ms"), not `TimeoutException`. `[Interleave]` / `Reentrant = true` members skip the turn and run truly in parallel on the thread pool (not Orleans-style single-threaded interleaving): make them thread-safe. Idle eviction 15 min (state lost). Host shutdown waits for running calls (up to the turn timeout) before disposing instances; hosted with `AddLiteSpeedLink`/`UseLiteSpeedLink` this happens inside the app's `StopAsync`, before app services are disposed. Without `[GrainCluster]` or `Replicas` it stays on one host. |
| Persistent grain state (Orleans `IPersistentState<T>`) | `[Grain(Storage = "name")]` + the class implements `IPersistentGrain<TState>`; host registers `[Singleton<IGrainStorage, MemoryGrainStorage>("name")]` (or `RedisGrainStorage` / `PostgresGrainStorage` from `SourceCrafter.LiteSpeedLink.Grains.Storage.Redis` / `.Postgres`, options via `[JsonSetting<RedisGrainStorageOptions>]`) | State is read before the first call of each activation; `State.WriteStateAsync()` saves it. A stale etag throws `GrainStateConflictException`: the call fails, the activation is evicted and the next call rereads; any other failed write/clear also evicts it (saved or not is unknown). `PostgresGrainStorage` keys are capped at 2 KB (`MaxKeyBytes`, `ArgumentException`). `TState` is `[MemoryPackable]`. `Replicas = 1` only. |
| Keyed grains across hosts (Orleans model, the default for a cluster) | `[GrainCluster]` on host **and** client, `[Grain]` (`Replicas = 1`) on the contract; host implements `private partial GrainsSetup ConfigureGrains()` (options from `[JsonSetting<GrainsOptions>("Grains")]`, host certificate and cluster CA); client: `new Link { Grains = GrainsClient.Create(options, clientCert, clusterCa) }` (a client whose units all go to the cluster has no LSL host, port or certificate; one with plain LSL units too keeps `new Link(host, port, ...)`) | One activation per key on the owner host of its partition (rendezvous; next host by rank if it stops answering). Durable state only via `IGrainStorage` + `WriteStateAsync` (etags). Beats Orleans in every parity row. A call the owner doesn't answer within `GrainsOptions.PlacedCallTimeoutMs` (30 s; -1 none) throws `TimeoutException` (may have run, not repeated); an owner that doesn't answer the client's silence probe either (`HostSilenceMs`, 1 s) is dropped after ~2 s and calls in flight fail with `IOException`. The next calls go to the next host by rank. `Start`/`AddLiteSpeedLink` start the grains node; with `ServeAsync` (Kestrel) call `StartGrainsAsync`/`StopGrainsAsync`. `Hosts` in the same order everywhere (Raft id = index + 1). |
| Replicated grains (high availability without a store; opt-in) | `[Grain(Replicas = 3 or 5)]` on the contract, class derives `Grain<TState>`; `[Durable]` for operations that return a value after commit, `[ReadOnly(MaxStalenessMs)]` for reads; `StatePath` required on hosts | Raft per partition. ~3-4x the CPU of a placed write: use only when losing a minority of hosts must not lose state. A hung leader (accepts, never answers) is left ~1.5-2 s after the hang: the router checks a follower after 250 ms without an answer (reads too), and the client's silence watch reopens subscriptions elsewhere. Do not compare with an Orleans silo (no replication there). `Durability`: `LocalLog` (default), `LocalLogSync`, `Memory`; `Replication = Log` needs deterministic handlers (`Clock`, `Random`). Set `ExistingCluster: true` after the first start (a host that lost its disk rejoins as a learner). Host-list changes: same list with higher `Epoch` to `ApplyTopology` on every host and client (or `FollowAsync(new GrainsTopologyFile(path))`); leaving hosts `Removed: true`. Backups: `GrainsSetup.Snapshots` + `RestoreSnapshots` on an empty `StatePath` (see README). Rolling code upgrades: hosts first, then clients; types that change between versions (state, arguments, results, events) need `[MemoryPackable(GenerateType.VersionTolerant)]` from their first release (an old leader can't read state a new one wrote; warning LSLGR037 otherwise); with `Replication = Log` an operation's behavior can't change during a rollout. `[ClientCache]` is rejected on replicated operations (LSLGR014): use `[ReadOnly(MaxStalenessMs)]`. Monitoring: meter `GrainsMetrics.MeterName` (observable only, no per-call cost), `GrainsNode.CheckHealth()` (the generated host's `GrainsNode`; `GrainsHealthStatus` casts to ASP.NET's `HealthStatus`) and optional logs (`GrainsSetup.Logger`, `GrainsClient.Create(..., logger)`); alerts and runbooks in the README. |

## Common mistakes

| Symptom | Fix |
|---|---|
| CS0542 member name equals enclosing type | Rename your client class (e.g. `InventoryRemote`, not `InventoryClient`). |
| CS0246 `ServiceProvider` / `Scoped` | `using SourceCrafter.DependencyInjection.Attributes;` |
| CS0103 `Lifetime` | `using SourceCrafter.DependencyInjection.Constants;` |
| Host and client disagree after a contract change | Rebuild both from the same contract version; ids are hashes of the signatures. |
| **SCLSL026** | Two operations hash to the same id: rename one. |
| **SCLSL027** | Network host without mutual TLS: set `Tls = TlsMode.Mutual`, or `AllowUntrustedPeers = true` only if every peer is trusted. See skill `litespeedlink-security`. |
| **SCLSL024** warning | Tcp host without explicit TLS: see skill `litespeedlink-security`. |
| **SCLSL028** | An LSL partial writer threw while generating: its layer is skipped, the text below it is used and the writer is dropped for the rest of that container. Fix or remove the partial. See the README section "Extending the generators". |
| **SCLSL029** | An opted-in LSL partial writer can't be bound, or a partial listed in `LiteSpeedLinkPartials` isn't loaded. The message gives the reason: no public parameterless constructor, `ContractVersion` mismatch (built against another LiteSpeedLink version), type or assembly failed to load, type not public, its constructor throws, it hides an aspect with `new` instead of `override`, or "listed in LiteSpeedLinkPartials but not loaded" (reference the partial as an analyzer, or remove it from the property). Fix the partial and rebuild it against the same LiteSpeedLink. |
| **SCLSL030** | `[ServerCache(Distributed = true)]` needs `IDistributedCache` in the host's container: `[Singleton<IDistributedCache, T>]` or `[Hosted<IDistributedCache>]` (Kestrel/IHost services). |
| Validation inside the handler body | Use `[ServerProcessor<T>]` so it runs before the handler (and before any `[ServerCache]` lookup). |
| **LSLGR001** | A grain operation must have exactly one `[GrainKey]` parameter. |
| **LSLGR002** | All operations of a grain unit must use the same `[GrainKey]` type. |
| **LSLGR003** | "Grain unit must be registered Transient and exposed by the container": register it `Transient` (`Transient<IContract, Impl>`) and set `[ServiceProvider(exportTransients: true)]` on the host (also reported for a Transient the container doesn't expose). |
| **LSLGR004** | Grain units registered with an async factory aren't supported yet: use a plain constructor. |
| **LSLGR005** | The `[GrainKey]` parameter must travel on the wire: not a `CancellationToken`, `[Service]` or `out` parameter. |
| **LSLGR006** | `IdleTimeoutMs` and `TurnTimeoutMs` on `[Grain]` must be positive. |
| **LSLGR007** | The `[GrainKey]` type needs value equality: a value type, `string`, a record, or a class implementing `IEquatable<Self>`. A plain class key would create a new instance on every call. |
| **LSLGR021** | `Storage` on a replicated grain (`Replicas` 3 or 5): replicated state lives in the cluster; drop `Storage`. |
| **LSLGR022** | Persistent grain: set `[Grain(Storage = "name")]` **and** implement `IPersistentGrain<TState>` exactly once, or neither. |
| **LSLGR023** | The persistent state type must be `[MemoryPackable]` with a parameterless constructor. |
| **LSLGR024** | Register exactly one `Singleton` `IGrainStorage` with the `Storage` key on the host container, resolved synchronously: `[Singleton<IGrainStorage, MemoryGrainStorage>("name")]`. |
