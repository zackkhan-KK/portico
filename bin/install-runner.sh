#!/usr/bin/env bash
# Installs the GitHub Actions self-hosted runner for kodekinetics79/Portico on this Mac, as a user LaunchAgent, labelled portico-mac.
# docs/SELF-HOSTED-RUNNER.md is the procedure, the reasons and the rollback; this is the part a script can do.
#
#   bin/install-runner.sh            check prerequisites, download (pinned version, pinned sha256), register, install and start the service
#   bin/install-runner.sh --check    prerequisites only, changes nothing
#   bin/install-runner.sh --remove   stop and uninstall the service, deregister the runner, delete its directory
#
# Needs: gh logged in with admin on the repository (the registration token is fetched with it, used once, never written down), Docker Desktop running,
# Homebrew postgresql@16 (binaries only: every job makes its own cluster with bin/pg16-throwaway.sh), dotnet. No sudo.
# PORTICO_RUNNER_DIR overrides the install directory (default ~/actions-runner-portico).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

REPO=kodekinetics79/Portico
VERSION=2.338.2
# From the v2.338.2 release notes (<!-- BEGIN SHA osx-arm64 -->). Pinned here, not read from GitHub at install time, so a changed asset is refused.
SHA256=25a065af409ffa317ab4d5a3b614dd15fc9c40f2172bc1b35a1b1258e919a388
LABEL=portico-mac
NAME="portico-mac-$(scutil --get LocalHostName 2>/dev/null || hostname -s)"
DIR="${PORTICO_RUNNER_DIR:-$HOME/actions-runner-portico}"
PG16=/opt/homebrew/opt/postgresql@16/bin

die() { echo "install-runner: $*" >&2; exit 1; }
ok() { echo "  ok    $*"; }

check() {
  echo "==> prerequisites"
  [[ "$(uname -s) $(uname -m)" == "Darwin arm64" ]] || die "this installs the osx-arm64 runner; this machine is $(uname -sm)"; ok "macOS arm64"
  command -v gh >/dev/null || die "gh is not on PATH"
  [[ "$(gh repo view "$REPO" --json viewerPermission --jq .viewerPermission 2>&1)" == ADMIN ]] || die "gh is not logged in with ADMIN on $REPO (gh auth status)"; ok "gh: admin on $REPO"
  [[ -x "$PG16/postgres" ]] || die "no $PG16/postgres: brew install postgresql@16"
  [[ "$("$PG16/postgres" --version)" =~ \(PostgreSQL\)\ 16\. ]] || die "$PG16/postgres is not 16"; ok "$("$PG16/postgres" --version)"
  command -v docker >/dev/null && docker info >/dev/null 2>&1 || die "Docker is not running (dotnet test needs it for Testcontainers)"; ok "docker $(docker info --format '{{.ServerVersion}}')"
  [[ -S /var/run/docker.sock || -L /var/run/docker.sock ]] || echo "  NOTE  /var/run/docker.sock is missing: enable Docker Desktop > Advanced > 'Allow the default Docker socket', or put DOCKER_HOST in $DIR/.env"
  command -v dotnet >/dev/null || die "dotnet is not on PATH"; ok "dotnet $(dotnet --version)"
  command -v openssl >/dev/null || die "openssl is not on PATH"
}

case "${1:-}" in
--check) check; exit 0 ;;
--remove)
  [[ -d "$DIR" ]] || die "$DIR does not exist"
  cd "$DIR"
  ./svc.sh stop || true
  ./svc.sh uninstall || true
  tok="$(gh api -X POST "repos/$REPO/actions/runners/remove-token" --jq .token)"
  ./config.sh remove --token "$tok"
  cd / && rm -rf "$DIR"
  echo "removed the runner and $DIR"
  exit 0 ;;
"") ;;
*) sed -n '2,10p' "$0" >&2; exit 64 ;;
esac

check
if [[ -f "$DIR/.runner" ]]; then
  echo "==> already configured in $DIR; (re)starting the service"
  cd "$DIR"
else
  echo "==> runner v$VERSION into $DIR"
  mkdir -p "$DIR"; cd "$DIR"
  tgz="actions-runner-osx-arm64-$VERSION.tar.gz"
  curl -fsSL -o "$tgz" "https://github.com/actions/runner/releases/download/v$VERSION/$tgz"
  got="$(shasum -a 256 "$tgz" | cut -d' ' -f1)"
  [[ "$got" == "$SHA256" ]] || { rm -f "$tgz"; die "sha256 of $tgz is $got, expected $SHA256: refusing it"; }
  ok "sha256 $got"
  tar xzf "$tgz" && rm -f "$tgz"
  # The service runs with this PATH (the runner records it in .path at config time). Homebrew, Docker and dotnet first; postgres 16 is added per job.
  export PATH="/opt/homebrew/bin:/usr/local/bin:/usr/local/share/dotnet:$PATH"
  echo "==> registering as $NAME, label $LABEL"
  tok="$(gh api -X POST "repos/$REPO/actions/runners/registration-token" --jq .token)"
  ./config.sh --unattended --url "https://github.com/$REPO" --token "$tok" --name "$NAME" --labels "$LABEL" --work _work --replace
  unset tok
  # Nothing secret goes in .env: every job makes its own Postgres with a random password (bin/pg16-throwaway.sh). PG* here would point jobs at a shared server.
  # LANG/LC_ALL: launchd gives the service no locale, and postgres on macOS refuses to start without one.
  printf 'LANG=en_US.UTF-8\nLC_ALL=en_US.UTF-8\nDOTNET_CLI_TELEMETRY_OPTOUT=1\nDOTNET_NOLOGO=1\n' > .env
fi
./svc.sh install || true      # "already installed" is not an error here
./svc.sh start
./svc.sh status | tail -3

echo "==> GitHub's view"
for _ in $(seq 1 30); do
  st="$(gh api "repos/$REPO/actions/runners" --jq ".runners[] | select(.name == \"$NAME\") | \"\(.status) \([.labels[].name] | join(\",\"))\"")"
  [[ "$st" == online* ]] && break
  sleep 2
done
echo "  $NAME: ${st:-not registered}"
[[ "$st" == online*"$LABEL"* ]] || die "the runner is not online with label $LABEL"
echo "installed: jobs with runs-on: [self-hosted, $LABEL] now run here"
