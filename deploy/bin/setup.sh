#!/usr/bin/env bash
# setup.sh <env> --pos <host> --api <host> --ayn <host> --root <domain> [--email you@x] [--no-https]
# Run once per environment on a fresh Ubuntu server, as root. Safe to run again (keeps existing secrets).
#   sudo bash setup.sh production --pos dashboard.nazad.sa --api api.nazad.sa --ayn ayn.nazad.sa --root nazad.sa --email you@nazad.sa
# Installs Docker, nginx and certbot; creates /opt/mypos/<env> with a .env of fresh random secrets; writes the nginx
# sites for the three addresses (+ every client at *.<root>); opens the firewall (22, 80, 443 only); nightly backup;
# HTTPS certificates for the addresses that already point here. The first deploys from GitHub start the apps.
set -euo pipefail
e=${1:?staging|production}; shift
[[ "$e" =~ ^(staging|production)$ ]] || { echo "first argument: staging or production" >&2; exit 2; }
pos="" api="" ayn="" root="" email="" https=1
while (( $# )); do
  case "$1" in
    --pos) pos=$2; shift 2 ;;
    --api) api=$2; shift 2 ;;
    --ayn) ayn=$2; shift 2 ;;
    --root) root=$2; shift 2 ;;
    --email) email=$2; shift 2 ;;
    --no-https) https=0; shift ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
[[ -n "$pos" && -n "$api" && -n "$ayn" && -n "$root" ]] || { echo "need --pos, --api, --ayn and --root" >&2; exit 2; }
ROOT=${MYPOS_ROOT:-/opt/mypos}
base="${ROOT:?}/${e:?}"
say() { echo; echo "== $*"; }

say "1/6 Docker, nginx, certbot"
export DEBIAN_FRONTEND=noninteractive
command -v docker >/dev/null || curl -fsSL https://get.docker.com | sh
systemctl enable --now docker
apt-get update -qq
apt-get install -y -qq nginx certbot python3-certbot-nginx ufw >/dev/null
systemctl enable --now nginx

say "2/6 $base and its secrets"
mkdir -p "$base/backups" "$base/backups-offsite" "$base/ayn/releases" "$ROOT/bin"
chmod 700 "$base/backups"
rnd() { tr -dc 'A-Za-z0-9' </dev/urandom | head -c "$1" || true; }
if [[ ! -f "$base/.env" ]]; then
  ports=(8080 5101 8090 5432); [[ "$e" == staging ]] && ports=(8081 5201 8091 5433)
  aspnet=Production; limit=10; [[ "$e" == staging ]] && { aspnet=Staging; limit=60; }
  umask 077
  cat > "$base/.env" <<ENV
ENV_NAME=$e
ASPNET_ENV=$aspnet
POS_HOST=$pos
API_HOST=$api
AYN_HOST=$ayn
ROOT_DOMAIN=$root
WEB_PORT=${ports[0]}
API_PORT=${ports[1]}
AYN_PORT=${ports[2]}
DB_PORT=${ports[3]}
WEB_IMAGE=ghcr.io/fashraf/mypos-web
WEB_TAG=none
API_IMAGE=ghcr.io/fashraf/mypos-api
API_TAG=none
AYN_TAG=none
CONTROL_DB=mypos_control
MAIN_DB=posmain
DB_PASSWORD=$(rnd 32)
JWT_SIGNING_KEY=$(rnd 64)
SECRETS_KEY=$(rnd 48)
AUTH_PERMIT_LIMIT=$limit
KEEP_RELEASES=5
ENV
  umask 022
  echo "   Created $base/.env with new random secrets."
  echo "   Keep a copy of SECRETS_KEY and JWT_SIGNING_KEY (sudo cat $base/.env) in your password manager."
else
  # Addresses may change; secrets never do.
  sed -i "s|^POS_HOST=.*|POS_HOST=$pos|; s|^API_HOST=.*|API_HOST=$api|; s|^AYN_HOST=.*|AYN_HOST=$ayn|; s|^ROOT_DOMAIN=.*|ROOT_DOMAIN=$root|" "$base/.env"
  echo "   Kept $base/.env (addresses updated)."
