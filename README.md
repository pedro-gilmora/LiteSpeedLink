# LiteSpeedLink

Compile-time, contract-first RPC for .NET 11. A C# interface is the contract; Roslyn source generators emit the host dispatcher and the typed client from it. Everything known at compile time (operation id, wire shape, transport, processors, retry, stream batching) is decided by the generator, so the hot path has no reflection, no runtime negotiation and no per-call delegates.

Client and host are meant to be generated from the **same contract**. They are not general-purpose, runtime-agnostic endpoints: there is no protocol negotiation, version handshake or discovery.

## Features

| Area | What you get |
|---|---|
| Transports | `Memory` (shared memory, same machine; Windows only: .NET has named shared memory nowhere else), `Udp`, `Tcp` (optional TLS/mTLS), `Quic` (needs `libmsquic` on Linux, as any .NET QUIC app), `Local` (Memory on Windows, Unix domain sockets elsewhere, picked at compile time) |
| Contracts | `interface IX : IServiceUnit`; sync, `Task`, `ValueTask`, `ref`/`out`, `CancellationToken`, `IEnumerable<T>`/`IAsyncEnumerable<T>` streams |
| Serialization | MemoryPack; primitives, `string`, enums and `[MemoryPackable]` types are written/read with per-operation readers/writers emitted by the generator |
| DI | Hosts and clients are SourceCrafter.DependencyInjection containers (`[ServiceProvider]`, `[Singleton<>]`, `[Scoped<>]`, `[Transient<>]`) |
| Processors | `[ClientProcessor<T>]` / `[ServerProcessor<T>]` on parameters and return values: validation, auth, transformation, inlined |
| Retry | `[ClientRetry]` / `[ServerRetry]`: inline loop on `TimeoutException`, no allocations |
| Middleware | `[ClientMiddleware<T>]` / `[ServerMiddleware<T>]`: sync/async wrappers around the call, static `next` lambdas, no closures |
| Cache | `[ClientCache]` (typed, no transport on hit, shared in-flight requests) / `[ServerCache]` (request bytes -> response bytes), `[CacheKey]` |
| Streams | `[Stream(Batch, MaxDelayMs)]` batching policy baked into the host as constants |
| QUIC | pooled multiplexed streams for unary and stream calls; `[DedicatedStream]` for large responses, long streams or subscriptions (its own QUIC stream, but it still holds part of the connection's request budget while it runs; see *Bytes in flight per connection*) |
| Diagnostics | `SCLSL0xx` compile-time errors/warnings for misuse (see below) |
| Agent skills | Every package ships [agent skills](https://agentskills.io) under `skills/` (also in [`.github/skills`](.github/skills)): `litespeedlink-services`, `litespeedlink-hosting`, `litespeedlink-security`, so coding agents use the library without reverse-engineering it |

## Quick start

### 1. Contract

```csharp
using SourceCrafter.LiteSpeedLink;

public interface IAuth : IServiceUnit
{
	ValueTask<bool> TryAuthAsync(string user, string password);

	[return: ClientProcessor<Exclaim>]
	string Greet([ServerProcessor<TrimName>] string name);

	bool TryGet(int key, out string value);

	[ClientRetry(3, 50)] int Hit(int n);
}
```

### 2. Host

```csharp
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]   // plaintext on localhost; see Security
[ServiceProvider]
[Singleton<TrimName>]
[Scoped<IAuth, AuthService>]
public partial class TcpTextService;

using var host = TcpTextService.Start(5102);
```

### 3. Client

```csharp
[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.None)]
[ServiceUnit<IAuth>]
[ServiceProvider]
[Singleton<Exclaim>]
public sealed partial class TcpTextServiceClient;

var auth = new TcpTextServiceClient("localhost", 5102).Auth;
var greeting = await auth.GreetAsync("  pedro  ");
```

Each transport exposes its own entry points:

| Transport | Host | Client |
|---|---|---|
| Memory | `X.Start(name)` | `new XClient(name)` |
| Udp | `X.Start(port)` | `new XClient(host, port)` |
| Tcp | `X.Start(port, cert)` | `new XClient(host, port, cert)` |
| Quic | `await X.StartAsync(port, cert)` | `new XClient(host, port, cert)` |
| Local | `X.Start(name)` | `new XClient(name)` |

The client implements the contract (sync members over network transports are sync-over-async) and adds `*Async` overloads with an optional `CancellationToken`. Async overloads return `out`/`ref` values in a tuple.

On Tcp/Uds every call shares one connection reader. `[ServiceClient(..., Continuations = ...)]` fixes at compile time where awaiting callers resume when their response arrives:

| `Continuations` | Callers resume | When to use |
|---|---|---|
| `PerRead` (default) | the responses of one socket read in a single work item, in turn | many concurrent calls (100 in flight: ~2.4x faster than `Async`). If a caller blocks, another pool thread takes over the rest of that read (after ~20 ms); the reader keeps reading |
| `Async` | each on its own thread-pool work item | callers that block after `await` for long: a blocking caller only delays itself |
| `Inline` | on the connection reader | only if code after `await` never blocks: a blocking caller stalls every response on the connection |

### Hosting in an app

Any .NET host (`IHost`: Generic Host, Worker Service, ASP.NET Core) can run a generated host as a hosted service, on any transport. Reference `SourceCrafter.LiteSpeedLink.Hosting`:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddLiteSpeedLink(new ChatServer.Endpoint { Port = 5310 });
```

- The host is a singleton of the app with `HostServices` set to the app's services, so its `[Hosted<T>]` registrations resolve from them.
- It starts listening with the app, stops on `ApplicationStopping`, and stops listening when the app stops.
- `Endpoint` is generated per host. Whatever the transport and TLS mode need is `required` (`Port` or `Name`, plus `Certificate` when TLS requires one), so a missing value is a compile error.
- With `[JsonSetting<RemoteOptions|LocalOptions>("Section")]`, `Port`/`Name` become optional. At startup they're read from the app's configuration (`Section:Port`/`Section:Name`) if loaded, otherwise from the container's own settings. An invalid value fails the app's start.

On Kestrel, `builder.WebHost.UseLiteSpeedLink<THost>(port, cert)` (`SourceCrafter.LiteSpeedLink.Kestrel`) serves Kestrel's own connections without HTTP. It takes Kestrel's configuration instead of its own:
- TLS goes through Kestrel's HTTPS adapter, starting from `ConfigureHttpsDefaults` (certificate, handshake timeout), with the host's compile-time `Tls`/`Check`/`MinTls` (the protocols always come from `MinTls`, see [TLS versions](#tls-versions)).
- The connection cap is `Limits.MaxConcurrentConnections`.
- The timeout for a half-received message is `Limits.RequestHeadersTimeout`.
- Connections end when the client closes or when Kestrel asks them to close at shutdown.

### Security

TLS is fixed at compile time on `[ServiceHost]`/`[ServiceClient]`. The generator emits the exact certificate parameter and the validation code, so nothing about TLS is decided at runtime, and the TLS options are built once per server or client, not per connection.

```csharp
[ServiceHost(ServiceConnectionType.Quic, Tls = TlsMode.Mutual, Check = CertificateCheck.Pinned)]
```

| `Tls` | Effect |
|---|---|
| `Default` | Tcp: mutual TLS when a certificate is passed, plaintext otherwise (so a host needs `AllowUntrustedPeers`, SCLSL027). Quic: `Mutual` |
| `None` | No TLS and no certificate parameter. Not allowed on Quic (SCLSL022). Needs `AllowUntrustedPeers` (SCLSL027) |
| `Server` | Only the host presents a certificate; the client validates it. Needs `AllowUntrustedPeers` (SCLSL027) |
| `Mutual` | Both ends present and validate a certificate |

| `Check` | Remote certificate accepted when |
|---|---|
| `Pinned` (default) | it is exactly the configured certificate (SHA-256), whatever its chain |
| `Chain` | it has a valid chain (trusted CA) and, on the client, matches the host name |
| `ChainOrPinned` | it has a valid chain, or it is exactly the configured certificate (SHA-256) |

On the client, `cert` is the pin and, with `Mutual`, also the client certificate. With `Server` + `Chain`, the client takes no certificate. Tcp clients with `Chain` or `ChainOrPinned` also take an optional `X509ChainPolicy? chainPolicy`: with `TrustMode = CustomRootTrust` and your CA in `CustomTrustStore`, the chain is checked against that CA instead of the machine store. Each Tcp (re)connection bounds connect + TLS handshake by `connectTimeoutMs` (default `TcpConnection.DefaultConnectTimeoutMs`, 10 s, the same as the host's handshake timeout; set it with `AsTcpConnection`/`new TcpConnection`, generated clients use the default) and throws `TimeoutException` when it expires; disposing a connection aborts a connect or handshake in progress.

`Pinned` is the default because, on a `Mutual` host, `Chain` accepts a client certificate issued by any CA the machine trusts, public CAs included, so it only authenticates peers if the machine trusts nothing but your own CA.

#### TLS versions

Tcp hosts and clients, Kestrel and the grains peer port offer TLS 1.2 and 1.3; TLS 1.0 and 1.1 are never offered, even where the OS still allows them. The handshake picks the highest version both ends have, and TLS 1.3's downgrade protection stops anyone in between from forcing 1.2. Quic is always TLS 1.3.

| One end runs on | Highest version |
|---|---|
| Windows 11, Windows Server 2022 or later | 1.3 |
| Linux (OpenSSL 1.1.1 or later) | 1.3 |
| Windows 10, Windows Server 2019 | 1.2 |
| macOS, as a host | 1.2 (.NET has no server-side TLS 1.3 on macOS) |
| macOS, as a client | 1.2; 1.3 only with .NET's opt-in `System.Net.Security.UseNetworkFramework` switch |

`MinTls = TlsVersion.Tls13` on `[ServiceHost]`/`[ServiceClient]` offers TLS 1.3 only, so an end limited to 1.2 can't connect. Like `Tls` and `Check`, it is fixed at compile time; the grains peer port has no such setting and keeps 1.2 and 1.3.

```csharp
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual, MinTls = TlsVersion.Tls13)]
```

The fallback to 1.2 was tested with one end forced to 1.2 on Windows 11 and Linux, not on Windows 10 or Windows Server 2019 themselves.

Hosts bound what one peer can hold:
- **Tcp, Uds and Quic:** at most 1024 simultaneous connections (`maxConnections`); further connections wait in the OS backlog (Quic: MsQuic's accept queue, then refused).
- **Tcp, Quic and Kestrel:** at most 64 connections per remote address (`maxConnectionsPerAddress`, 1/16 of the global cap). IPv6 counts per /64 prefix. Extra connections from that address are closed as soon as they're accepted (before any TLS handshake on Kestrel; on Quic, once accepted and before any stream), so filling the server takes at least 16 addresses.
- **Tcp TLS:** the handshake must finish within 10 s.
- **Tcp and Uds:** a half-received message is closed after 30 s without new bytes, or once it falls below a minimum data rate (240 B/s after a 5 s grace period, like Kestrel's `MinRequestBodyDataRate`). The rate is measured on the bytes that actually arrived, but the body buffer is reserved at its announced size when the message starts (one allocation, the fastest path for large bodies): a peer that keeps exactly to the minimum rate holds that buffer for size ÷ 240 B/s (4 MB: about 4 h 51 min). The per-connection budget, the connection caps and mutual TLS bound that; a host with `AllowUntrustedPeers` should keep `maxConnections` and `[MaxMessageSize]` as low as its traffic allows.
- **Tcp and Uds:** a connection with nothing in flight (no pending request, no open stream, no partial message) for 130 s (`idleTimeoutMs`, like Kestrel's `KeepAliveTimeout`, and below the 4–6 min after which load balancers and NATs drop idle flows silently) is closed. Before closing, the host sends a 5-byte close frame (`[len=4][id=0]`, like HTTP/2's GOAWAY). That frame is sent once per closed connection and costs nothing per call.
- **Clients:** the close frame means "nothing you still have pending was processed", so the generated client opens a new connection and retries those calls transparently (up to 3 times), streams included as long as they haven't received an item yet. A connection that was already closed is replaced on the next call. The Quic client does the same when its connection is lost.
- **Kestrel:** the same limits come from Kestrel's configuration (`MaxConcurrentConnections`, `RequestHeadersTimeout`, `MinRequestBodyDataRate`, `KeepAliveTimeout`, the HTTPS handshake timeout).
- **Quic:** at most 256 streams per connection. Every stream has the same read deadline (30 s without new bytes, 240 B/s minimum rate after a 5 s grace period), including the wait for its first bytes, so a stream that's opened and left idle doesn't hold one of the 256.

Message size and memory per connection:
- **Request bodies:** up to 4 MB by default (like gRPC). A contract operation that needs more declares it at compile time:
  ```csharp
  [MaxMessageSize(8 * 1024 * 1024)]   // only this operation (protocol ceiling: 16 MB)
  int Upload(byte[] data);
  ```
  The generated client rejects an oversized request before sending it (only that call fails). The host checks the limit as soon as it has read the operation id, before holding the body, and closes the connection. On Kestrel, `Limits.MaxRequestBodySize` also caps it.
- **Blocking operations:** on Tcp, Uds, Quic and Udp a handler runs on the connection's reader until its first `await`, which is the cheapest path for short operations. One that blocks its thread (synchronous I/O, waits, long CPU work) would hold every other request on that connection. Mark it so the generated host runs it on the thread pool once its arguments are read (each call in progress takes a pool thread; Memory hosts already run every request on the thread pool, so the mark changes nothing there):
  ```csharp
  [Blocking]
  Report Build(int id);
  ```
- **Bytes in flight per connection:** at most 4 MB of request bodies (`maxBufferedBytes`), like HTTP/2's connection window. Beyond that the host stops reading the connection until earlier requests finish; the client just waits. A connection with nothing in flight always accepts its next request, so a single message larger than the budget still goes through. On Quic the 4 MB budget covers the whole connection and is served in arrival order; every request in progress (streams and `[DedicatedStream]` included) also holds 16 KB of it until it ends, so with many long-lived streams open (e.g. 100 subscriptions hold 1.6 MB) a large upload waits until enough of them finish, and the requests behind it on that connection wait too. Put uploads and long-lived subscriptions on separate connections.
- Bodies are copied into their final buffer as they arrive, so the transport never holds a whole message.

A request id that repeats while its stream is still running is rejected.

These limits bound what one peer holds, but a peer that keeps sending valid requests is never idle: without authentication it can still keep up to 64 connections per address open. Only mutual TLS stops unknown peers from connecting at all.

**Network hosts must authenticate their peers.** Requests are deserialized with [MemoryPack](https://github.com/Cysharp/MemoryPack), which its authors recommend for trusted data only, not for input from untrusted parties. So a Tcp, Quic or Udp host whose peers aren't guaranteed to be mutually authenticated at compile time (Tcp with `Default`, `None` or `Server`; Quic with `Server`; any Udp host) is error **SCLSL027**. Set `Tls = TlsMode.Mutual`, or state that every peer that can reach the host is trusted (private network, local tests):
```csharp
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.None, AllowUntrustedPeers = true)]
```
With the opt-out, a Tcp host left on `Tls = TlsMode.Default` still gets warning SCLSL024, because it runs in plaintext when started without a certificate: set `Server` to require TLS, or `None` to state that plaintext is intended.

`Local` outside Windows puts its socket in a directory only its user can use: `$XDG_RUNTIME_DIR`; otherwise `/var/run/lsl` for root, or `~/.lsl` with mode 0700 for anyone else (never the shared `/tmp`, where another user could create or swap the path). Startup fails if that directory is a link or belongs to another user.

`Memory` (and `Local` on Windows) uses named shared memory in the session with default security, so only processes of the same user can open it. Even so, nothing a peer writes into the rings is trusted: their layout and node offsets are checked against the local mapping, message lengths are capped at 16 MB (64 MB of partial messages per endpoint), and a malformed message is dropped without stopping the reader.

**Udp has no authentication, and replies go to the source address of the request, which can be spoofed**, so a host could be used to reflect traffic at someone else. That's why every Udp host needs `AllowUntrustedPeers = true` (SCLSL027). Like QUIC before it validates an address (RFC 9000 §8.1, also recommended for CoAP in RFC 9175), a host never sends more than 3× the bytes it received for a request, counted on the wire (IP and UDP headers included):
```csharp
[ServiceHost(ServiceConnectionType.Udp, AllowUntrustedPeers = true)]                        // 3× (default)
[ServiceHost(ServiceConnectionType.Udp, AllowUntrustedPeers = true, MaxAmplification = 0)]  // no limit: trusted networks only
```
A reply that doesn't fit isn't sent. The host sends a 5-byte `TooLarge` notice instead (its cost is reserved up front, so it always fits), and the call fails at once with an `InvalidOperationException` instead of waiting for a timeout. A stream that runs over stops at that point. A negative value is **SCLSL025**. Use Tcp or Quic for large replies to untrusted peers.

## Processors

A processor is a service registered in the DI container of the side that runs it, implementing one of:

```csharp
IPipeline<T> / IPipeline<TIn, TOut>                   // (ResponseStatus, TOut) Process(TIn input)
IAsyncPipeline<T> / IAsyncPipeline<TIn, TOut>         // Task<(ResponseStatus, TOut)>
IAsyncValuePipeline<T> / IAsyncValuePipeline<TIn, TOut>  // ValueTask<(ResponseStatus, TOut)>
```

- `[ClientProcessor<T>]` runs on the client, `[ServerProcessor<T>]` on the host. Attach both to run on both sides.
- On a **parameter** it runs before the call (outgoing); on the **return value** (`[return: ...]`) it runs after (incoming).
- Several processors on the same target run in declaration order; the generator checks that each output type feeds the next (`TIn` -> `TOut`).
- A status other than `Success` short-circuits: the host answers `Failed` without running the handler; the client throws `PipelineRejectedException`.
- Type-changing chains change the public signature: e.g. `[ServerProcessor<ParseInt>] int n` makes the wire and the client parameter a `string`.

```csharp
public sealed class TrimName : IPipeline<string>
{
	public (ResponseStatus, string) Process(string input) => (ResponseStatus.Success, input.Trim());
}
```

## Retry

```csharp
[ClientRetry(attempts: 3, intervalMs: 50)] int Hit(int n);   // around the transport call
[ServerRetry(3)] Task<string> FetchAsync(string key);        // around the handler invocation
```

- The generator emits an inline `for` loop around **only** the call: no structs, delegates or allocations per operation. Processors run once, outside the loop.
- Retries only on `TimeoutException` (the transport's per-call deadline), never after the caller cancelled. `intervalMs` is a fixed pause between attempts.
- Handlers must be idempotent: a lost response means the handler already ran.
- Both attributes on one operation emit **SCLSL015**: attempts (and worst-case latency) multiply.
- Positional and named arguments are both accepted.
- Works the same on operations without a result (`void`, `Task`, `ValueTask`).

## Middleware

```csharp
public interface IMiddleware      { TRes Invoke<TState, TRes>(TState state, Func<TState, TRes> next); }
public interface IAsyncMiddleware { ValueTask<TRes> InvokeAsync<TState, TRes>(TState state, Func<TState, CancellationToken, ValueTask<TRes>> next, CancellationToken token); }

