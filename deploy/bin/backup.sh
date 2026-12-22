#!/usr/bin/env bash
# backup.sh <env> [label] — every database (control + each client) with pg_dump into /opt/mypos/<env>/backups/<time>-<label>/,
# each file checked with pg_restore --list. Keeps 14 sets. Off-site copies: Ayn → Backups.
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1; label=${2:-manual}
dc "$e" up -d db >/dev/null; wait_db "$e"
set_dir="$(date -u +%Y%m%d-%H%M%S)-${label//[^A-Za-z0-9._-]/_}"
dest="${ROOT:?}/${e:?}/backups/${set_dir:?}"
mapfile -t dbs < <(psql_db "$e" postgres -tAc "SELECT datname FROM pg_database WHERE NOT datistemplate AND datname NOT IN ('postgres') AND datname NOT LIKE 'restore_check_%' ORDER BY 1")
(( ${#dbs[@]} )) || { log "No databases yet — nothing to back up."; exit 0; }
mkdir -p "$dest"
for db in "${dbs[@]}"; do
  dc "$e" exec -T db pg_dump -U postgres -Fc -Z 6 -f "/backups/$set_dir/$db.dump" "$db"
  dc "$e" exec -T db pg_restore --list "/backups/$set_dir/$db.dump" >/dev/null || { log "Backup of $db is unreadable."; exit 1; }
done
# Keep the newest 14 sets (only folders named like this script names them).
find "${ROOT:?}/${e:?}/backups" -mindepth 1 -maxdepth 1 -type d -regextype posix-extended -regex '.*/[0-9]{8}-[0-9]{6}-[A-Za-z0-9._-]+' -printf '%T@ %p\n' \
  | sort -rn | tail -n +15 | cut -d' ' -f2- | while read -r old; do rm -r -- "${old:?}"; done
log "Backup OK: backups/$set_dir (${#dbs[@]} databases, $(du -sh "$dest" | cut -f1))"
