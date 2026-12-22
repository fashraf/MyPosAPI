#!/usr/bin/env bash
# deploy.sh <env> [web=<tag>] [api=<tag>] [ayn=<tag>]
# Pulls the new image(s) (Ayn: its files must already be in ayn/releases/<tag>), backs up every database and runs
# the migrations when the API changes, swaps containers, checks health, and puts the previous version back
# automatically if the new one is not healthy.
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1; shift
started=$SECONDS
prev_web=$(getenv "$e" WEB_TAG); prev_api=$(getenv "$e" API_TAG); prev_ayn=$(getenv "$e" AYN_TAG)
new_web=$prev_web; new_api=$prev_api; new_ayn=$prev_ayn
for kv in "$@"; do
  case "$kv" in
    web=*) new_web=${kv#web=} ;;
    api=*) new_api=${kv#api=} ;;
    ayn=*) new_ayn=${kv#ayn=} ;;
    *) echo "unknown argument: $kv" >&2; exit 2 ;;
  esac
done
if [[ "$new_ayn" != none && ! -f "$ROOT/$e/ayn/releases/$new_ayn/index.html" ]]; then log "Ayn $new_ayn has no files in ayn/releases/$new_ayn."; exit 1; fi
log "Deploying $e: web $prev_web -> $new_web, api $prev_api -> $new_api, ayn $prev_ayn -> $new_ayn"
setenv "$e" WEB_TAG "$new_web"; setenv "$e" API_TAG "$new_api"; setenv "$e" AYN_TAG "$new_ayn"

restore() {
  setenv "$e" WEB_TAG "$prev_web"; setenv "$e" API_TAG "$prev_api"; setenv "$e" AYN_TAG "$prev_ayn"
  use_ayn "$e" "$prev_ayn"
  # shellcheck disable=SC2046
  dc "$e" up -d $(services "$e") || true
}

changed=()
[[ "$new_web" != "$prev_web" && "$new_web" != none ]] && changed+=(web)
[[ "$new_api" != "$prev_api" && "$new_api" != none ]] && changed+=(api)
# NO_PULL=1: images built on this machine (the kit's own test run).
if (( ${#changed[@]} )) && [[ "${NO_PULL:-0}" != 1 ]] && ! dc "$e" pull "${changed[@]}"; then log "Pull failed — nothing changed."; restore; exit 1; fi

if [[ "$new_api" != none && ( "$new_api" != "$prev_api" || ! -f "$ROOT/$e/releases.log" ) ]]; then
  "$(dirname "$0")/backup.sh" "$e" "pre-$new_api" || { log "Backup failed — deploy stopped, nothing changed."; restore; exit 1; }
  "$(dirname "$0")/migrate.sh" "$e" || { log "Migration failed — old version keeps running."; restore; exit 1; }
fi

use_ayn "$e" "$new_ayn"
# shellcheck disable=SC2046
dc "$e" up -d --remove-orphans $(services "$e")
if health "$e" 150; then
  record "$e" "${DEPLOYED_BY:-manual}"
  prune_images "$e"
  log "OK: $e is healthy on web=$new_web api=$new_api ayn=$new_ayn ($((SECONDS - started))s)."
else
  log "New version is NOT healthy — rolling back to web=$prev_web api=$prev_api ayn=$prev_ayn."
  dc "$e" logs --tail 80 api web ayn || true
  restore
  if health "$e" 90; then log "Rolled back, previous version healthy."; else log "WARNING: previous version is not healthy either."; fi
  exit 1
fi
