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
