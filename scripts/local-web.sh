#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../src/Khata.Web"

export VITE_LOCAL_AUTH=true
exec npm run dev -- --port 5173 --strictPort
