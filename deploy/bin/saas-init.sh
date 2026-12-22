#!/usr/bin/env bash
# saas-init.sh <env> <admin email> "<main business name>" — once, after the first API deploy:
# creates the main client's database, brings every database up to date, lists it as client "main" (served at
# POS_HOST) and creates your Ayn account. Its one-time password is printed once: write it down.
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1; email=${2:?admin email}; name=${3:-Nazad}
[[ "$(getenv "$e" API_TAG)" != none ]] || { echo "Release the API first (GitHub), then run this." >&2; exit 2; }
main=$(getenv "$e" MAIN_DB); pw=$(getenv "$e" DB_PASSWORD)
dc "$e" up -d db >/dev/null; wait_db "$e"
if [[ "$(psql_db "$e" postgres -tAc "SELECT 1 FROM pg_database WHERE datname='$main'")" != 1 ]]; then
  psql_db "$e" postgres -c "CREATE DATABASE \"$main\""
fi
"$(dirname "$0")/migrate.sh" "$e"
log "Listing $main as client 'main'…"
dc "$e" run --rm --no-deps -T -e "ConnectionStrings__PosMain=Host=db;Port=5432;Database=$main;Username=postgres;Password=$pw" api --register-main main "$name"
dc "$e" run --rm --no-deps -T api --migrate
log "Creating the Ayn account $email (write down the one-time password below)…"
dc "$e" run --rm --no-deps -T api --create-admin "$email" "Super admin"
dc "$e" up -d api
touch "$ROOT/$e/.saas-ready"
log "Done. Sign in at https://$(getenv "$e" AYN_HOST) and change the password."
