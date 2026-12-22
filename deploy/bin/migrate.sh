#!/usr/bin/env bash
# migrate.sh <env> — brings the control database and every client database up to date with the API's own migrations
# (the same as on Windows: PosApi.dll --migrate). Additive and safe to run twice; deploy.sh runs it after a backup.
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1
[[ "$(getenv "$e" API_TAG)" != none ]] || { log "No API deployed yet — nothing to migrate."; exit 0; }
dc "$e" up -d db >/dev/null
wait_db "$e"
log "Migrating the control database and every client database…"
dc "$e" run --rm --no-deps -T api --migrate
