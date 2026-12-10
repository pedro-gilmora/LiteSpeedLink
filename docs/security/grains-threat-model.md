# Replicated grains: threat model and pentest brief

Scope: a LiteSpeedLink grains cluster (`GrainsNode` hosts, `GrainsClient` clients) behind an application such as a payment gateway.
Fault model: Raft tolerates crashes, not lies. A process holding a valid **host** certificate is fully trusted.

## Assets

- Grain state (account balances) and the Raft log and snapshots that hold it.
- Availability of the partitions (a majority of each partition's replicas).
- Cluster membership (the host list and its epoch).
- Keys: the cluster CA, host certificates (server and client EKU), client certificates.

## Entry points and controls

| Entry point | Who reaches it | Controls in place |
|---|---|---|
| Grains peer port (`Hosts[i].Address`) | Hosts and clients of the cluster | Mutual TLS with the cluster CA as the only trust root. A peer is a host only if its certificate has the server EKU and a SAN equal to that host's name or IP; otherwise its Raft frames are dropped and counted (`frames.rejected{reason=unidentified}`). Every frame and call carries the cluster fingerprint (genesis + format version); another cluster's traffic is dropped and counted. Malformed frames are dropped without faulting. Null keys are rejected before the replica. Snapshot chunks grow with the bytes received, not the declared size. Parked calls (`MaxParked`) and subscriptions (`MaxSubscriptions`) are capped. Transport limits: 1024 connections, 64 per address, 10 s TLS handshake, 4 MB bodies by default and 4 MB in flight per connection, slow-body and idle timeouts. On this port Deliver, Invoke and Read bodies go up to 16 MB and Subscribe bodies (key and cursor, held for the subscription's lifetime) up to 64 KB; grain keys up to 2 KB (`GrainsNode.MaxKeyBytes`, counted as the key codec writes them, like the Postgres key column) and grain entries up to `PartitionMachine.MaxEntryBytes` (16 MB − 4 KB, so one entry always fits a peer frame; a larger one fails its batch's calls instead of stalling the partition). |
| LSL service ports (the gateway API) | The application's callers | `[ServiceHost]` requires mutual TLS or an explicit opt-out (SCLSL027). Same transport limits. |
| `StatePath` (WAL, snapshots, genesis file) | Local disk | CRC per frame; a torn tail is cut, corruption in the middle refuses to open (fail-closed). The genesis file stops a host from starting with another cluster's or format's state. |
| External snapshot store (`GrainsSetup.Snapshots`) | Whoever can write Redis/Postgres | Records are validated on restore (version, ranges, genesis, members within the host list). Restore is an explicit operator action on an empty `StatePath`. |
| Topology file (`GrainsTopologyFile`) | Whoever can write it | Each list must follow the current one (`EnsureFollows`: higher epoch, only grows, removed hosts never return, founders and capacity fixed). |

## Accepted by design (tell the pentesters)

- **No per-operation authorization inside grains.** Any holder of a client certificate from the cluster CA can call any operation of any grain for any key. The application in front (the gateway) authorizes callers; grain clients must live only in trusted services.
- **Exception messages of handlers reach the caller** (`GrainCallException`). Handlers must not put secrets or internal data in them.
- **No certificate revocation** (no CRL/OCSP). A stolen host or client key stays valid until its CA is rotated out (`OtherClusterCas`, three rolling restarts, no downtime).
- **Snapshots in the external store are not signed.** Someone who can write that store and convinces an operator to restore can roll state back or alter it.
- **`GrainsSetup.Plaintext`** has no authentication at all; only for isolated networks.

## What to test

1. TLS: protocol versions and ciphers (`testssl.sh` against each peer and LSL port).
2. Certificates on the peer port: another CA, expired, not yet valid, wrong SAN, a client certificate (client EKU only) used as a host, a host certificate used from another IP, self-signed.
3. Resource exhaustion: connection floods from one and many addresses, slow handshakes and bodies, maximum-size bodies, thousands of subscriptions, calls that open sequence gaps (parked), very large keys and arguments, many distinct keys (activation memory).
4. Malformed input: fuzzed Raft frames, call bodies, snapshot chunks and stream requests from an authenticated host and client.
5. Membership: topology lists that skip epochs, shrink, revive a removed host or change founders.
6. Recovery paths: crafted snapshot records in the external store; truncated or corrupted WAL files.

## Known limits

- Crash-fault tolerant only: a compromised host can corrupt the partitions it leads.
- Several trusted CAs are accepted only during a rotation; any certificate of any trusted CA with the right EKU and SAN is a host.
- Client certificates must stay in trusted services: call arguments are deserialized with MemoryPack, which its authors recommend for trusted data only. Rule: one client certificate per backend service (the gateway's API servers), loaded from a secret store; never inside an app on a device you don't control, signed or not.
- The peer port offers TLS 1.2 and 1.3 and negotiates 1.3 when both ends have it (measured on Linux with `openssl s_client`: TLS_AES_256_GCM_SHA384 by default, ECDHE-ECDSA-AES256-GCM-SHA384 when the client is limited to 1.2; TLS 1.0/1.1 refused by the host with a protocol-version alert; weak ciphers refused). A host on Windows 10, Windows Server 2019 or macOS negotiates 1.2. The 1.2 fallback on those systems themselves was not tested.

## Pre-pentest results (2026-12-07)

- Mutation fuzzing (`WireFuzzTest`): 14 million malformed inputs over seven network decoders, all rejected with `InvalidDataException` or read, none over 1 s or 16 MB.
- Certificates on the peer port: another CA, expired, not yet valid, a client certificate as a host, a certificate naming two hosts and the wrong identity are all rejected (tests in `NetworkTest`).
- TLS 1.3 (2026-12-07): the same certificate tests pass with 1.3 negotiated, five runs in a row. Between .NET ends (Windows 11 and Linux), every reconnection validates the certificate again and the host always sees the peer's certificate, so a reconnecting host keeps its identity.
- `testssl.sh` could not connect from the test environment; the external team should run it.
