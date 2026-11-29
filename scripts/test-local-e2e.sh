#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

export KHATA_API_BASE_URL=http://localhost:7071
curl --fail --silent --show-error "$KHATA_API_BASE_URL/api/health" >/dev/null
dotnet test tests/Khata.LocalEndToEndTests/Khata.LocalEndToEndTests.csproj -c Release
