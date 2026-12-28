# End-to-end tests

The HTTP tests in `tests/Khata.EndToEndTests` run against a live Functions
host. They cover health and anonymous access in every environment. Additional
local-only scenarios test the development sign-in, managed-profile CRUD and
the financial-write feature gate.

## Run locally with isolated data

Follow [Run and debug locally with isolated data](./README.md#run-and-debug-locally-with-isolated-data)
to start the Cosmos emulator, Azurite, Functions host and Vite frontend.
Then run from the repository root:

```bash
./scripts/test-local-e2e.sh
```

The local tests require `KHATA_API_BASE_URL` to be an HTTP loopback address
and fail if local sign-in is disabled. The script supplies
`http://localhost:7071` and checks API health before running them.

The emulator settings example enables financial actions, and the local suite
tests a deposit. The application's default and Azure settings are unchanged.
To test the disabled feature gate instead, set `FinancialFeatures__Enabled`
to `false` in `src/Khata.Api/local.settings.json`, restart the API, and run:

```bash
KHATA_E2E_FINANCIAL_WRITES=false ./scripts/test-local-e2e.sh
```

The deposit test leaves a local ledger record. Reset only the local
emulator and Azurite data with `./scripts/local-dependencies.sh reset`.

## Run against Azure development

Start the Azure-backed Functions host and set `KHATA_API_BASE_URL` to its
origin:

```bash
KHATA_API_BASE_URL=https://<development-origin> ./scripts/test-e2e.sh
```

The [development deployment workflow](../.github/workflows/deploy-development.yml)
runs this standard subset after deployment. It does not enable local sign-in
or execute local-only write scenarios.

### Live Cosmos store checks

The opt-in live tests exercise the Cosmos stores directly, not the HTTP host
or browser. Use only a development container, with Azure CLI signed in to an
identity granted Cosmos data-plane access. They create synthetic records in
unique partitions and remove those records afterward; interrupted runs may
leave synthetic records behind. Writes consume throughput and may incur costs.
They must not be run against production.

```bash
export KHATA_LIVE_COSMOS_TESTS=true
export KHATA_LIVE_COSMOS_ENDPOINT='<development Cosmos endpoint>'
export KHATA_LIVE_COSMOS_DATABASE=khata
export KHATA_LIVE_COSMOS_CONTAINER=khata-data
dotnet test tests/Khata.UnitTests/Khata.UnitTests.csproj \
  --filter 'FullyQualifiedName~LiveCosmosJourneyTests'
```

These checks cover authentication and account persistence, owner isolation,
journey creation and replay, concurrent creation and same-key creation/undo
retries, chronological pagination, undo and audit, and a profile-deletion race.
They also check internal recovery preparation, guarded execution versus discard,
and acknowledgement. The API and UI are connected, but creation recovery has
a payload mismatch and historical journeys remain disabled. These tests do
not verify deployed API routing, browser workflows, TTL expiry, every race, or
complete server-backed recovery.
Without the explicit opt-in, these tests are skipped.

## Notes

- `dotnet test Khata.sln` also runs the end-to-end project and requires a
  running host plus `KHATA_API_BASE_URL`. To run only unit tests, use
  `./scripts/test.sh`.
- The vNext Cosmos emulator does not enforce authentication and only
  implements a subset of Cosmos DB. Use Azure development to verify
  authentication and authorization behavior.