[ServerMiddleware<Timing>] Task<string> QuoteAsync(string token, int sku);
```

- Registered in the DI container of the side that runs it; must implement `IMiddleware` (sync operations) and/or `IAsyncMiddleware` (async operations) implicitly and publicly, otherwise **SCLSL020**.
- Wraps **only** the call (transport on the client, handler on the host). Processors and cache stay outside; retry stays inside, so a middleware runs once per request however many attempts there are.
- Several middlewares run in declaration order, the first one outermost.
- `next` is a generated `static` lambda (cached delegate) and `state` carries everything it needs: no closures or per-layer structs. An async middleware that awaits should use `PoolingAsyncValueTaskMethodBuilder`; one that only forwards should return `next(state, token)` without `async`.
- Operations without a result are wrapped too; the generator passes a placeholder `bool` result through the middleware.
- Ignored on streams (**SCLSL021**).

## Cache

```csharp
[ClientCache(60_000)] Task<string> QuoteAsync(string token, int sku);      // typed, per argument key
[ServerCache(60_000, capacity: 256)] Task<Order> GetAsync([CacheKey] int id, string trace);
```

- `[ClientCache(durationMs, capacity)]`: the final result (after return processors) is stored by the argument key. A hit skips the transport, processors, middlewares and the host; identical concurrent requests share one in-flight call. Only `Success` is cached.
- `[ServerCache(durationMs, capacity)]`: request bytes -> processed response bytes, shared across connections. Parameter processors (e.g. authorization) run before the lookup; a hit skips deserialization, DI, middlewares, handler and serialization. Do not cache anything that depends on the caller.
- `[ServerCache(..., Distributed = true)]` adds a second level shared by every instance of the host, through the `IDistributedCache` registered in the host's container (Redis, SQL Server, ...; a build error, **SCLSL030**, if it isn't). Only the single-flight leader of an L1 miss reads L2; on an L2 miss it runs the handler and awaits the write of the same bytes, with the same TTL, before replying. An L2 error counts as a miss: the call still answers. Key: `lsl:{operation id}:{SHA-256 of the key bytes}` (with `[CacheKey]`, the bytes of the typed key). It pays one L2 round trip per L1 miss, so it only helps with several instances behind a balancer. Single-flight is per instance, and a response can be up to two TTLs old (L1 + L2).

```csharp
[ServerCache(60_000, Distributed = true)] int Stock(int sku);

