#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

compose=(docker compose -f docker-compose.local.yml)

case "${1:-up}" in
  up)
    "${compose[@]}" up -d
    for _ in {1..90}; do
      if curl --fail --silent http://localhost:8080/ready >/dev/null; then
        if curl --silent --output /dev/null http://localhost:10000; then
          echo "Local Cosmos DB emulator and Azurite are ready."
          exit 0
        fi
      fi
      sleep 2
    done
    "${compose[@]}" logs cosmos azurite
    echo "Local Cosmos DB emulator and Azurite did not become ready." >&2
    exit 1
    ;;
  down)
    "${compose[@]}" down
    ;;
  reset)
    echo "Removing only the local Cosmos emulator and Azurite containers and volumes."
    "${compose[@]}" down --volumes
    ;;
  *)
    echo "Usage: $0 [up|down|reset]" >&2
    exit 2
    ;;
esac
