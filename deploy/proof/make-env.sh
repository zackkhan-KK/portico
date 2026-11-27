#!/usr/bin/env bash
# PROOF ONLY: writes a throwaway env file with random secrets and a throwaway self-signed certificate (PEM, wildcard) for the proof overlay's proxy.
#   deploy/proof/make-env.sh <dir> <project> <app port> <db port> <tls port> <http port>
# Creates <dir>/env (mode 600) and <dir>/certs/{cert,key}.pem. Nothing here is a deployment secret.
#   app port   the app's own published loopback port (what a TLS proxy on the VM would forward to)
#   tls port   the proof proxy's HTTPS port (what the browser-facing specs use); http port: its port 80
set -euo pipefail
dir="${1:?dir}"; project="${2:?project name}"; port="${3:?app port}"; dbport="${4:?db port}"; tlsport="${5:?tls port}"; httpport="${6:?http port}"
mkdir -p "$dir/certs"; chmod 700 "$dir"
secret() { openssl rand -base64 36 | tr -d '/+=\n' | cut -c1-32; }
umask 177
cat > "$dir/env" <<EOF
COMPOSE_PROJECT_NAME=$project
PORTICO_PORT=$port
PROOF_DB_PORT=$dbport
PROOF_TLS_PORT=$tlsport
PROOF_HTTP_PORT=$httpport
PROOF_CERT_DIR=$dir/certs
POSTGRES_DB=portico
POSTGRES_PASSWORD=$(secret)
PORTICO_APP_PASSWORD=$(secret)
PORTICO_AUTH_PASSWORD=$(secret)
PORTICO_SCANNER_PASSWORD=$(secret)
PORTICO_APP_POOL=30
PORTICO_AUTH_POOL=10
PORTICO_SCANNER_POOL=4
PORTICO_TRUSTED_PROXY=172.28.0.1
PORTICO_BASE_DOMAIN=portico.localhost
PORTICO_HEALTH_HOST=lakeforest.portico.localhost
ATTACHMENTS_IP_HASH_KEY=$(secret)$(secret)
INTAKE_BODY_DEADLINE_SECONDS=20
EOF
if ! openssl x509 -noout -ext subjectAltName -in "$dir/certs/cert.pem" 2>/dev/null | grep -q '\*\.portico\.localhost'; then
  # *.localhost for the older trees' tenant hosts (lakeforest.localhost), *.portico.localhost for the proxied tiers (the base domain is portico.localhost: a tenant is its first label)
  openssl req -x509 -newkey rsa:2048 -nodes -keyout "$dir/certs/key.pem" -out "$dir/certs/cert.pem" -days 2 -subj "/CN=lakeforest.localhost" \
    -addext "subjectAltName=DNS:*.localhost,DNS:*.portico.localhost,DNS:localhost,DNS:lakeforest.localhost,DNS:othercity.localhost" 2>/dev/null
  rm -f "$dir/certs/cert.pfx"
fi
if [[ ! -f "$dir/certs/cert.pfx" ]]; then
  openssl pkcs12 -export -out "$dir/certs/cert.pfx" -inkey "$dir/certs/key.pem" -in "$dir/certs/cert.pem" -passout pass:proof   # for the direct-TLS overlay (Kestrel wants a PFX)
fi
chmod 644 "$dir/certs/cert.pem" "$dir/certs/key.pem" "$dir/certs/cert.pfx"; chmod 755 "$dir/certs"   # the containers read them as their own users
echo "wrote $dir/env and $dir/certs (project $project, app 127.0.0.1:$port, tls proxy 127.0.0.1:$tlsport, http 127.0.0.1:$httpport, db 127.0.0.1:$dbport)"