[ServiceHost]
[ServiceProvider]
[Singleton<IDistributedCache, MyRedisCache>]   // or [Hosted<IDistributedCache>] from the app's IHost
[Scoped<IStock, StockImpl>]
public partial class StockHost;
```
- `[CacheKey]` on parameters, or with member paths (`nameof(order.Customer.Region)`), narrows the key; without it every payload parameter is part of the key.
- Ignored on streams, operations without a result and `out`/`ref` (**SCLSL017**). Details in [docs/CacheProposal.md](docs/CacheProposal.md).

- `SignedDistributedCache` is an opt-in decorator for an L2 store that is not fully trusted (anyone who can write to Redis or the SQL table). It stores `HMAC-SHA256 ‖ value` per entry, with a per-entry key derived from the cache key and a host key of at least 32 bytes that never goes into the store. Every instance that shares this L2 must use the same key (with different keys each one misses the others' entries and overwrites them), and enabling the decorator turns existing unsigned entries into a one-time miss. A forged or tampered value, or a valid entry moved to another key, is a miss: the handler runs and overwrites it. It gives integrity, not freshness: someone who can write to the store can put back an older genuine value of the same key, and the store's expiry is not signed. The generated host is unchanged; register the decorator as the app's `IDistributedCache` and resolve it with `[Hosted<IDistributedCache>]`:

```csharp
services.AddSingleton<IDistributedCache>(sp => new SignedDistributedCache(redis, key));  // key: >= 32 bytes, from a secret store

