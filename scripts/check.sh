#!/usr/bin/env bash
# Runs every check of the project. Needs only Docker: no .NET SDK, no browser.
#   scripts/check.sh         style, lint, vulnerable packages, build and all tests
#   scripts/check.sh --fix   applies the style fixes, then runs the same checks
set -uo pipefail
cd "$(dirname "$0")/.."

case "${1:-}" in
  ""|--fix) ;;
  *) echo "usage: scripts/check.sh [--fix]" >&2; exit 2 ;;
esac
docker info >/dev/null 2>&1 || { echo "Docker is not running." >&2; exit 2; }

# The image must match the Playwright package, or the browser is not found.
playwright=$(sed -n 's/.*"Microsoft.Playwright" Version="\([^"]*\)".*/\1/p' src/Worker/Worker.csproj)
[ -n "$playwright" ] || { echo "No Microsoft.Playwright version in src/Worker/Worker.csproj." >&2; exit 2; }
image="mcr.microsoft.com/playwright/dotnet:v$playwright-noble"

id="portalsync-check-$$"
logs=$(mktemp -d)
cleanup() {
  docker rm -f "$id-postgres" "$id-rabbitmq" "$id-style" "$id-test" >/dev/null 2>&1
  docker network rm "$id" >/dev/null 2>&1
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# Every step works on a copy inside the container, so bin and obj never reach the repository.
in_container() { # name, docker options..., -- script
  local name=$1; shift
  local options=()
  while [ "$1" != "--" ]; do options+=("$1"); shift; done
  docker run --rm --init --name "$id-$name" -v "$PWD:/repo:ro" -v portalsync-dev-nuget:/root/.nuget \
    -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 ${options[@]+"${options[@]}"} "$image" bash -c "
      set -eo pipefail
      mkdir /work && cd /repo
      tar --exclude=.git --exclude=.env --exclude=bin --exclude=obj -cf - . | tar -C /work -xf -
      cd /work
      $2"
}

if [ "${1:-}" = "--fix" ]; then
  echo "Applying style fixes"
  in_container style -v "$PWD:/out" -- '
    dotnet format PortalSync.slnx
    find src tests -name "*.cs" -not -path "*/obj/*" -not -path "*/bin/*" | while read -r file; do
      cmp -s "$file" "/out/$file" || { cp "$file" "/out/$file"; echo "fixed $file"; }
    done' || exit 1
fi

check_style() {
  in_container style -- '
    dotnet restore PortalSync.slnx
    dotnet format PortalSync.slnx --no-restore --verify-no-changes
    dotnet list PortalSync.slnx package --vulnerable --include-transitive | tee /tmp/packages
    ! grep -q "has the following vulnerable packages" /tmp/packages'
}

check_compose() {
  POSTGRES_PASSWORD=x RABBITMQ_PASSWORD=x PORTAL_EMAIL=x PORTAL_PASSWORD=x docker compose config --quiet
}

check_tests() {
  docker network create "$id" >/dev/null &&
  docker run -d --name "$id-postgres" --network "$id" -e POSTGRES_PASSWORD=test postgres:18 >/dev/null &&
  docker run -d --name "$id-rabbitmq" --hostname rabbitmq --network "$id" \
    -e RABBITMQ_DEFAULT_USER=test -e RABBITMQ_DEFAULT_PASS=test rabbitmq:4.3-management >/dev/null || return 1
  in_container test --ipc=host --network "$id" \
    -e TEST_POSTGRES="Host=$id-postgres;Username=postgres;Password=test" \
    -e TEST_RABBITMQ="amqp://test:test@$id-rabbitmq" -- "
    dotnet build PortalSync.slnx -c Release
    for server in $id-postgres/5432 $id-rabbitmq/5672; do
      for i in \$(seq 60); do (echo > /dev/tcp/\$server) 2>/dev/null && break; sleep 1; done
    done
    dotnet test PortalSync.slnx -c Release --no-build --logger 'console;verbosity=normal'"
}

check_style > "$logs/style.log" 2>&1 & style=$!
check_compose > "$logs/compose.log" 2>&1 & compose=$!
check_tests > "$logs/test.log" 2>&1 & tests=$!

failed=0
report() { # name, exit code, log
  if [ "$2" -eq 0 ]; then
    echo "PASS  $1"
  else
    failed=1
    echo "FAIL  $1   full log: $3"
    grep -E "error|FAIL|Failed |Expected|Actual|Error Message|^   > " "$3" | grep -v "Database.Connection" | sort -u | cut -c1-300 | head -25
  fi
}
wait "$compose"; report "docker-compose.yml" $? "$logs/compose.log"
wait "$style"; report "style, lint and vulnerable packages" $? "$logs/style.log"
wait "$tests"; report "build and tests" $? "$logs/test.log"
grep -E "^(Total tests| +(Passed|Failed|Skipped)):" "$logs/test.log" || true
exit $failed
