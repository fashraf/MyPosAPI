#!/usr/bin/env bash
# restore.sh <env> <backup set> [database] — restores one database (or every database in the set) from
# /opt/mypos/<env>/backups/<set>/. Stops the API meanwhile. See the sets: ls /opt/mypos/<env>/backups
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1; set_dir=${2:?backup set, see: ls /opt/mypos/$1/backups}; only=${3:-}
src="${ROOT:?}/${e:?}/backups/${set_dir:?}"
[[ -d "$src" ]] || { echo "No such backup set: $set_dir" >&2; exit 1; }
dc "$e" up -d db >/dev/null; wait_db "$e"
dc "$e" stop api || true
trap 'dc "$e" start api >/dev/null 2>&1 || true' EXIT
for f in "$src"/*.dump; do
  db=$(basename "$f" .dump)
  [[ -z "$only" || "$only" == "$db" ]] || continue
  if [[ "$(psql_db "$e" postgres -tAc "SELECT 1 FROM pg_database WHERE datname='$db'")" != 1 ]]; then
    psql_db "$e" postgres -c "CREATE DATABASE \"$db\""
  fi
  log "Restoring $db…"
  dc "$e" exec -T db pg_restore -U postgres --clean --if-exists --no-owner -d "$db" "/backups/$set_dir/$db.dump"
done
log "Restored from $set_dir."