[ServerCache(60_000, Distributed = true)] int Stock(int sku);

[ServiceHost]
[ServiceProvider]
[Hosted<IDistributedCache>]
[Scoped<IStock, StockImpl>]
public partial class StockHost;
```

Measured cost of the signed decorator per L2 operation (.NET 11; the second figure is bytes allocated):

| Value | Get | Set |
|---|---|---|
| 4 B | 709 ns / 32 B | 556 ns / 64 B |
| 1 KB | 1.14 µs / 1 KB | 942 ns / 1080 B |
| 64 KB | 32.9 µs | 32.4 µs |
| 1 MB | 578 µs | 572 µs |

Unsigned `Get` takes 5–33 ns and allocates 0 B. Signing adds 32 bytes stored per entry.

## Putting it together

[`LiteSpeedLink/ComplexSample.cs`](LiteSpeedLink/ComplexSample.cs) combines everything on one contract, and `Program.cs` checks it at run time:

```csharp
public interface IQuotes : IServiceUnit
{
	[ClientCache(60_000)]
	[ServerRetry(3)]
	[ServerMiddleware<Timing>]
	Task<string> QuoteAsync([ServerProcessor<ResolveCustomer>] Customer customer, int sku);

	[ServerRetry(3)]
	[ServerMiddleware<Timing>]
	void Reserve([ServerProcessor<ResolveCustomer>] Customer customer, int sku);
}
```

Order for one call: client cache -> (miss) transport -> async server processor `ResolveCustomer` (`string` token -> `Customer`, once) -> `Timing` middleware (once) -> retry loop -> handler. The client signature is `QuoteAsync(string customer, int sku)` because the processor changes the wire type. An unknown token is rejected by the processor before the middleware and the handler run.

## Streams

```csharp
public interface IStreams : IServiceUnit
{
	IEnumerable<int> Range(int count);
	[Stream(Batch = 16, MaxDelayMs = 1)] IAsyncEnumerable<int> Ticks(int count);
}
```

- Sync contracts get an extra `*Async` overload on the client that returns `IAsyncEnumerable<T>`.
- Streams are batched by default: a frame is sent at 32 KB or when the producer is about to wait, so fast producers send few frames and slow ones are never held back. The host has no batching option.
- `[Stream]` overrides that per operation as compile-time constants: `Batch` items per frame (`0` = one per frame), `MaxDelayMs` to flush an incomplete batch. Rationale and measurements: `docs/PerformanceMemoryEnhancements.md` (point 7).
- Leaving an enumeration early (`break`, cancellation) stops the host producer on every transport. TCP/UDS send a 5-byte `[len=4][corrId]` frame only when a stream is abandoned; no cost on streams that finish.
- **Retry is not applied to streams** (SCLSL016): a failure happens mid-enumeration and replaying would resend items the consumer already received. Resuming would need a checkpoint in the contract.
- **Return processors are not applied to streams** (SCLSL012): processing would mean unpacking and repacking every item. Process items inside the handler or on the consumer instead. Parameter processors are still fine.

## Wire format

Only what the transport needs, decided at compile time:

| Transport | Request | Response |
|---|---|---|
| Tcp, Uds, Kestrel, pooled Quic stream | `[len][corrId:4][opId:4][body]` | `[len][corrId:4][status:1][body]` |
| Dedicated Quic stream (`[DedicatedStream]`, `unaryStreams: 0`) | `[opId:4][body]` + end of stream | unary success: `[status:1][body]` + end of stream; stream items and errors: `[len][status:1][body]` |
| Udp (one datagram per message) | `[corrId:4][opId:4][body]` | `[corrId:4][status:1][body]` |

- `len` takes 1 byte below 128, 2 below 16 KB and 4 above (LEB128). The writer shortens it in place: the frame is written into memory it has not committed yet and the body (at most 16 KB) moves back to the shorter length. A body that doesn't fit in that memory keeps the 4-byte form.
- `opId` is a 32-bit FNV-1a hash of the operation's signature, the same on client and host; two operations of a host that collide don't compile (**SCLSL026**).
- `body` is MemoryPack.

## Diagnostics

| Id | Severity | Meaning |
|---|---|---|
| SCLSL000 | Error | Unexpected generator failure |
| SCLSL010 | Error | Processor type is not a pipeline |
| SCLSL011 | Error | Pipeline chain type mismatch |
| SCLSL012 | Error | Processor not supported here (`out` parameter input, streamed result, return processor without return value) |
| SCLSL013 | Error | Pipeline is not registered in the container |
| SCLSL014 | Error | Pipeline must be implemented implicitly |
| SCLSL015 | Warning | Retry on both client and server |
| SCLSL016 | Warning | Retry ignored on streams |
| SCLSL017 | Warning | Cache ignored (stream, no result, `out`/`ref`) |
| SCLSL018 | Info | Cache key falls back to bytes |
| SCLSL019 | Error | Invalid cache key |
| SCLSL020 | Error | Invalid middleware |
| SCLSL021 | Warning | Middleware ignored on streams |
| SCLSL022 | Error | QUIC with `Tls = TlsMode.None` (QUIC always encrypts) |
| SCLSL023 | Error | `[MaxMessageSize]` outside 1 byte – 16 MB (the protocol limit) |
| SCLSL024 | Warning | Tcp host with `Tls = TlsMode.Default`: plaintext and unauthenticated when started without a certificate |
| SCLSL025 | Error | Udp host with a negative `MaxAmplification` |
| SCLSL026 | Error | Two operations of a host hash to the same 32-bit operation id: rename one |
| SCLSL028 | Error | An LSL partial writer threw while generating: its layer is skipped and the writer is dropped for the rest of that container |
| SCLSL029 | Error | An opted-in LSL partial writer can't be bound, or a partial listed in `LiteSpeedLinkPartials` isn't loaded: the message gives the reason (see "Extending the generators") |
| SCLSL030 | Error | `[ServerCache(Distributed = true)]` without an `IDistributedCache` registered in the host's container |

## Extending the generators

An **LSL partial** plugs writer classes into LiteSpeedLink's own generation, the same way SourceCrafter.DependencyInjection partials plug into DI. A partial is an analyzer assembly whose name starts with `SourceCrafter.LiteSpeedLink.Partial` (for example `SourceCrafter.LiteSpeedLink.Partial.Grains`), referenced as an analyzer. It holds public, non-abstract writers with a parameterless constructor, deriving from `LslHostWriter` (host) or `LslClientWriter` (client).

Each virtual `Write…` method is one aspect of the generated code (for example `WriteBeforeCall`, `WriteResolution`, `WriteResponse` on the host; `WriteConnectionChoice`, `WriteCallShape` on the client). Follow the EF Core visitor style: override the aspect, call `base.WriteX(...)` to get what the layer below writes (another partial, or LiteSpeedLink itself), and skip the call to replace it:

```csharp
public sealed class TraceHostWriter : LslHostWriter
{
	public override void WriteBeforeCall(in OperationDescriptor op, CodeWriter w)
	{
		base.WriteBeforeCall(op, w);
		w.Line($"System.Console.WriteLine(\"{op.MethodName}\");");
	}
}
```

Partials are **opt-in per compilation**: a partial applies only when its assembly name is listed in the `LiteSpeedLinkPartials` MSBuild property (`;` or `,` separated). The partial's own build props append it (keeping any partial another package already listed), and it must be made visible to the compiler:

```xml
<PropertyGroup>
	<LiteSpeedLinkPartials>$(LiteSpeedLinkPartials);SourceCrafter.LiteSpeedLink.Partial.Grains</LiteSpeedLinkPartials>
