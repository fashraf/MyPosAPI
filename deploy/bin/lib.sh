#!/usr/bin/env bash
# Shared helpers for the Nazad deploy scripts (Linux + Docker). Every script takes the environment first: staging | production.
set -euo pipefail
ROOT="${MYPOS_ROOT:-/opt/mypos}"

need_env() {
  [[ "${1:-}" =~ ^(staging|production)$ ]] || { echo "usage: $(basename "$0") staging|production ..." >&2; exit 2; }
  [[ -f "$ROOT/$1/.env" ]] || { echo "No $ROOT/$1/.env — run setup for this environment first." >&2; exit 2; }
}
dc()      { local e=$1; shift; docker compose --project-directory "$ROOT/$e" -f "$ROOT/$e/compose.yml" --env-file "$ROOT/$e/.env" "$@"; }
getenv()  { grep -E "^$2=" "$ROOT/$1/.env" | tail -1 | cut -d= -f2-; }
setenv()  { local f="$ROOT/$1/.env"; if grep -qE "^$2=" "$f"; then sed -i "s|^$2=.*|$2=$3|" "$f"; else echo "$2=$3" >> "$f"; fi; }
log()     { echo "[$(date -u +%H:%M:%S)] $*"; }
wait_db() { local _; for _ in $(seq 1 60); do dc "$1" exec -T db pg_isready -U postgres >/dev/null 2>&1 && return 0; sleep 2; done; log "The database did not start."; return 1; }
psql_db() { local e=$1 db=$2; shift 2; dc "$e" exec -T db psql -U postgres -d "$db" -v ON_ERROR_STOP=1 "$@"; }

# Containers that should run: the database always, each app once it has been deployed.
services() {
  local e=$1 s=(db)
  [[ "$(getenv "$e" API_TAG)" != none ]] && s+=(api)
  [[ "$(getenv "$e" WEB_TAG)" != none ]] && s+=(web)
  [[ "$(getenv "$e" AYN_TAG)" != none ]] && s+=(ayn)
  echo "${s[@]}"
}

# Points ayn/current at a release folder (the ayn container reads through it, so no restart is needed).
use_ayn() { local e=$1 tag=$2; [[ "$tag" != none && -d "$ROOT/$e/ayn/releases/$tag" ]] && ln -sfn "releases/$tag" "$ROOT/$e/ayn/current"; return 0; }

# Healthy = every deployed app answers on its local port, and the API reaches the database.
health() {
  local e=$1 wait=${2:-120} end ok
  end=$((SECONDS + wait))
  while (( SECONDS < end )); do
    ok=1
    if [[ "$(getenv "$e" API_TAG)" != none ]]; then
      curl -fsS -m 5 "http://127.0.0.1:$(getenv "$e" API_PORT)/health" >/dev/null 2>&1 || ok=0
      # The database check needs the main client, which saas-init.sh creates after the first API deploy.
      if [[ -f "$ROOT/$e/.saas-ready" ]]; then
        curl -fsS -m 5 "http://127.0.0.1:$(getenv "$e" API_PORT)/health/db" >/dev/null 2>&1 || ok=0
      fi
    fi
    if [[ "$(getenv "$e" WEB_TAG)" != none ]]; then
      curl -fsS -m 5 "http://127.0.0.1:$(getenv "$e" WEB_PORT)/" >/dev/null 2>&1 || ok=0
    fi
    if [[ "$(getenv "$e" AYN_TAG)" != none ]]; then
      curl -fsS -m 5 "http://127.0.0.1:$(getenv "$e" AYN_PORT)/" >/dev/null 2>&1 || ok=0
    fi
    (( ok )) && return 0
    sleep 3
  done
  return 1
}

record()  { echo "$(date -u +%FT%TZ) web=$(getenv "$1" WEB_TAG) api=$(getenv "$1" API_TAG) ayn=$(getenv "$1" AYN_TAG) by=${2:-manual}" >> "$ROOT/$1/releases.log"; }

# Keep the last KEEP_RELEASES images of each app and Ayn releases, so rollback never has to download anything.
prune_images() {
  local e=$1 keep repo current
  keep=$(getenv "$e" KEEP_RELEASES); keep=${keep:-5}
  for repo in "$(getenv "$e" WEB_IMAGE)" "$(getenv "$e" API_IMAGE)"; do
    docker image ls "$repo" --format '{{.CreatedAt}}\t{{.Repository}}:{{.Tag}}' | sort -r | tail -n +$((keep * 2 + 1)) | cut -f2 \
      | xargs -r docker image rm >/dev/null 2>&1 || true
  done
  current=$(getenv "$e" AYN_TAG)
  find "${ROOT:?}/${e:?}/ayn/releases" -mindepth 1 -maxdepth 1 -type d ! -name none ! -name "$current" -printf '%T@ %p\n' 2>/dev/null \
    | sort -rn | tail -n +$((keep + 1)) | cut -d' ' -f2- | while read -r old; do rm -r -- "${old:?}"; done
}
