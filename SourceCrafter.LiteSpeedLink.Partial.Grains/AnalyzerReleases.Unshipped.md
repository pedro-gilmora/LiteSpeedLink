; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
LSLGR001 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain operation without exactly one [GrainKey]
LSLGR002 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain unit with mixed [GrainKey] types
LSLGR003 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain unit not registered Transient
LSLGR004 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain unit resolved asynchronously
LSLGR005 | SourceCrafter.LiteSpeedLink.Grains | Error | [GrainKey] parameter not on the wire
LSLGR006 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain unit with non-positive timeouts
LSLGR007 | SourceCrafter.LiteSpeedLink.Grains | Error | [GrainKey] type without value equality
LSLGR008 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid grain replication
LSLGR009 | SourceCrafter.LiteSpeedLink.Grains | Error | Replicated input returns a value
LSLGR010 | SourceCrafter.LiteSpeedLink.Grains | Error | Replicated stream operation
LSLGR011 | SourceCrafter.LiteSpeedLink.Grains | Error | Replicated grain without Grain<TState> base class
LSLGR012 | SourceCrafter.LiteSpeedLink.Grains | Error | [Durable] on a non-replicated unit
LSLGR013 | SourceCrafter.LiteSpeedLink.Grains | Error | Reentrant or [Interleave] on a replicated unit
LSLGR014 | SourceCrafter.LiteSpeedLink.Grains | Error | Unsupported replicated operation shape
LSLGR015 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid replicated grain state
LSLGR016 | SourceCrafter.LiteSpeedLink.Grains | Error | Replicated [GrainKey] type without IEquatable<T>
LSLGR017 | SourceCrafter.LiteSpeedLink.Grains | Error | Replicated grains need the network runtime
LSLGR018 | SourceCrafter.LiteSpeedLink.Grains | Error | Replication declared on the grain class
LSLGR019 | SourceCrafter.LiteSpeedLink.Grains | Error | Client of an invalid grain contract
LSLGR020 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain unit id collision
LSLGR021 | SourceCrafter.LiteSpeedLink.Grains | Error | Storage on a replicated grain unit
LSLGR022 | SourceCrafter.LiteSpeedLink.Grains | Error | Storage and IPersistentGrain<TState> go together
LSLGR023 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid persistent grain state
LSLGR024 | SourceCrafter.LiteSpeedLink.Grains | Error | Grain storage not registered
LSLGR025 | SourceCrafter.LiteSpeedLink.Grains | Error | Placed grain without [Grain] on its contract
LSLGR026 | SourceCrafter.LiteSpeedLink.Grains | Error | Unsupported placed operation shape
LSLGR027 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid grain unit id
LSLGR028 | SourceCrafter.LiteSpeedLink.Grains | Error | [ReadOnly] on a non-replicated unit
LSLGR029 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid [ReadOnly] operation
LSLGR031 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid replicated stream parameters
LSLGR032 | SourceCrafter.LiteSpeedLink.Grains | Info | Value-type case in a grain event union
LSLGR033 | SourceCrafter.LiteSpeedLink.Grains | Warning | Non-deterministic call in a Log-mode grain
LSLGR034 | SourceCrafter.LiteSpeedLink.Grains | Error | Asynchronous operation in a Log-mode grain
LSLGR035 | SourceCrafter.LiteSpeedLink.Grains | Error | Replication = Log on a non-replicated unit
LSLGR036 | SourceCrafter.LiteSpeedLink.Grains | Error | Invalid MaxReplicas
LSLGR037 | SourceCrafter.LiteSpeedLink.Grains | Warning | Replicated type without a version-tolerant layout