</PropertyGroup>
<ItemGroup>
	<CompilerVisibleProperty Include="LiteSpeedLinkPartials" />
</ItemGroup>
```

Opt-in exists because the compiler server and the IDE share one process across projects: a partial loaded by one project must not change another.

- **SCLSL028** (Error): a writer threw while generating. Its layer is skipped, the text below it is used, and the writer is dropped for the rest of that container.
- **SCLSL029** (Error): an opted-in writer can't be bound, or a name listed in `LiteSpeedLinkPartials` matches no loaded partial assembly. The message gives the reason: no public parameterless constructor, built against another LiteSpeedLink version (`ContractVersion`), the type or its assembly failed to load, the type isn't public, its constructor throws, it hides an aspect with `new` instead of `override`, or the partial is listed in `LiteSpeedLinkPartials` but not loaded (not referenced as an analyzer). It is reported on every container.

The writer API (`LslWriterBase`, `LslHostWriter`, `LslClientWriter`, `CodeWriter`, the descriptors) is the contract source in [`SourceCrafter.LiteSpeedLink.Helpers/Interop/`](SourceCrafter.LiteSpeedLink.Helpers/Interop/): `LslWriters.cs`, `LslCodeWriter.cs`, `LslPartialDescriptors.cs`. Design: [docs/superpowers/specs/2026-11-25-lsl-generator-partials-design.md](docs/superpowers/specs/2026-11-25-lsl-generator-partials-design.md).

## Grains (keyed instances)

Each key gets its own handler instance, with one call at a time per key. Package `SourceCrafter.LiteSpeedLink.Grains`; its props turn on the partial that generates the per-key code.
The **host** project must reference the package itself (next to `...ServerGenerator`, same version): `build/` and `analyzers/` don't flow through a ProjectReference, and without them `[Grain]` is silently ignored. Contracts projects may reference it too, for the attributes.

```csharp
public interface ICounter : IServiceUnit
{
	ValueTask Add([GrainKey] long id, int n);
	int Get([GrainKey] long id);
	[Interleave] int Peek([GrainKey] long id);
}

[Grain] sealed class Counter : ICounter { /* state per key */ }

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual), ServiceProvider(exportTransients: true), Transient<ICounter, Counter>]
partial class CounterHost;
```

- **Registration:** `Transient` is required and the host needs `exportTransients: true`; the table keeps one instance per key. Any other lifetime, or a Transient the container doesn't expose, is LSLGR003: "must be registered Transient and exposed by the container ([ServiceProvider(exportTransients: true)])". Callers keep using `ICounter`.
- **Keys:** exactly one `[GrainKey]` parameter per operation (LSLGR001), same type across the unit (LSLGR002), travelling on the wire (LSLGR005). The key type needs value equality (LSLGR007): a value type, `string`, a record, or a class implementing `IEquatable<Self>`; a plain class would create a new instance per call. It must also be serializable by MemoryPack (e.g. `long`, `string`, `Guid`, record struct); tests cover only `long` and `string` end to end.
- **Turns:** `[Interleave]` on a contract method or `Reentrant = true` on `[Grain]` skips the turn; a stream holds it for its whole enumeration. Calls that skip the turn run truly in parallel on the thread pool (not Orleans' single-threaded interleaving): those members must be thread-safe against each other and against the turn holder.
- **Timeouts:** a call waiting longer than `TurnTimeoutMs` (30 s) fails on the host. The caller gets `InvalidOperationException("Execution failed on …")` whose message contains "turn not acquired within … ms", not `TimeoutException`. A grain calling itself waits for that timeout (no self-call detection in P1).
- **Eviction:** an instance idle for `IdleTimeoutMs` on `[Grain]` (default 15 min) is disposed and its in-memory state is lost.
- **Shutdown:** disposing the host rejects new grain calls and waits for the running ones (up to `TurnTimeoutMs`) before disposing each instance. Hosted in an app (`AddLiteSpeedLink` or Kestrel's `UseLiteSpeedLink`), this happens inside the app's `StopAsync`, before the app disposes the services those calls may be using.
- **Persistent state** (like Orleans `IPersistentState<T>`): `[Grain(Storage = "name")]` plus `IPersistentGrain<TState>` on the class; the host container registers a `Singleton` `IGrainStorage` with that key. The state is read before the first call of each activation, and the grain saves it with `State.WriteStateAsync()`. A write with a stale etag (another activation of the same key wrote first) throws `GrainStateConflictException`; the activation is evicted and the next call rereads. Any other failed write or clear (store down, timeout) evicts it too: whether it was saved is unknown, so the next call rereads the store instead of keeping the failed call's changes in memory. Stores: `MemoryGrainStorage`, `SourceCrafter.LiteSpeedLink.Grains.Storage.Redis` and `...Storage.Postgres` (keys up to `PostgresGrainStorage.MaxKeyBytes`, 2 KB: the key is in the primary key, and a larger one would fail the whole write batch).

```csharp
[MemoryPackable] public sealed partial class WalletState { public long Balance { get; set; } }

