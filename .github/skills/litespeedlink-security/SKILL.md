---
name: litespeedlink-security
description: Use when securing or deploying a LiteSpeedLink host or client: TLS, mutual TLS, certificates or certificate pinning, choosing Tcp/Quic/Udp/Local/Memory, exposing a service beyond localhost, untrusted peers or AllowUntrustedPeers, message size, connection or idle limits, or fixing SCLSL022, SCLSL024, SCLSL025 or SCLSL027. Don't decompile the packages or web-search the API: the idioms are here.
---

# LiteSpeedLink: security and transports

Everything below is fixed at compile time on `[ServiceHost]`/`[ServiceClient]`: the generator emits the exact certificate parameter and the validation code. Host and client must declare the **same** `Tls`/`Check`.

**Peers must be authenticated.** Requests are deserialized with MemoryPack, which is only safe for trusted data. A network host whose peers aren't guaranteed to be mutually authenticated (Tcp with `Default`/`None`/`Server`, Quic with `Server`, any Udp) is error **SCLSL027**. Fix it with `Tls = TlsMode.Mutual`; only when every peer that can reach the host is trusted (private network, local tests), add `AllowUntrustedPeers = true` to `[ServiceHost]` (the client attribute has no such property).

## Choose the transport

| Transport | Use for | Security |
|---|---|---|
| `Local` | Same machine, another process | Same user only (shared memory on Windows, private Unix socket elsewhere). |
| `Memory` | Same machine, Windows | Same as `Local`. |
| `Tcp` | Network | `Tls = Mutual`, or another mode plus `AllowUntrustedPeers = true`. |
| `Quic` | Network, many concurrent calls | Always TLS; `Default` = mutual. `Tls = None` is **SCLSL022**; `Server` needs `AllowUntrustedPeers = true`. |
| `Udp` | Trusted networks only | No authentication: always needs `AllowUntrustedPeers = true`; replies capped at 3× the request (`MaxAmplification`, below). |

## TLS (`Tcp`, `Quic`)

```csharp
[ServiceHost(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual, Check = CertificateCheck.Pinned)]
[ServiceClient(ServiceConnectionType.Tcp, Tls = TlsMode.Mutual, Check = CertificateCheck.Pinned)]
```

| `Tls` | Effect |
|---|---|
| `Mutual` | Both ends present and validate a certificate. The only mode a network host accepts without `AllowUntrustedPeers`. |
| `Server` | Only the host presents one; clients aren't authenticated (anyone can connect). Host needs `AllowUntrustedPeers = true`. |
| `None` | Raw (no TLS), no certificate parameter. Only for trusted internal networks; host needs `AllowUntrustedPeers = true`. |
| `Default` | Tcp: mutual TLS if `Start` gets a certificate, **raw (no TLS) if it gets `null`**: host needs `AllowUntrustedPeers = true`, then still gets **SCLSL024**. Don't ship it: state `Mutual`, `Server` or `None`. |

| `Check` | Remote certificate accepted when |
|---|---|
| `Pinned` (default) | it is exactly the configured certificate (SHA-256); self-signed works. |
| `Chain` | it chains to a CA the machine trusts (on the host side, any public CA counts: rarely what you want for client authentication). |
| `ChainOrPinned` | either. |

- Client: the `certificate` argument is the pin and, with `Mutual`, also the client certificate (it must have its private key). `Server` + `Chain` clients take no certificate. Tcp clients with `Chain`/`ChainOrPinned` take an optional `X509ChainPolicy? chainPolicy` (e.g. `CustomRootTrust` with your own CA in `CustomTrustStore`) instead of the machine store.
- TLS version (Tcp, Kestrel): 1.2 and 1.3 are offered and the handshake picks 1.3 when both ends have it (Windows 11, Windows Server 2022+, Linux), 1.2 otherwise (Windows 10, Windows Server 2019, macOS hosts). `MinTls = TlsVersion.Tls13` on the attribute offers only 1.3: an end limited to 1.2 can't connect. Quic is always 1.3. Don't hand-roll version negotiation: TLS already does it.
- Host: the certificate must have its private key; a missing one fails at startup.
- **Windows**: SChannel can't use an in-memory key. Round-trip a generated certificate through PKCS#12 before using it:

```csharp
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request = new CertificateRequest("CN=inventory", key, HashAlgorithmName.SHA256);
using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
var cert = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);   // usable by SChannel
```

## Built-in limits (no code needed)

| Limit | Default | Change |
|---|---|---|
| Request body per operation | 4 MB (max 16 MB) | `[MaxMessageSize(bytes)]` on the operation (**SCLSL023** out of range). Oversized requests fail on the client before sending. |
| Connections (Tcp, Uds, Quic) | 1024 total, 64 per remote address (IPv6 per /64) | Kestrel: `Limits.MaxConcurrentConnections` and `UseLiteSpeedLink<T>(..., maxConnectionsPerAddress: n)`; the generated `X.Start` uses the defaults |
| Half-received message | 30 s without bytes, or below 240 B/s after 5 s | Kestrel: `RequestHeadersTimeout`, `MinRequestBodyDataRate` |
| Idle connection (Tcp, Uds) | Closed after 130 s with nothing in flight; clients reconnect and retry unprocessed calls transparently | Kestrel: `KeepAliveTimeout` |
| Udp reply size | ≤ 3× the request on the wire; a bigger reply fails the call with "exceeds the host's UDP MaxAmplification" | `[ServiceHost(ServiceConnectionType.Udp, AllowUntrustedPeers = true, MaxAmplification = N)]`; `0` = no limit (trusted networks only); negative is **SCLSL025** |

## Exposure checklist

- Not reachable by untrusted peers unless `Tls = Mutual` (Tcp/Quic). `AllowUntrustedPeers = true` is a statement that no untrusted peer can reach the host, not a way to silence SCLSL027.
- `X.Start(port, ...)` listens on all interfaces. To restrict the address, host it with Kestrel (`UseLiteSpeedLink<T>(new IPEndPoint(IPAddress.Loopback, port))`, skill `litespeedlink-hosting`) or firewall it.
- `[ServerCache]` responses are shared by every caller: never cache caller-specific data; authorize with a `[ServerProcessor<T>]`, which runs before the cache lookup.
- Handlers run per request with their own container scope; don't keep request data in singletons.
