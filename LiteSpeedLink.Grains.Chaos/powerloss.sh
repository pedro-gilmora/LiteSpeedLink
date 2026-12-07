#!/bin/bash
# Listo para produccion, prueba 3: corte de corriente del cluster entero. Linux como root (probado en WSL2: el kernel de Docker Desktop
# trae dm_flakey como modulo; "modprobe dm_flakey"), con dmsetup, losetup y mkfs.ext4, y la app publicada para linux-x64
# (dotnet publish -r linux-x64 --self-contained; -p:ChaosDurability=Sync para LocalLogSync). OUT: carpeta de informes y logs;
# DMSETUP / DMSETUP_LIB: dmsetup y sus bibliotecas si no estan instalados (p. ej. extraidos de los .deb sin instalarlos).
# Cada host tiene su /data en ext4 sobre un dispositivo device-mapper (lineal sobre un fichero loop). Un corte: kill -9 de los tres
# hosts a la vez y, enseguida, la tabla pasa a flakey con drop_writes; al desmontar, lo que estaba en la cache de pagina sin fsync se
# pierde (igual que en un corte de corriente). Tras 5 s se vuelve a montar (ext4 recupera su diario) y los hosts arrancan con lo que
# quedo en disco. El driver (fuera de los discos) sigue enviando pagos y al final audita cada cuenta.
# uso: powerloss.sh <app-dir> <nombre> <segundos medidos> <pagos/s> "<segundos de corte>"
set -u
APP=$1; NAME=$2; SECS=$3; RATE=$4; CUTS=$5
OUT=${OUT:-$(pwd)/powerloss-out}
mkdir -p "$OUT"
BASE=/root/lsl-pl/run
DM=${DMSETUP:-dmsetup}
LD_LIBRARY_PATH_DM=${DMSETUP_LIB:-}
export CHAOS_IP_PREFIX=127.0.0.
LOG=$OUT/pl-$NAME.log
: > "$LOG"

log() { echo "$(date -u +%H:%M:%S.%3N) $*" | tee -a "$LOG"; }
dm() { LD_LIBRARY_PATH=$LD_LIBRARY_PATH_DM "$DM" --noudevrules --noudevsync "$@"; }

attach() { # i [mkfs]
  local i=$1 loop sect
  loop=$(losetup -f --show "$BASE/disk$i.img")
  echo "$loop" > "$BASE/loop$i"
  sect=$(blockdev --getsz "$loop")
  echo "$sect" > "$BASE/sect$i"
  dm create "lslpl$i" --table "0 $sect linear $loop 0"
  dm mknodes "lslpl$i"
  [ -b "/dev/mapper/lslpl$i" ] || { log "no block device for lslpl$i"; exit 3; }
  [ "${2:-}" = mkfs ] && mkfs.ext4 -q -F "/dev/mapper/lslpl$i"
  mount "/dev/mapper/lslpl$i" "$BASE/data$i"
  mountpoint -q "$BASE/data$i" || { log "mount of data$i failed"; exit 3; }
}

start_host() {
  local i=$1
  LEDGER_PAD_BYTES=1024 "$BASE/app/LiteSpeedLink.Grains.Chaos" host "$i" "$BASE/certs" "$BASE/data$i" >> "$OUT/h$i-$NAME.log" 2>&1 &
  echo $! > "$BASE/pid$i"
}

drop() { # i: desde aqui toda escritura al disco se pierde en silencio
  dm suspend --nolockfs --noflush "lslpl$1"
  dm reload "lslpl$1" --table "0 $(cat "$BASE/sect$1") flakey $(cat "$BASE/loop$1") 0 0 1 1 drop_writes"
  dm resume "lslpl$1"
}

detach() { # i: desmonta (lo que quedaba en cache va al disco caido) y quita el dispositivo
  umount "$BASE/data$1"
  dm remove "lslpl$1"
  losetup -d "$(cat "$BASE/loop$1")"
}

cut() {
  local i pids=""
  for i in 0 1 2; do kill -9 "$(cat "$BASE/pid$i")" 2>/dev/null; pids="$pids $(cat "$BASE/pid$i")"; done
  for i in 0 1 2; do drop "$i"; done
  for p in $pids; do while kill -0 "$p" 2>/dev/null; do sleep 0.05; done; done
  for i in 0 1 2; do detach "$i"; done
}

# El emulador pierde lo no sincronizado y conserva lo sincronizado; si no, la prueba no vale.
selftest() {
  dd if=/dev/urandom of="$BASE/data0/synced" bs=4096 count=1 conv=fsync status=none
  dd if=/dev/urandom of="$BASE/data0/unsynced" bs=4096 count=1 status=none
  drop 0; detach 0; attach 0
  local synced unsynced
  synced=$(stat -c %s "$BASE/data0/synced" 2>/dev/null || echo missing)
  unsynced=$(stat -c %s "$BASE/data0/unsynced" 2>/dev/null || echo missing)
  log "selftest: synced=$synced unsynced=$unsynced"
  [ "$synced" = 4096 ] && [ "$unsynced" != 4096 ] || { log "selftest FAILED: the emulator does not behave like a power loss"; exit 4; }
  rm -f "$BASE/data0/synced" "$BASE/data0/unsynced"; sync
}

cleanup() {
  for i in 0 1 2; do [ -f "$BASE/pid$i" ] && kill -9 "$(cat "$BASE/pid$i")" 2>/dev/null; done
  sleep 1
  for i in 0 1 2; do
    umount "$BASE/data$i" 2>/dev/null
    dm remove "lslpl$i" 2>/dev/null
    [ -f "$BASE/loop$i" ] && losetup -d "$(cat "$BASE/loop$i")" 2>/dev/null
  done
}
trap cleanup EXIT

cleanup
rm -rf "$BASE"; mkdir -p "$BASE"
cp -r "$APP" "$BASE/app"; chmod +x "$BASE/app/LiteSpeedLink.Grains.Chaos"
"$BASE/app/LiteSpeedLink.Grains.Chaos" certs "$BASE/certs" > /dev/null
for i in 0 1 2; do
  : > "$OUT/h$i-$NAME.log"
  truncate -s 2G "$BASE/disk$i.img"; mkdir -p "$BASE/data$i"
  attach "$i" mkfs
  [ "$i" = 0 ] && selftest
  start_host "$i"
done

sleep 2
"$BASE/app/LiteSpeedLink.Grains.Chaos" load "$BASE/certs" "$SECS" "$RATE" 1000 50 1 "$OUT/report-$NAME.json" > "$OUT/driver-$NAME.log" 2>&1 &
DRIVER=$!
log "cluster up ($(grep -o '([A-Za-z]*)' "$OUT/h0-$NAME.log" | head -1)); load $SECS s at $RATE/s; cuts at $CUTS s"
START=$(date +%s)
for at in $CUTS; do
  while [ $(( $(date +%s) - START )) -lt "$at" ]; do sleep 0.2; done
  cut
  log "power cut: all three hosts killed, unsynced writes dropped"
  sleep 5
  for i in 0 1 2; do attach "$i"; start_host "$i"; done
  log "power back: disks remounted, hosts started"
done

wait $DRIVER
CODE=$?
log "driver exit $CODE: $(grep -E '^(PASS|FAIL) ' "$OUT/driver-$NAME.log" | tail -1)"
grep -E '^  account' "$OUT/driver-$NAME.log" | head -10 | tee -a "$LOG"
exit $CODE