fi
here=$(cd "$(dirname "$0")" && pwd)
if [[ -f "$here/../compose.yml" ]]; then cp "$here/../compose.yml" "$base/compose.yml"; cp "$here/../ayn.conf" "$base/ayn.conf"; fi
if [[ "$here" != "$ROOT/bin" ]]; then install -m 755 "$here"/*.sh "$ROOT/bin/"; fi
if [[ ! -e "$base/ayn/current" ]]; then
  mkdir -p "$base/ayn/releases/none"
  echo '<!doctype html><title>Ayn</title><p>Ayn appears here after its first deploy.</p>' > "$base/ayn/releases/none/index.html"
  ln -sfn "releases/none" "$base/ayn/current"
fi

say "3/6 nginx: $pos (+ *.$root), $api, $ayn"
web_port=$(grep -E '^WEB_PORT=' "$base/.env" | cut -d= -f2)
api_port=$(grep -E '^API_PORT=' "$base/.env" | cut -d= -f2)
ayn_port=$(grep -E '^AYN_PORT=' "$base/.env" | cut -d= -f2)
# One site per address. Port 80 serves the certificate check and moves everything else to HTTPS once the address
# has its own certificate (/etc/letsencrypt/live/<first name>/); port 443 uses exactly that certificate. Written whole
# by this script every time (certbot only fetches certificates: "certonly"), so a wildcard name on the POS site can
# never make another address show the POS certificate again.
site() { # name, server names, local port
  local file="/etc/nginx/sites-available/mypos-$e-$1.conf" first="${2%% *}"
  local live="/etc/letsencrypt/live/$first"
  local proxy="        proxy_pass http://127.0.0.1:$3;
        proxy_http_version 1.1;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto \$scheme;
        proxy_read_timeout 300s;"
  if [[ -f "$live/fullchain.pem" ]]; then
    cat > "$file" <<NGINX
# Nazad $e — $1. Written by /opt/mypos/bin/setup.sh (run it again to rewrite).
server {
    listen 80;
    listen [::]:80;
    server_name $2;
    location /.well-known/acme-challenge/ { root /var/www/html; }
    location / { return 301 https://\$host\$request_uri; }
}
server {
    listen 443 ssl;
    listen [::]:443 ssl;
    server_name $2;
    ssl_certificate $live/fullchain.pem;
    ssl_certificate_key $live/privkey.pem;
    include /etc/letsencrypt/options-ssl-nginx.conf;
    client_max_body_size 25m;
    location / {
$proxy
    }
}
NGINX
  else
    cat > "$file" <<NGINX
# Nazad $e — $1. Written by /opt/mypos/bin/setup.sh; HTTPS is added when the address has its certificate.
server {
    listen 80;
    listen [::]:80;
    server_name $2;
    client_max_body_size 25m;
    location /.well-known/acme-challenge/ { root /var/www/html; }
    location / {
$proxy
    }
}
NGINX
  fi
  ln -sfn "$file" "/etc/nginx/sites-enabled/mypos-$e-$1.conf"
}
site pos "$pos *.$root" "$web_port"
site api "$api" "$api_port"
site ayn "$ayn" "$ayn_port"
rm -f /etc/nginx/sites-enabled/default
# Security headers and no version number, for every site on this server (checked by the Security run: SEC-MOD-03, SEC-MIN-01).
cat > /etc/nginx/conf.d/mypos-security.conf <<'NGINX'
# Written by /opt/mypos/bin/setup.sh
server_tokens off;
add_header Strict-Transport-Security "max-age=31536000; includeSubDomains" always;
add_header X-Content-Type-Options "nosniff" always;
add_header X-Frame-Options "SAMEORIGIN" always;
add_header Referrer-Policy "strict-origin-when-cross-origin" always;
add_header Permissions-Policy "geolocation=(), microphone=()" always;
NGINX
mkdir -p /var/www/html
nginx -t && systemctl reload nginx

say "4/6 Firewall: SSH, HTTP, HTTPS only (the database is never reachable from outside)"
if [[ "${SKIP_FIREWALL:-0}" == 1 ]]; then echo "   skipped (SKIP_FIREWALL=1, test machine)"; else
  ufw allow OpenSSH >/dev/null; ufw allow 'Nginx Full' >/dev/null; ufw --force enable >/dev/null
  ufw status | sed 's/^/   /'
fi

say "5/6 Nightly server backup at 02:30 (every database, keeps 14 sets); off-site copies: Ayn → Backups"
echo "30 2 * * * root $ROOT/bin/backup.sh $e nightly >> /var/log/mypos-backup-$e.log 2>&1" > "/etc/cron.d/mypos-backup-$e"
chmod 644 "/etc/cron.d/mypos-backup-$e"

say "6/6 HTTPS"
if (( https )); then
  me=$(curl -fsS -4 -m 10 https://ifconfig.me 2>/dev/null || true)
  mail=(--register-unsafely-without-email); [[ -n "$email" ]] && mail=(-m "$email")
  for h in "$pos" "$api" "$ayn"; do
    ip=$(getent ahostsv4 "$h" | awk 'NR==1{print $1}' || true)
    if [[ -n "$me" && "$ip" == "$me" ]]; then
      # Fetch only (certonly, webroot): the site files below are written by this script, one certificate each.
      certbot certonly -n --agree-tos --webroot -w /var/www/html --cert-name "$h" "${mail[@]}" -d "$h" >/dev/null && echo "   certificate: $h"
    else
      echo "   $h points to '${ip:-nowhere}', not this server (${me:-unknown}): add its DNS record, wait, then run setup again."
    fi
  done
  site pos "$pos *.$root" "$web_port"
  site api "$api" "$api_port"
  site ayn "$ayn" "$ayn_port"
  [[ -f /etc/letsencrypt/options-ssl-nginx.conf ]] || curl -fsS -m 20 -o /etc/letsencrypt/options-ssl-nginx.conf \
    https://raw.githubusercontent.com/certbot/certbot/master/certbot-nginx/certbot_nginx/_internal/tls_configs/options-ssl-nginx.conf
  nginx -t && systemctl reload nginx
  for h in "$pos" "$api" "$ayn"; do [[ -f "/etc/letsencrypt/live/$h/fullchain.pem" ]] && echo "   HTTPS on: https://$h"; done
else
  echo "   skipped (--no-https)"
fi
echo
echo "Environment $e is ready. Next: release the API, POSMAIN and Ayn from GitHub, then once:"
echo "   sudo $ROOT/bin/saas-init.sh $e <your email> \"<business name>\""
