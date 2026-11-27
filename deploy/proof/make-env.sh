#!/usr/bin/env bash
# PROOF ONLY: writes a throwaway env file with random secrets and a throwaway self-signed certificate (PKCS#12) for the proof overlay.
#   deploy/proof/make-env.sh <dir> <project> <app port> <db port>
# Creates <dir>/env (mode 600) and <dir>/certs/cert.pfx. Nothing here is a deployment secret.
set -euo pipefail
dir="${1:?dir}"; project="${2:?project name}"; port="${3:?app port}"; dbport="${4:?db port}"
mkdir -p "$dir/certs"; chmod 700 "$dir"
secret() { openssl rand -base64 36 | tr -d '/+=\n' | cut -c1-32; }
umask 177
cat > "$dir/env" <<EOF
COMPOSE_PROJECT_NAME=$project
PORTICO_PORT=$port
PROOF_DB_PORT=$dbport
PROOF_CERT_DIR=$dir/certs
POSTGRES_DB=portico
POSTGRES_PASSWORD=$(secret)
PORTICO_APP_PASSWORD=$(secret)
PORTICO_AUTH_PASSWORD=$(secret)
PORTICO_SCANNER_PASSWORD=$(secret)
PORTICO_APP_POOL=30
PORTICO_AUTH_POOL=10
PORTICO_SCANNER_POOL=4
PORTICO_BASE_DOMAIN=portico.localhost
PORTICO_HEALTH_HOST=lakeforest.portico.localhost
ATTACHMENTS_IP_HASH_KEY=$(secret)$(secret)
INTAKE_BODY_DEADLINE_SECONDS=20
EOF
if [[ ! -f "$dir/certs/cert.pfx" ]]; then
  openssl req -x509 -newkey rsa:2048 -nodes -keyout "$dir/certs/key.pem" -out "$dir/certs/cert.pem" -days 2 -subj "/CN=lakeforest.localhost" \
    -addext "subjectAltName=DNS:lakeforest.localhost,DNS:othercity.localhost,DNS:lakeforest.portico.localhost,DNS:localhost" 2>/dev/null
  openssl pkcs12 -export -out "$dir/certs/cert.pfx" -inkey "$dir/certs/key.pem" -in "$dir/certs/cert.pem" -passout pass:proof
  chmod 644 "$dir/certs/cert.pfx"; chmod 755 "$dir/certs"
fi
echo "wrote $dir/env and $dir/certs/cert.pfx (project $project, app 127.0.0.1:$port, db 127.0.0.1:$dbport)"
