#!/usr/bin/env bash
# rollback.sh <env>  — puts back the previous release in well under 2 minutes (images and Ayn files are already on
# the server). Run it again to go one more release back. The database is not touched (migrations only ever add).
source "$(dirname "$0")/lib.sh"
need_env "${1:-}"; e=$1
started=$SECONDS
log_file="$ROOT/$e/releases.log"
[[ -f "$log_file" && $(wc -l < "$log_file") -ge 2 ]] || { echo "Nothing to roll back to yet." >&2; exit 1; }
current=$(tail -1 "$log_file"); target=$(tail -2 "$log_file" | head -1)
pick() { grep -oE " $1=[^ ]+" <<<"$target" | cut -d= -f2; }
t_web=$(pick web); t_api=$(pick api); t_ayn=$(pick ayn); t_ayn=${t_ayn:-$(getenv "$e" AYN_TAG)}
log "Rolling $e back: $current  ->  web=$t_web api=$t_api ayn=$t_ayn"
setenv "$e" WEB_TAG "$t_web"; setenv "$e" API_TAG "$t_api"; setenv "$e" AYN_TAG "$t_ayn"
use_ayn "$e" "$t_ayn"
# shellcheck disable=SC2046
dc "$e" up -d --remove-orphans $(services "$e")
if health "$e" 90; then
  echo "$current rolled-back=$(date -u +%FT%TZ)" >> "$ROOT/$e/releases.bad.log"
  sed -i '$ d' "$log_file"
  log "OK: $e is back on web=$t_web api=$t_api ayn=$t_ayn in $((SECONDS - started))s."
else
  log "WARNING: rolled-back version is not healthy. Check: docker compose logs"; exit 1
fi
