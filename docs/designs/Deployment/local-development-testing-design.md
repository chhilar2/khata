# Local development, testing and debugging design

Implemented for local development and initial HTTP testing. The local Cosmos
emulator remains a compatibility aid, not a substitute for Azure integration
verification. This design complements the
[local run instructions](../../README.md#run-and-debug-locally),
[end-to-end test guide](../../end-to-end-tests.md) and
[deployment design](./code-deployment-design.md).

## Goal and scope

Let a developer run and debug the full Khata stack against isolated local
data, exercise HTTP flows without a Google account, and run repeatable
end-to-end tests without touching the shared Azure development database.
Keep the existing Azure development workflow available for final integration
checks.

## Current state

- The local Functions host uses Azure CLI credentials for Cosmos DB and host
  storage settings; local actions currently use shared Azure development data.
- The frontend runs through Vite on port 5173 and proxies API requests to the
  Functions host on port 7071.
- Unit tests use test doubles, while the end-to-end project currently checks
  only `/api/health`.
- Local Functions debugging uses a published host and attach-to-worker steps.

## Proposed approach

Provide two explicit modes: **Local isolated** for day-to-day work and
**Azure development** for integration checks. Local mode must fail closed if
its Cosmos endpoint is not loopback; never silently fall back to Azure.

1. **Local dependencies:** Add a Docker Compose profile for a Cosmos DB
   emulator and Azurite. A setup script waits for readiness, creates the
   `khata` database and containers with the same partition keys and TTL as
   `infra/main.bicep`, and reports actionable startup errors. Validate the
   emulator supports the transactional batches and ETag conditions used by
   financial writes before treating these tests as authoritative.
2. **Local-only API configuration:** Add an explicit local credential mode
   for the emulator. Keep emulator credentials and any certificate trust
   exception isolated to that client and local configuration; never accept
   the mode in deployed environments. Store settings in ignored
   `local.settings.json`, based on a checked-in example containing no secrets.
3. **Deterministic sign-in:** Add a development identity provider that creates
   a fixed test parent only when both the local mode and an explicit
   development setting are active. It must not be registered in production
   configuration. Keep real Google sign-in available for local verification.
4. **Repeatable flows:** Extend the E2E suite beyond health to cover test
   sign-in, session, profile create/read/update/delete and financial flows
   when explicitly enabled. Use a dedicated test owner and unique request
   IDs; clean up only records created by the run. Financial writes are enabled
   in the emulator settings example for local testing, but remain off by
   default in the application and are not enabled in Azure by this setup.
5. **Debug experience:** Add documented VS Code launch/tasks or scripts to
   start dependencies, publish/start the Functions host, and run Vite. Add a
   single local-test command that checks prerequisites and starts the E2E
   suite against `localhost:7071`. Document how to reset emulator data
   without affecting other environments.

## Security and operations

Local mode must validate a loopback endpoint and reject cloud endpoints before
creating a Cosmos client. Never disable TLS validation globally or permit the
emulator key outside the emulator client. Keep local settings and data out of
build artifacts and commits. The test identity must be impossible to enable
with Azure deployment settings. Clearly label simulated financial data and
ensure tests cannot create real-world transactions.

## Delivery and verification

Implemented: loopback-bound emulator and Azurite Compose services, readiness
and reset scripts, local-only credential mode and test identity, VS Code tasks,
and HTTP tests for sign-in, profile CRUD and the financial-write gate. Settings
reject non-loopback emulator URLs, and emulator/local identity modes require
the Development environment. Local financial test data is disposable through
the explicit volume-reset script.

Verification still required on a Docker-enabled developer machine: start the
emulator, run local E2E flows, confirm Cosmos transactional batch and ETag
behavior, then verify production configuration cannot enable local modes.
Continue using Azure development for Cosmos authorization and deployed
health/sign-in checks.

## Assumptions and open decisions

- Docker is an acceptable local prerequisite; the team must confirm supported
  developer operating systems and CPU architectures.
- The Cosmos emulator may not support every required operation. For any
  unsupported behavior, use Azure development for that integration case while
  keeping other tests isolated.
- The fake local identity is test-only and does not represent verification of
  parent status or a production authentication method.
