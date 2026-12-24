#!/usr/bin/env bash
# Checks the code style and looks for known vulnerable packages. Needs the .NET SDK, so CI runs it
# directly and scripts/check.sh runs it in a container.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet restore PortalSync.slnx
dotnet format PortalSync.slnx --no-restore --verify-no-changes
packages=$(dotnet list PortalSync.slnx package --vulnerable --include-transitive)
echo "$packages"
if grep -q "has the following vulnerable packages" <<< "$packages"; then
  exit 1
fi
