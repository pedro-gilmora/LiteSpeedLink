<#
.SYNOPSIS
Prueba de caos con contabilidad de grains replicados (listo para produccion, prueba 2).

.DESCRIPTION
Tres hosts generados y un driver (cliente) en contenedores Linux sobre una red propia (10.77.0.0/24), con TLS mutuo y estado de Raft en un
volumen por host. Mientras el driver mueve importes entre cuentas, este script rompe el cluster con fallos reales, uno a la vez, con
duraciones y pausas aleatorias (semilla fija):
  kill        kill -9 de un host y arranque despues (memoria perdida; el WAL queda)
  pause       congelado del proceso (host medio abierto: acepta y no responde)
  partition   corte simetrico entre dos hosts (iptables)
  oneway      corte de un sentido: un host deja de oir a otro, que si le oye
  client      un host deja de oir y de hablar con el cliente
  netem       latencia (40 +- 20 ms) y perdida (3 %) en un host
  netem-all   latencia (20 ms) y perdida (1 %) en los tres
  restart-all kill -9 de los tres a la vez y arranque (reinicio de todo el cluster)
Cura todo 25 s antes del final: la carga sigue y el driver comprueba que el cluster se recupera. Al final el driver lee cada cuenta y la
compara con lo emitido (ninguna leg perdida ni repetida, suma 0). Requiere Docker con contenedores Linux.

Con -Rate (prueba 4, carga con forma de pasarela) el driver emite pagos/s en lazo abierto: cargo a uno de -Accounts clientes y abono a
uno de -Hot comercios calientes, con -PadBytes de estado por cuenta; -Faults elige los fallos ('none' = sin fallos). -Durability Sync
compila el contrato con LocalLogSync (por defecto LocalLog).

Con -LatencyMs N cada host tiene un retardo de salida de N ms (tc netem) toda la prueba, tambien tras curar cada fallo (los fallos netem
lo suman); el driver sale sin retardo. Linea base entre zonas: -Faults none.

