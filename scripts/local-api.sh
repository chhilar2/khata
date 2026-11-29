#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

case "${1:-}" in
  "") debug=false ;;
  --debug) debug=true ;;
  *) echo "Usage: $0 [--debug]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then
  echo "Usage: $0 [--debug]" >&2
  exit 2
fi

settings=src/Khata.Api/local.settings.json
if [[ ! -f "$settings" ]]; then
  cp src/Khata.Api/local.settings.emulator.example.json "$settings"
  echo "Created $settings. Review it before continuing."
fi

dotnet publish src/Khata.Api/Khata.Api.csproj -c Debug -o artifacts/api
cp "$settings" artifacts/api/local.settings.json
cd artifacts/api
export AZURE_FUNCTIONS_ENVIRONMENT=Development
export DOTNET_ENVIRONMENT=Development
if [ "$debug" = true ]; then
  exec npx --yes --package azure-functions-core-tools@4 func start --dotnet-isolated-debug
fi
exec npx --yes --package azure-functions-core-tools@4 func start