[Grain(Storage = "wallets")]
public sealed class Wallet : IWallet, IPersistentGrain<WalletState>
{
	public IPersistentState<WalletState> State { get; set; } = null!;

	public async ValueTask<long> Deposit(long id, long amount)
	{
		State.State.Balance += amount;
		await State.WriteStateAsync();
		return State.State.Balance;
	}
}

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual), ServiceProvider(exportTransients: true), Transient<IWallet, Wallet>]
[JsonConfiguration, JsonSetting<RedisGrainStorageOptions>("Grains:Redis")]
[Singleton<IGrainStorage, RedisGrainStorage>("wallets")]
partial class WalletHost;
```

### Grains across hosts

Pick the model per contract; the default is the one Orleans uses.

| Model | Attributes | State and failure | Cost per call |
|---|---|---|---|
| **Placed** (default for a cluster) | `[Grain]` (`Replicas = 1`) + `[GrainCluster]` on host and client | One activation per key on the host that owns its partition (rendezvous over the host list); the next host by rank takes over if it stops answering. Durable only what the grain writes with `WriteStateAsync` to an `IGrainStorage` (etags protect against two activations). | Like Orleans: one hop, no consensus. |
| **Replicated** (opt-in) | `[Grain(Replicas = 3)]` or `5` on the contract; the class derives from `Grain<TState>` | Raft per partition: every write is on a majority of hosts before it counts, and the cluster survives losing a minority without an external store. | About 3-4x the CPU of a placed write (client -> leader -> 2 followers -> commit, with TLS and a WAL on each host). |

Measured against Orleans 10 (same machine, 100 concurrent calls on keys 0..99, `.\bench.ps1 orleans`): placed grains win every parity row (one host 181 vs 285 us, mutual TLS 139 vs 432, three hosts 234 vs 281, three hosts with mutual TLS 245 vs 322, Redis 1.36 vs 1.70 ms, Postgres 4.8 vs 9.5 ms) and allocate 1.7-3x less. Replicated grains (608 us for 100 inputs) are not comparable with an Orleans silo (267 us): Orleans has no replication, so that row is "replicated vs not replicated". The in-process benchmark also overstates the replicated cost, because the three hosts share the client's cores; `--probe-split pinned` (each node on its own cores) is closer to a deployment.

**Placed grains** (state in Redis here):

```csharp
[Grain(Storage = "wallets")]
public interface IWallet : IServiceUnit { ValueTask<long> Deposit([GrainKey] long id, long amount); }

[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual), ServiceProvider(exportTransients: true), Transient<IWallet, Wallet>]
[JsonConfiguration, JsonSetting<GrainsOptions>("Grains"), JsonSetting<RedisGrainStorageOptions>("Grains:Redis", nameFormat: "RedisSettings")]
[Singleton<IGrainStorage, RedisGrainStorage>("wallets"), GrainCluster]
partial class WalletHost
{
	// Settings: the "Grains" section; the certificates are loaded by the application (store, file, vault).
}

[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual), ServiceUnit<IWallet>, ServiceProvider, GrainCluster]
sealed partial class WalletLink;

// Client: the same "Grains" section without Self/StatePath. Keyed calls go to the owner over the grains network, never over the LSL connection,
// so a client whose units all go to the cluster takes no LSL host, port or certificate.
await using var grains = GrainsClient.Create(options, clientCertificate, clusterCa);
await using var link = new WalletLink { Grains = grains };
```

```json
{ "Grains": { "Epoch": 1, "Self": 0, "StatePath": "data/raft.state",
  "Hosts": [ { "Address": "node-a:7000", "Zone": "a" }, { "Address": "node-b:7000", "Zone": "b" }, { "Address": "node-c:7000", "Zone": "c" } ] } }
```

- `Start` (and `AddLiteSpeedLink`) starts the grains node before listening and stops it before disposing the container. A host served by `ServeAsync` (Kestrel) calls `StartGrainsAsync`/`StopGrainsAsync` from `IHostApplicationLifetime`.
- Every host has its own certificate (SAN = its name or IP in `Hosts`, server and client EKU) signed by the cluster CA, the only trust root. `GrainsSetup.Plaintext`/`GrainsClient.CreatePlaintext` drop TLS for trusted networks only; all ends must agree (no negotiation).
- Grains client certificates belong only to your own backend services (for example the gateway's API servers), one per service, loaded from a secret store and never baked into an image or a repository. Never ship one inside an app that runs on a device you don't control, signed or not: its owner can extract the key, call any operation on any key (grains don't authorize per operation; the service in front does) and send arbitrary bytes to the hosts' deserializer.
- `Hosts` must be in the same order everywhere: a host's Raft id is its index + 1. Replicas of a partition prefer distinct zones.

**Replicated grains:**

```csharp
[Grain(Replicas = 3)]
public interface ICart : IServiceUnit
{
	ValueTask Add([GrainKey] long id, string sku);                // input: Ok when the leader admits it
	[Durable] ValueTask<int> Checkout([GrainKey] long id);       // Ok after a majority commits it
	[ReadOnly(MaxStalenessMs = 1000)] ValueTask<int> Count([GrainKey] long id);
}