.EXAMPLE
.\chaos.ps1 -Seconds 600 -Seed 1
.\chaos.ps1 -Seconds 120 -Rate 2000 -Accounts 5000 -Hot 50 -PadBytes 1024 -Faults none -Name load2000
#>
param(
    [int]$Seconds = 300,
    [int]$Seed = 1,
    [int]$Workers = 64,
    [int]$Accounts = 50,
    [int]$Rate = 0,
    [int]$Hot = 50,
    [int]$PadBytes = 0,
    [string[]]$Faults = @('kill', 'pause', 'partition', 'oneway', 'client', 'netem', 'netem-all', 'restart-all'),
    [ValidateSet('Log', 'Sync')][string]$Durability = 'Log',
    # Tiempos de Raft "min,max,heartbeat" en ms (vacio = los de por defecto, 1000,2000,200).
    [string]$Election = '',
    # Retardo base de salida de cada host (tc netem; la linea base entre zonas de las tareas 19-20): vuelve tras curar cada fallo. 0 = sin retardo.
    [int]$LatencyMs = 0,
    # Deliver de Raft en vuelo por par en los hosts (GrainsOptions.PeerWindow); 0 = el valor por defecto de la libreria.
    [int]$PeerWindow = 0,
    [string]$Name = "seed$Seed",
    [string]$Out = "$PSScriptRoot\bin\chaos",
    [string]$Image = 'lsl-chaos',
    [switch]$SkipBuild,
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$net = 'lsl-chaos'
$hosts = 0..2 | ForEach-Object { "lsl-chaos-h$_" }
$ips = 0..2 | ForEach-Object { "10.77.0.$(11 + $_)" }
$driverIp = '10.77.0.20'
New-Item -ItemType Directory -Force $Out | Out-Null
$log = Join-Path $Out "chaos-$Name.log"
Remove-Item $log -ErrorAction SilentlyContinue

function Note([string]$text) { $line = "{0:HH:mm:ss.fff} {1}" -f [DateTime]::UtcNow, $text; $line | Add-Content $log; Write-Host $line }
function Dk { $out = & docker.exe @args 2>&1; if ($LASTEXITCODE -ne 0) { throw "docker.exe $($args -join ' '): $out" }; $out }
function Quiet { & docker.exe @args 2>&1 | Out-Null }
function InHost([int]$i, [string]$cmd) { Dk exec $hosts[$i] sh -c $cmd | Out-Null }
# El retardo base (-LatencyMs) de un host, con cola de netem amplia (el tope de 1000 paquetes tiraria rafagas y falsearia el p99); un host
# arrancado de nuevo vuelve sin qdisc. Un host que no corre (no arranco o cayo) se anota y no para la prueba.
function Baseline([int]$i) {
    if ($LatencyMs -le 0) { return }
    if ((& docker.exe inspect -f '{{.State.Running}}' $hosts[$i] 2>$null) -ne 'true') { Note "baseline delay skipped: h$i is not running"; return }
    InHost $i "tc qdisc replace dev eth0 root netem delay ${LatencyMs}ms limit 100000"
}
# Quita el netem de un fallo: vuelve al retardo base (replace, sin hueco) o a ninguno.
function ClearNetem([int]$i) { if ($LatencyMs -gt 0) { Baseline $i } else { InHost $i 'tc qdisc del dev eth0 root' } }

function Cleanup {
    foreach ($c in $hosts + 'lsl-chaos-driver') { Quiet rm -f $c }
    foreach ($v in 0..2 | ForEach-Object { "lsl-chaos-data$_" }) { Quiet volume rm $v }
    Quiet volume rm lsl-chaos-certs
    Quiet network rm $net
}

# Cura todo: descongela, arranca los parados y quita reglas y netem (los arrancados vuelven sin ellas).
function HealAll {
    foreach ($i in 0..2) {
        Quiet unpause $hosts[$i]
        if ((& docker inspect -f '{{.State.Running}}' $hosts[$i]) -ne 'true') { Quiet start $hosts[$i] }
        Quiet exec $hosts[$i] sh -c $(if ($LatencyMs -gt 0) { 'iptables -F INPUT; iptables -F OUTPUT' } else { 'iptables -F INPUT; iptables -F OUTPUT; tc qdisc del dev eth0 root 2>/dev/null; true' })
        Baseline $i
    }
}

if (-not $SkipBuild) {
    $publish = Join-Path $Out 'publish'
    # Los .deb de iproute2 e iptables pueden ir ya en $Out\debs (red lenta hacia los espejos de Debian); si no, el Dockerfile usa apt.
    New-Item -ItemType Directory -Force (Join-Path $Out 'debs') | Out-Null
    dotnet publish "$PSScriptRoot\LiteSpeedLink.Grains.Chaos.csproj" -c Release -r linux-x64 --self-contained -o $publish -nologo -v q "-p:ChaosDurability=$Durability"
    if ($LASTEXITCODE -ne 0) { throw 'publish failed' }
    docker build -t $Image -f "$PSScriptRoot\Dockerfile" $Out
    if ($LASTEXITCODE -ne 0) { throw 'docker build failed' }
}

Cleanup
$code = 1
try {
    Dk network create --subnet 10.77.0.0/24 $net | Out-Null
    Dk run --rm -v lsl-chaos-certs:/certs $Image certs /certs | Out-Null
    foreach ($i in 0..2) {
        Dk run -d --name $hosts[$i] --network $net --ip $ips[$i] --cap-add NET_ADMIN -e "LEDGER_PAD_BYTES=$PadBytes" -e "CHAOS_ELECTION=$Election" -e "CHAOS_PEER_WINDOW=$PeerWindow" -v lsl-chaos-certs:/certs -v "lsl-chaos-data${i}:/data" `
            $Image host $i /certs /data | Out-Null
        Baseline $i
    }

    $mode = if ($Rate -gt 0) { @('load', '/certs', $Seconds, $Rate, $Accounts, $Hot, $Seed, "/report/report-$Name.json") }
            else { @('driver', '/certs', $Seconds, $Workers, $Accounts, $Seed, "/report/report-$Name.json") }
    Dk run -d --name lsl-chaos-driver --network $net --ip $driverIp -v lsl-chaos-certs:/certs -v "${Out}:/report" $Image @mode | Out-Null
    Note "cluster up; $($mode[0]) $Seconds s, rate $Rate, $Workers workers, $Accounts accounts, seed $Seed, latency $LatencyMs ms, peer window $PeerWindow, faults $($Faults -join ',')"

    $rng = [Random]::new($Seed)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $faults = @($Faults | Where-Object { $_ -ne 'none' })
    $counts = @{}
    Start-Sleep -Seconds 10
    while ($faults.Count -gt 0 -and $clock.Elapsed.TotalSeconds -lt $Seconds - 35) {
        $fault = $faults[$rng.Next($faults.Count)]
        # El reinicio de todo el cluster, como mucho uno de cada cuatro minutos de prueba.
        if ($fault -eq 'restart-all' -and $counts['restart-all'] -ge [Math]::Max(1, [int]($Seconds / 240))) { $fault = 'kill' }
        $counts[$fault] = 1 + [int]$counts[$fault]
        $a = $rng.Next(3); $b = ($a + 1 + $rng.Next(2)) % 3
        $hold = 2 + $rng.Next(7)
        switch ($fault) {
            'kill' { Quiet kill -s KILL $hosts[$a]; Note "kill h$a ($hold s)"; Start-Sleep $hold; Quiet start $hosts[$a]; Baseline $a }
            'pause' { Quiet pause $hosts[$a]; Note "pause h$a ($hold s)"; Start-Sleep $hold; Quiet unpause $hosts[$a] }
            'partition' {
                InHost $a "iptables -A INPUT -s $($ips[$b]) -j DROP; iptables -A OUTPUT -d $($ips[$b]) -j DROP"
                InHost $b "iptables -A INPUT -s $($ips[$a]) -j DROP; iptables -A OUTPUT -d $($ips[$a]) -j DROP"
                Note "partition h$a <-> h$b ($hold s)"; Start-Sleep $hold
                InHost $a 'iptables -F INPUT; iptables -F OUTPUT'; InHost $b 'iptables -F INPUT; iptables -F OUTPUT'
            }
            'oneway' {
                InHost $a "iptables -A INPUT -s $($ips[$b]) -j DROP"
                Note "oneway h$a does not hear h$b ($hold s)"; Start-Sleep $hold
                InHost $a 'iptables -F INPUT'
            }
            'client' {
                InHost $a "iptables -A INPUT -s $driverIp -j DROP; iptables -A OUTPUT -d $driverIp -j DROP"
                Note "client cut from h$a ($hold s)"; Start-Sleep $hold
                InHost $a 'iptables -F INPUT; iptables -F OUTPUT'
            }
            'netem' {
                InHost $a "tc qdisc replace dev eth0 root netem delay $(40 + $LatencyMs)ms 20ms loss 3%"
                Note "netem h$a $(40 + $LatencyMs)+-20 ms 3% loss ($hold s)"; Start-Sleep $hold
                ClearNetem $a
            }
            'netem-all' {
                foreach ($i in 0..2) { InHost $i "tc qdisc replace dev eth0 root netem delay $(20 + $LatencyMs)ms loss 1%" }
                Note "netem all $(20 + $LatencyMs) ms 1% loss ($hold s)"; Start-Sleep $hold
                foreach ($i in 0..2) { ClearNetem $i }
            }
            'restart-all' {
                foreach ($h in $hosts) { Quiet kill -s KILL $h }
                Note "restart-all (kill -9 of every host)"; Start-Sleep 2
                foreach ($i in 0..2) { Quiet start $hosts[$i]; Baseline $i }
            }
        }
        Note "healed $fault"
        Start-Sleep (2 + $rng.Next(4))
    }

    HealAll
    Note ("chaos over at {0:F0} s, all healed; faults: {1}" -f $clock.Elapsed.TotalSeconds, (($counts.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' '))
    $code = [int](Dk wait lsl-chaos-driver)
    Dk logs lsl-chaos-driver 2>&1 | Set-Content (Join-Path $Out "driver-$Name.log")
    foreach ($i in 0..2) { Dk logs $hosts[$i] 2>&1 | Set-Content (Join-Path $Out "h$i-$Name.log") }
    $verdict = Get-Content (Join-Path $Out "driver-$Name.log") | Select-String -Pattern '^(PASS|FAIL) ' | Select-Object -Last 1
    Note "driver exit ${code}: $verdict"
}
finally {
    if (-not $Keep) { Cleanup }
}
exit $code
