<#
.SYNOPSIS
Ejecuta los bancos por aspectos (en serie: en paralelo comparten nucleos y turbo y las cifras dejan de valer).

.DESCRIPTION
Aspectos (minutos aproximados con el arnes de publicacion, i9-14900HX; --fast ~0,4x):
  core       LSL: control, construccion y parseo de tramas, estados, generador, features   ~19
  transport  LSL: control, concurrencia TCP y memoria, comparativas (gRPC, ASP.NET, QUIC)  ~16
  streams    LSL: control, streaming, lotes de stream y su desglose                        ~12
  grains     Orleans: grains replicados frente a Orleans y publicacion de streams          ~20
  orleans    Orleans: LSL simple frente a Orleans y paridad A-E (E necesita Docker)        ~16
  all        todo                                                                          ~80
Varios aspectos del mismo proyecto van en una sola ejecucion (el control de LSL una vez).

.EXAMPLE
.\bench.ps1 grains,orleans
.\bench.ps1 core -Fast
.\bench.ps1 orleans -Only '*ParityA_*' -Launches 3
.\bench.ps1 all -DryRun
#>
param(
    [Parameter(Mandatory)][ValidateSet('core', 'transport', 'streams', 'grains', 'orleans', 'all')][string[]]$Aspect,
    # Arnes rapido (3 + 5 iteraciones): asignaciones fiables, tiempos no publicables.
    [switch]$Fast,
    # Procesos por fila (solo el proyecto Orleans).
    [int]$Launches = 1,
    # Patron de BenchmarkDotNet que sustituye al del aspecto (p. ej. '*ParityA_*').
    [string[]]$Only,
    [string]$Out = (Join-Path $PSScriptRoot ('BenchmarkDotNet.Artifacts\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$lslProject = Join-Path $PSScriptRoot 'LiteSpeedLink.Benchmarks'
$orleansProject = Join-Path $PSScriptRoot 'LiteSpeedLink.Benchmarks.Orleans'

# Mascaras de Suite (LiteSpeedLink.Benchmarks --list); el control (1) va siempre: valida la corrida.
$lslMasks = @{ core = 1 + 2 + 4 + 8 + 1024 + 4096; transport = 1 + 16 + 64 + 128 + 2048; streams = 1 + 32 + 256 + 512 }
$orleansFilters = @{
    grains  = @('*ReplicatedComparisonBenchmarks*', '*StreamPublicationBenchmarks*')
    orleans = @('*OrleansComparisonBenchmarks*', '*ParityA_*', '*ParityB_*', '*ParityC_*', '*ParityD_*', '*ParityE_*')
}
$minutes = @{ core = 19; transport = 16; streams = 12; grains = 20; orleans = 16 }

$selected = if ($Aspect -contains 'all') { @('core', 'transport', 'streams', 'grains', 'orleans') } else { $Aspect | Select-Object -Unique }
$mask = 0
foreach ($a in $selected) { if ($lslMasks.ContainsKey($a)) { $mask = $mask -bor $lslMasks[$a] } }
$filters = @($selected | Where-Object { $orleansFilters.ContainsKey($_) } | ForEach-Object { $orleansFilters[$_] })
if ($Only) { $filters = if ($filters.Count -gt 0) { $Only } else { @() } }

# Paridad E usa Redis y Postgres del banco: sin ellos se omite (y se avisa) en vez de fallar a mitad.
if ($filters -contains '*ParityE_*' -and -not $DryRun) {
    $up = $false
    try {
        docker start lsl-bench-postgres lsl-bench-redis *> $null
        $up = $LASTEXITCODE -eq 0
    } catch { }
    if (-not $up) {
        Write-Warning 'Docker o los contenedores lsl-bench-postgres/lsl-bench-redis no estan disponibles: se omite la paridad E.'
        $filters = @($filters | Where-Object { $_ -ne '*ParityE_*' })
    }
}

$estimate = ($selected | ForEach-Object { $minutes[$_] } | Measure-Object -Sum).Sum
if ($Fast) { $estimate = [math]::Ceiling($estimate * 0.4) }
if ($Launches -gt 1 -and $filters.Count -gt 0) { Write-Warning "-Launches $Launches multiplica el tiempo de los aspectos de Orleans." }
Write-Host "Aspectos: $($selected -join ', ')  |  estimado ~$estimate min$(if ($Only) { " (menos con -Only)" })  |  salida: $Out"
if ($mask -ne 0) { Write-Host "  LSL mascara $mask$(if ($Only) { " filtro $($Only -join ' ')" })" }
if ($filters.Count -gt 0) { Write-Host "  Orleans $($filters -join ' ')" }
if ($DryRun) { return }

$started = Get-Date
if ($mask -ne 0) {
    dotnet build $lslProject -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la compilacion de LiteSpeedLink.Benchmarks.' }
    $run = [Collections.Generic.List[string]]::new()
    $run.Add("$mask")
    if ($Fast) { $run.Add('--fast') }
    $run.AddRange([string[]]@('--artifacts', (Join-Path $Out 'lsl'), '--filter'))
    $run.AddRange([string[]]$(if ($Only) { $Only } else { @('*') }))
    Push-Location $lslProject
    try { dotnet run -c Release --no-build -- @run } finally { Pop-Location }
}

if ($filters.Count -gt 0) {
    dotnet build $orleansProject -c Release -v q -nologo
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la compilacion de LiteSpeedLink.Benchmarks.Orleans.' }
    $run = [Collections.Generic.List[string]]::new()
    if ($Fast) { $run.Add('--fast') }
    if ($Launches -gt 1) { $run.AddRange([string[]]@('--launches', "$Launches")) }
    $run.AddRange([string[]]@('--artifacts', (Join-Path $Out 'orleans'), '--filter'))
    $run.AddRange([string[]]$filters)
    Push-Location $orleansProject
    try { dotnet run -c Release --no-build -- @run } finally { Pop-Location }
}

$elapsed = (Get-Date) - $started
Write-Host ''
Write-Host ("Terminado en {0:N1} min. Informes:" -f $elapsed.TotalMinutes)
Get-ChildItem $Out -Recurse -Filter '*-report-github.md' -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "  $($_.FullName)" }
