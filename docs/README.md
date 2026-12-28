# MoneySprout

MoneySprout (the Khata codebase) is a starter portal for parents to manage their children's ledgers;
children do not access the portal directly. Google sign-in and server-side
sessions use Cosmos DB. Account holders can manage profiles for themselves
or dependents; only the creator can access a profile. Balance and ledger APIs
are in progress, with financial writes disabled by default; investments, gig
jobs and their profile page are **not implemented**. Anonymous `GET /api/health` is a liveness check and does not
check authentication or the database.

## Structure

- `src/Khata.Api` - Azure Functions v4 isolated .NET worker and HTTP endpoints.
- `src/Khata.Application` - authentication service and use cases.
- `src/Khata.Domain` - domain model.
- `src/Khata.Infrastructure` - Google identity and Cosmos DB access.
- `src/Khata.Web` - React frontend built with Vite.
- `tests/Khata.UnitTests` - isolated .NET unit tests.
- `tests/Khata.EndToEndTests` - HTTP tests against a running Functions host.
- `scripts` - Bash build, test, and publish entry points.

Banking domain models and features remain to be designed and implemented.

## Feature designs

The repository includes a [feature-design skill](../.github/skills/feature-design/SKILL.md)
for creating concise proposals under `docs/designs/`. In Copilot Chat, select
`/feature-design` and provide the feature requirements or a link to their
file. For example: `/feature-design revise docs/designs/Auth/user-login-design.md`.
Copilot may also load the skill automatically for a matching request.

Edit the skill's `SKILL.md` to change the workflow or proposal format for
future designs. In VS Code, use **Chat: Open Customizations** and select
**Skills** to inspect workspace skills.

The [deployment designs](./designs/Deployment/resource-deployment-design.md)
describe the keyless Azure development setup. The
[managed profiles design](./designs/Profiles/managed-profiles-design.md)
describes the profile API and its data lifecycle.

## Prerequisites

- .NET 10 SDK (10.0.100 or later in the 10.0 feature bands).
- Node.js 20.19+ or 22.12+ and npm.
- Docker with the Compose plugin for the isolated local database and storage.
- [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local)
  for running the API locally.
- Azure CLI and an Azure subscription only if using the shared Azure
  development environment or deploying resources.
- Bash for the scripts below (on Windows, use a Bash environment).

