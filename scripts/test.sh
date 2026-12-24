#!/usr/bin/env bash
# Runs one group of tests. The groups run at the same time, each with its own PostgreSQL and
# RabbitMQ: on separate machines in CI, in separate containers in scripts/check.sh.
#   scripts/test.sh failures|retries|pauses|rest
set -euo pipefail
cd "$(dirname "$0")/.."

failures="FullyQualifiedName~Integration.Tests.FailureTests"
retries="FullyQualifiedName~Integration.Tests.RetryTests"
pauses="FullyQualifiedName~Integration.Tests.PauseTests"

case "${1:-}" in
  failures) filter="$failures" ;;
  retries) filter="$retries" ;;
  pauses) filter="$pauses" ;;
  # Everything else, so a new test class cannot be left out.
  # The E2E tests need the whole system, so they run with scripts/e2e.sh.
  rest) filter="${failures/\~/!~}&${retries/\~/!~}&${pauses/\~/!~}&FullyQualifiedName!~E2E.Tests" ;;
  *) echo "usage: scripts/test.sh failures|retries|pauses|rest" >&2; exit 2 ;;
esac

dotnet test PortalSync.slnx -c Release --no-build --filter "$filter" --logger "console;verbosity=normal"