public sealed class Cart : Grain<CartState>, ICart { /* State is the key's replicated state */ }
```

- Only `[Durable]` operations and reads return values. Inputs are acknowledged when the leader admits them: they reach a majority in the next round, and the client replays them after a failover without duplicates. Only losing the leader and the issuing client together loses that client's uncommitted inputs.
- `[ReadOnly]` reads committed state without writing the log: linearizable on the leader by default, or from any replica up to `MaxStalenessMs` stale.
- `Durability` (compile time): `LocalLog` (default: Raft log in a WAL under `StatePath`, fsync every `LocalLogFlushMs`), `LocalLogSync` (fsync before any message, ~1 ms per batch), `Memory` (a restarted host rejoins empty, as a learner).
  - Measured with a power cut of the whole cluster at once (`LiteSpeedLink.Grains.Chaos/powerloss.sh`, dm-flakey drops every write not yet synced): `LocalLog` lost the last ~23 ms of acknowledged writes per cut (140 of 260,000 in three cuts; none duplicated, no divergence); `LocalLogSync` lost none. For money, use `LocalLogSync`, or keep `LocalLog` with each replica of a partition in a separate power domain (`Zone`). `LocalLogSync` puts two fsyncs in the path of each `[Durable]` call (leader's and follower's, in parallel: the leader sends its appends before its own fsync); each host also syncs its batches one after another: on a virtualized disk with 2.3 ms fsyncs shared by the three hosts, 2,000 payments/s (two calls each) ran at p99 50 ms; a server NVMe with power-loss protection syncs 10-40x faster.
- `Replication = Log` replicates the call instead of the state: handlers must be deterministic (use `Clock` and `Random` of the grain).
- Subscriptions: derive from `Grain<TState, TEvent>`, `Publish(e)` in a handler, and expose `IAsyncEnumerable<GrainEvent<TEvent>>` on the contract.

**Configuration.** What client and host must agree on is fixed at compile time in the contract: `Replicas`, `MaxReplicas`, `Partitions`, `Id`, `Durability`, `Replication`, `[Durable]`, `[ReadOnly]`. Everything operational comes from the `"Grains"` JSON section or `GrainsOptions` in code: hosts, `Epoch`, `Founders`, `MaxHosts`, `Self`, `StatePath`, `MinHosts`, `HostDownMs`, `ExistingCluster`, timeouts. Raft timings, the snapshot store and the restore switch are code only (`GrainsSetup`).

**Operations:**

- **Change the host list** without restarting: add hosts at the end, mark leaving ones `"Removed": true` (they never come back; a new machine is a new entry), raise `Epoch`, and give the same list to every host and client: `GrainsNode.ApplyTopology`/`GrainsClient.ApplyTopology`, or `FollowAsync(new GrainsTopologyFile(path))` to reload it from a file. Leaders move each partition one server at a time without skipping the quorum; a removed host can stop once `GrainsNode.LiveReplicas` is 0. `Founders` and `MaxHosts` never change.
- **Automatic adjustment:** with `HostDownMs`, a host (or a single replica) silent for that long leaves its partitions' targets while at least `max(Replicas, MinHosts)` remain; `MaxReplicas` grows the voters with spare hosts.
- **`ExistingCluster: true`** after the first start: a host whose disk was lost comes back as a learner and cannot vote until it has caught up.
- **Disaster recovery:** `GrainsSetup.Snapshots` (an `IGrainStorage`) uploads each led partition's snapshot every `SnapshotExportMs` (a committed write is stored within about twice that). To restore, stop every host, empty `StatePath` everywhere, start all of them with `RestoreSnapshots = true` (and `ExistingCluster`) before any serves, then remove the flag; clients restart.
- **Planned stop:** disposing a node hands its partitions' leadership to up-to-date followers first (`HandoffTimeoutMs`), so a stop is not an election; in a rolling restart, wait until the restarted host's replicas follow a leader before stopping the next one.
- **Upgrading code (rolling):** hosts first, one at a time as in a planned stop, then clients. What may change:
  - Operations: an operation's id is its signature, so adding one, removing one or changing its parameters makes another operation; a client calling one that a host doesn't have gets `GrainCallException` ("Unknown grain operation"), never another operation. Call new operations only once every host has them.
  - Types that travel or are stored (state, arguments, results, events): MemoryPack's default layout lets a newer reader read older data but not the reverse. During a rollout leadership moves between versions, and a host still on the old version that leads (or serves a read) can't read state the new version wrote: its replica fails at the first call to that key. A type that will change needs `[MemoryPackable(GenerateType.VersionTolerant)]` from its first release (it writes each member with its length: a byte or two per member); otherwise, stop every host for the upgrade. The generator warns (LSLGR037) for every replicated type with the default layout.
  - `Replication = Log`: followers replay calls with their own code, so an operation's behavior can't change during a rollout (make it a new operation); a mismatch is counted in `GrainsNode.LogDivergences`.
  - The grains format (`GrainTopology.FormatVersion`) is part of the cluster fingerprint: processes of different formats never talk (frames dropped, calls rejected), and a host refuses a `StatePath` written by another format. Changing it means a new cluster and migrating state through the application.
- **A host that dies:** its partitions elect new leaders after the Raft election timeout (1-2 s by default, like etcd). Measured at 2,000 payments/s with 16 `kill -9` in 150 s: the dead leader's partitions answered ~1-1.2 s late, the rest were not affected, and no payment was lost or repeated. `GrainsSetup { Raft = new RaftOptions { ElectionTimeoutMinMs = ..., ElectionTimeoutMaxMs = ..., HeartbeatIntervalMs = ... } }` (same values on every host) shortens it, at the cost of needless elections on GC pauses or network jitter. Measured with 500-1000 ms (heartbeat 100): failover p99 went from 871 to 350 ms under kills, but without any fault the cluster held 2 needless elections in 10 minutes (one stalled its partitions 1.6 s), against none with the defaults.
- **A host that hangs** (it accepts connections but never answers, which TCP keepalive does not see): replicated calls and reads check a follower after 250 ms without an answer and move to the new leader as soon as Raft elects one (~1.5-2 s after the hang); a slow but live leader keeps its calls. The client also watches each host with something pending or subscribed: after `HostSilenceMs` (1 s) of silence it sends a no-op probe, and if that gets no answer either it closes the connection, so subscriptions reopen elsewhere and placed calls in flight fail with `IOException` (they may have run) after ~2 s; the next calls go to the next host by rank. Placed calls that a live but slow owner doesn't answer fail with `TimeoutException` after `PlacedCallTimeoutMs` (30 s, like Orleans' `ResponseTimeout`; not repeated). `-1` disables that timeout and its small per-call cost; `HostSilenceMs = 0` disables the watch.

**Monitoring:**

- **Metrics:** meter `GrainsMetrics.MeterName` (`SourceCrafter.LiteSpeedLink.Grains`) for OpenTelemetry (`AddMeter(...)`) or `dotnet-counters monitor --counters SourceCrafter.LiteSpeedLink.Grains`. Every instrument is observable: it reads counters the nodes already keep when collected, so nothing runs per call. Tags: `lsl.grains.cluster` (genesis fingerprint) and `lsl.grains.host` (index) or `lsl.grains.client` (per-process number). A node reports from start to dispose; a client, from create to dispose.
- **Health:** `GrainsNode.CheckHealth()` (the generated host exposes `GrainsNode`): Unhealthy when not started, stopped or stopped by a storage fault; Degraded with a dead partition or a Log divergence; Healthy otherwise. `GrainsHealthStatus` has ASP.NET's `HealthStatus` values: `AddCheck("grains", () => { GrainsHealth h = node.CheckHealth(); return new HealthCheckResult((HealthStatus)h.Status, h.Description); })`.
- **Logs:** `GrainsSetup { Logger = ... }` on hosts and `GrainsClient.Create(..., logger)` on clients (optional). Start, stop, host-list changes and a storage fail-stop (Critical) are logged when they happen; dead partitions, replica rebuilds, Log divergences, rejected frames and calls, failed sends to each peer, failed snapshot uploads, lost host connections and failovers are summed and logged once per second, from the same counters as the metrics, so nothing runs per call.
- **Alert on:**

  | Signal | Meaning | Action |
  |---|---|---|
  | `lsl.grains.host.faulted` = 1 (Unhealthy) | The host stopped on a storage fault (fail-stop) | Check the disk under `StatePath`; restart the host |
  | `lsl.grains.partitions.dead` > 0 (Degraded) | A replica failed `MaxRebuildsPerWindow` times in a row; the other replicas serve the partition | Find the failing state or handler; restart the host when convenient |
  | `lsl.grains.log.divergences` rising | A `Replication = Log` handler is not deterministic | Fix the handler (use the grain's `Clock`/`Random`) |
  | Sum of `lsl.grains.partitions.led` below the partitions for more than a few seconds | Partitions without a leader: their calls wait | Check which hosts are down or cut off |
  | `lsl.grains.peer.sends{outcome=dropped\|failed\|timeout}` rising | Hosts can't reach each other | Network between hosts |
  | `lsl.grains.frames.rejected{reason=foreign_cluster\|unidentified}` or `lsl.grains.calls.rejected` rising | A process of another cluster, format or configuration, or a cluster certificate in the wrong hands | Find the sender; revoke the certificate if needed |
  | `lsl.grains.client.failovers` / `client.hosts_lost` rising steadily | A host flapping | Check that host |
  | `lsl.grains.snapshots.export_failures` rising | Disaster-recovery copies going stale | Check the snapshot store |

- **Runbooks:**
  - *Replace a machine that died:* append the new machine to `Hosts`, mark the dead one `"Removed": true`, raise `Epoch`, give the list to every host and client (`ExistingCluster: true` on the new host). Leaders move its partitions one server at a time.
  - *Restart the whole cluster:* stop every host, start them again; with `LocalLog` the state is kept and partitions elect leaders without waiting for a call.
  - *Rotate host certificates:* a new leaf from the same cluster CA (same SAN), then a rolling restart as in a planned stop.
  - *Rotate the cluster CA without downtime:* three rolling restarts of hosts and clients. 1) Every process trusts both CAs (`GrainsSetup.OtherClusterCas` on hosts, `otherClusterCas` in `GrainsClient.Create`). 2) Each one moves to a certificate from the new CA. 3) The old CA is removed. The same procedure revokes a stolen key: there is no CRL/OCSP.

Design and limits: [availability spec](docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md) (section 8 lists every limit), [Orleans parity plan](docs/superpowers/plans/2026-11-28-lsl-grains-orleans-parity.md), [threat model and pentest brief](docs/security/grains-threat-model.md).

## Benchmarks

`LiteSpeedLink.Benchmarks`, BenchmarkDotNet publication harness (mask 6305 = Control + Streaming + Comparison + QuicComparison + Features; P-core affinity, 10 warmup / 15 iterations, memory randomization), .NET 10.0.12, i9-14900HX, loopback. Control rows stayed grouped (0.63–0.71 ns, 2.88–2.90 ns). Mean / allocated per operation.

| Scenario | LiteSpeedLink | ASP.NET Core slim | gRPC |
|---|---|---|---|
| Unary, TCP | **39 µs / 353 B** | 49 µs / 2.8 KB | 92 µs / 7.1 KB |
| Stream 1000 int, TCP | **53 µs / 419 B** | 224 µs / 4.4 KB | 433 µs / 71 KB |
| Stream 1000 int, TCP, slim flushing per batch | **53 µs / 419 B** | 92 µs / 3 KB | — |
| Unary, QUIC (HTTP/3) | **83 µs / 1.5 KB** | 178 µs / 32 KB | — |
| Stream 1000 int, QUIC | **118 µs / 1.4 KB** | 616 µs / 31 KB | — |
| Client cache hit (slim: OutputCache, travels) | **16 ns / 72 B** | 68 µs / 4.2 KB | — |
| Server cache hit | **45 µs / 464 B** | 60 µs / 4.1 KB | — |
| Server cache hit by key (`[CacheKey]` vs `VaryByQuery`) | **44 µs / 519 B** | 58 µs / 4.3 KB | — |
| Server retry | **45 µs / 488 B** | 59 µs / 2.9 KB | — |
| 16 concurrent identical calls (single flight) | **50 µs / 5.1 KB** | 293 µs / 45 KB | — |

TCP rows remeasured with mask 129 (Control + Comparison) after stream cancellation; control grouped (0.57–0.73 ns, 2.88–2.95 ns).

Streaming by transport (1000 items, mask 33, range of 3 runs): Memory 61–63 µs / 471 B, UDS 63–64 µs / ~0.5 KB, TCP 78–80 µs / ~0.5 KB, QUIC 153–191 µs / 1.5 KB. Higher than the previous run (56 / 55 / 61 / 114 µs) on every transport, Memory included; an A/B with and without the per-stream cancellation token showed no measurable difference.

Run: `dotnet run -c Release --project LiteSpeedLink.Benchmarks -- <mask>` (`--list` shows the suites). Publishable times need the full harness and the Control bit (1) in the mask; `--fast` is only for allocations.

## Repository layout

| Project | Role |
|---|---|
| `LiteSpeedLink.Abstractions` | Contracts: `ResponseStatus`, pipelines, attributes, `ServiceConnectionType` |
| `SourceCrafter.LiteSpeedLink.ServerGenerator` / `ClientGenerator` | Source generators (SourceCrafter.DependencyInjection partials) |
| `SourceCrafter.LiteSpeedLink.Server` / `Client` | Transport runtimes |
| `SourceCrafter.LiteSpeedLink.Grains` / `Partial.Grains` | Keyed grains runtime (`[Grain]`, `GrainTable`) and its generator partial |
| `Application.Contracts`, `LiteSpeedLink` | Sample contracts and demo app (all transports; `MiddlewareSample.cs`, `ComplexSample.cs`) |
| `LiteSpeedLink.Tests`, `LiteSpeedLink.Benchmarks` | xUnit suite and BenchmarkDotNet |
| `LiteSpeedLink.Grains.Chaos` | Replicated grains under real faults and load in Linux containers (`chaos.ps1`: kill, pause, partitions, netem, full restart; `-Rate` for open-loop payment load) and whole-cluster power cuts (`powerloss.sh`, dm-flakey), with an exact ledger audit at the end |
| `test/POC` | Proofs of concept (auth + retry, middlewares, wrappers, retry policy, shared memory channels), grouped in the `Tests/POC` solution folder |

Design notes and progress live in [PLAN.md](PLAN.md) and [docs/](docs/).

## Dependencies

- [MemoryPack](https://github.com/Cysharp/MemoryPack): binary serialization.
- [SourceCrafter.DependencyInjection](https://github.com/pedro-gilmora/SourceCrafter.DependencyInjection): compile-time DI; LiteSpeedLink generators plug into it as partial contributions.
- BouncyCastle: development certificates for TLS/QUIC.