On macOS, install Core Tools with [Homebrew](https://brew.sh/):

```bash
brew tap azure/functions
brew install azure-functions-core-tools@4
func --version
```

The local API script downloads Core Tools into npm's cache with `npx` if it is
not installed globally.

## Build and test

From the repository root:

```bash
./scripts/build.sh       # restore and build the .NET solution and React app
./scripts/test.sh        # run .NET unit tests
npm --prefix src/Khata.Web test  # run frontend tests after installing dependencies
./scripts/publish.sh     # publish API and build frontend
```

The build requires access to NuGet and npm. The end-to-end project requires a
running host; `dotnet test Khata.sln` therefore also requires
`KHATA_API_BASE_URL`. To run only unit tests, use `./scripts/test.sh`.

## Run and debug locally with isolated data

Start the Cosmos DB emulator and Azurite (Functions host storage) in Docker.
The host ports are bound to loopback; the emulator's vNext image does not
enforce authentication and is for development only.

```bash
./scripts/local-dependencies.sh up
cp src/Khata.Api/local.settings.emulator.example.json src/Khata.Api/local.settings.json
```

The copy command replaces existing local settings; back them up first if needed.
If you already use the emulator configuration, set
`Cosmos__Container` to `khata-data` in your existing local settings. Set
`FinancialFeatures__Enabled` to `true` only for local financial tests, then
restart the API. The new container starts empty; old authentication and
managed-profile data is not migrated.

In separate terminals, start the API and frontend:

```bash
./scripts/local-api.sh
```

```bash
cd src/Khata.Web
npm ci       # first run only
cd ../..
./scripts/local-web.sh
```

The API script publishes the host, copies local settings into ignored
`artifacts/api`, and starts Functions Core Tools. In VS Code, use
**Khata: Start local dependencies**, **Khata: Start local API** and
**Khata: Start local web** from Tasks. To debug C#, run
**Attach to Functions .NET worker** and select the `Khata.Api` process.
To debug worker startup, start the API with `./scripts/local-api.sh --debug`
or the **Khata: Start local API (debug)** task, then attach the debugger;
the API waits for attachment before it becomes available.

Open `http://localhost:5173`; Vite proxies API requests to
`http://localhost:7071`. Local sign-in uses a fixed test parent and is enabled
only with `AZURE_FUNCTIONS_ENVIRONMENT=Development`, loopback Cosmos endpoint
and `Auth__LocalLoginEnabled=true`. It does not validate real Google identity
and must never be enabled in a deployed environment. The local database is
`khata-local`; the checked-in settings example contains no credentials.

Run local HTTP tests after the API is ready:

```bash
./scripts/test-local-e2e.sh
```

They exercise local sign-in, managed-profile CRUD and a deposit. Financial
writes are enabled in the emulator settings example only; the application
default and Azure settings remain unchanged. The deposit test leaves local
ledger data. To check the disabled feature gate instead, set
`FinancialFeatures__Enabled` to `false` in local settings, restart the API,
then run:

```bash
KHATA_E2E_FINANCIAL_WRITES=false ./scripts/test-local-e2e.sh
```

Stop containers but preserve data with `./scripts/local-dependencies.sh down`; remove only the local
emulator and Azurite data with `./scripts/local-dependencies.sh reset`.
The emulator supports only a subset of Cosmos DB behavior, so use Azure
development for final integration checks, including Cosmos authorization.

## Run against Azure development resources

Use the Azure-backed mode only when testing integration with real Azure
services. Sign in with Azure CLI, select the correct subscription, and ensure
the signed-in user has the template's Cosmos and host-storage roles. Copy
`src/Khata.Api/local.settings.example.json` to the ignored
`src/Khata.Api/local.settings.json`, fill in the Google client ID, Cosmos
endpoint and host-storage account name, keep `Auth__CredentialSource` set to
`AzureCli`, and use a unique local host ID. Do not retain old connection
strings, `Auth__GoogleClientSecret` or `Cosmos__Key` values in local settings.

Build and start the published Functions host, then run Vite in separate
terminals:

```bash
dotnet publish src/Khata.Api/Khata.Api.csproj -c Debug -o artifacts/api
cp src/Khata.Api/local.settings.json artifacts/api/local.settings.json
cd artifacts/api
npx --yes --package azure-functions-core-tools@4 func start --dotnet-isolated-debug
```

```bash
cd src/Khata.Web
npm ci       # first run only
npm run dev -- --port 5173 --strictPort
```

Use a Google OAuth client configured for `http://localhost:5173`.

### Configure Google sign-in

Create a Google OAuth **web application** client and configure its consent
screen. Register `http://localhost:5173` and the deployed Front Door origin as
authorized JavaScript origins. Add your Google account as a test user while
the consent screen is in testing mode. The app uses the public client ID; it
does not use or store the Google client secret.

Google Identity Services sends an ID token through the browser to the API;
the token is validated and not persisted. Sessions expire after eight hours;
logout invalidates the Khata session, not the Google session. Identity
mappings are keyed by provider, issuer and subject, never email. Login flows
expire after ten minutes. Cookies are `Secure`; use a browser that treats
HTTP localhost as a secure context, or use HTTPS locally.
The parent portal's **Your account** page displays the sign-in provider and
available Google-verified email, and lets parents optionally edit their
display name, contact email, phone, country and currency. Contact details
are not verified. Country and currency accept supported ISO two- and
three-letter codes, respectively. Existing users need to sign in again to
initialize a missing profile. Profile details are stored in the same Cosmos
container as authentication records.
Authentication, accounts, managed profiles and financial records use the
`khata-data` container, partitioned by `/ownerId`. Account, managed-profile
and financial records use the account-holder ID; login flows, sessions and
identity mappings use their lookup IDs as partition keys. The creator can add, edit, and permanently delete profiles;
sharing is not supported. Profile creation retains a retry receipt for up to
24 hours, unless the profile is deleted first.
The portal is intended for parents, but sign-in permits any Google account
that Google allows for the OAuth client; parent status is not verified.
Assess privacy and security requirements for children's ledger data before
launch.

For .NET debugging in VS Code, install the recommended C# extension, start
the published host with `func start --dotnet-isolated-debug`, then run
**Attach to Functions .NET worker** and select the `Khata.Api` process.
For frontend debugging, use browser developer tools and Vite source maps.

With the Azure-backed host running, execute the HTTP end-to-end test from the root:

```bash
KHATA_API_BASE_URL=http://localhost:7071 ./scripts/test-e2e.sh
```

See [end-to-end-tests.md](./end-to-end-tests.md) for details.

The standard end-to-end test covers health and anonymous access. Local-only
tests cover the test identity and profile flows; a real Google account and
Azure Cosmos DB are still needed to verify production identity and authorization.

## Deployment

`infra/main.bicep` defines the development resources, runtime identity,
developer access and a separate GitHub deployment identity. It creates
billable resources and disables Cosmos and storage key authentication. Review the
[resource deployment design](./designs/Deployment/resource-deployment-design.md),
pricing, backup needs and what-if output before applying it. An administrator
needs permission to create resources, attach identities and assign Azure and
Cosmos data-plane roles. Never apply the development template to production.

After signing in with `az login`, selecting the subscription and creating a
development resource group in a Flex Consumption-supported region, use the
Google client ID and your Entra user object ID:

```bash
az deployment group what-if --resource-group '<dev-resource-group>' \
  --template-file infra/main.bicep \
  --parameters googleClientId='<google-client-id>' developerPrincipalId='<user-object-id>'
az deployment group create --resource-group '<dev-resource-group>' \
  --template-file infra/main.bicep \
  --parameters googleClientId='<google-client-id>' developerPrincipalId='<user-object-id>'
```

For an existing environment, deploy the updated template before deploying the
application. It creates the empty `khata-data` container and grants scoped
data-plane roles to the runtime and configured developer identity; wait for
role propagation. Set local `Cosmos__Container` to `khata-data` as well.
Existing data, accounts, sessions and pending retries are not migrated.
Incremental deployment does not delete the old containers or their role
assignments; inspect and remove them separately only when it is safe to do so.
Selected store workflows have passed against the new development container
using a developer identity. The runtime can access it and Google sign-in has
been verified, but deployed financial workflows remain unverified. See
[live Cosmos store checks](./end-to-end-tests.md#live-cosmos-store-checks).

Replace the quoted placeholders with your values.
Obtain the user object ID with `az ad signed-in-user show --query id -o tsv`.
The deployment outputs the Front Door origin, Functions name, storage names,
Cosmos endpoint and deployment identity client ID. Add the Front Door origin
to the Google client. Role assignments can take time to propagate. The
template grants the deployment identity Website Contributor on the Function
App, which allows app configuration changes as well as deployment; restrict
the GitHub environment and review its access before use.

Create a protected GitHub environment named `development`, and set these
environment **variables** (not secrets): `AZURE_CLIENT_ID` from the deployment
identity output, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`,
`AZURE_RESOURCE_GROUP`, `AZURE_FUNCTION_APP`, `AZURE_WEBSITE_STORAGE`, and
`KHATA_ORIGIN`. The template's GitHub OIDC subject is bound to this
repository's immutable owner and repository IDs; if using another repository,
set `githubRepository` to its `owner@ownerId/name@repositoryId` subject
format. Protect the main branch and require environment approval.
Run the **Deploy development** workflow manually from `main`. It builds,
tests, uploads both artifacts with federated authentication, and tests health
and anonymous access. Verify Google sign-in and logout manually afterward;
the workflow does not test live sign-in. Release artifacts are retained for
30 days; rollback requires redeploying a compatible prior API and frontend.
The workflow retains old hashed assets but does not deploy arbitrary Vite
`public/` files; add handling if the frontend gains any.

Development feature settings are checked in at
[`infra/development.settings.json`](../infra/development.settings.json).
`financialFeaturesEnabled` is `true` for development testing, while
`historicalJourneyEnabled` is `false`; historical journeys require both to be
`true`. The application's default remains disabled. Edit the booleans,
merge to `main` and run **Deploy development** to apply them after the API and
frontend deploy and the initial checks pass. The workflow validates the
settings, verifies the applied values and checks health after the app restarts.
The infrastructure template also reads this file, so an infrastructure
deployment applies the same settings. A failed deployment can leave the API
or frontend updated without applying the new flag values; inspect and resolve
the failure before retrying. Development data is for testing; review the
remaining implementation, verification and rollout precautions in
[profile progress](./designs/Profiles/progress.md) before release. Deployment
does not itself drain older API versions or verify financial workflows.

The static website is public. Do not put user data, tokens, local settings or
keys in frontend assets. Configure proxy and telemetry logging to omit
credentials and personal data, and apply suitable login rate limits before
launch. Parent status is not verified by Google sign-in.
If an earlier version stored raw CSRF tokens in Cosmos session documents,
those documents can remain until expiry or cleanup; review existing data
before claiming that all historical tokens have been removed.
