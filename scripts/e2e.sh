#!/usr/bin/env bash
# Builds the images, starts the whole system as docker compose up does, and runs the E2E tests
# against it. Needs only Docker. It uses its own containers, data and passwords, not yours.
#   scripts/e2e.sh [folder]   keeps the traces and the logs of the services in that folder
set -euo pipefail
cd "$(dirname "$0")/.."

output=${1:-$(mktemp -d)}
mkdir -p "$output" # not traces/: Docker creates it, as on the first start of the real system
output=$(cd "$output" && pwd)

export COMPOSE_PROJECT_NAME="portalsync-e2e-$$"
export COMPOSE_FILE="docker-compose.yml:tests/E2E.Tests/docker-compose.e2e.yml"
export E2E_TRACES="$output/traces"
export POSTGRES_PASSWORD=e2e RABBITMQ_PASSWORD=e2e PORTAL_EMAIL=e2e@portal.test PORTAL_PASSWORD=e2e-secret
WORKER_USER=$(id -u); export WORKER_USER
cleanup() {
  docker compose logs --no-color > "$output/services.log" 2>&1 || true
  docker compose down --volumes --rmi local --timeout 5 >/dev/null 2>&1 || true
}
trap cleanup EXIT
trap 'exit 130' INT TERM

docker compose build --quiet
docker compose up --detach --wait --quiet-pull

docker run --rm --init --network "${COMPOSE_PROJECT_NAME}_default" \
  -v "$PWD:/repo:ro" -v "$E2E_TRACES:/system/traces:ro" -v portalsync-dev-nuget:/root/.nuget \
  -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -e E2E_API=http://api:8080 -e E2E_PORTAL=http://vendor-portal:8080 -e E2E_ROOT=/system \
  mcr.microsoft.com/dotnet/sdk:10.0 bash -c '
    set -eo pipefail
    mkdir /work && cd /repo
    tar --exclude=.git --exclude=.env --exclude=bin --exclude=obj -cf - . | tar -C /work -xf -
    cd /work
    dotnet test tests/E2E.Tests -c Release --logger "console;verbosity=normal"'

# The person who started the system must be able to open the traces, and the password must not leak.
traces=$(find "$E2E_TRACES" -name '*.zip')
[ -n "$traces" ] || { echo "No traces in $E2E_TRACES." >&2; exit 1; }
while read -r trace; do cat "$trace" > /dev/null; done <<< "$traces"
docker compose logs --no-color api worker > "$output/api-and-worker.log"
if grep -q "$PORTAL_PASSWORD" "$output/api-and-worker.log"; then
  echo "The portal password is in the logs." >&2
  exit 1
fi
