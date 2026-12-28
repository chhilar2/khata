# Profile balances, investments and gigs: progress

Status as of 2026-11-29: **in progress; not ready to enable or deploy as a
complete feature**. See the [feature design](./profile-investments-and-gigs-design.md)
and [deployment guidance](../Deployment/code-deployment-design.md).

## Implemented

- Each managed profile is created atomically with an empty balance; reads do
  not initialize missing balances.
- Owner-scoped APIs exist for balance discovery, USD currency setup, cash
  lookup, ledger listing and entry lookup, and manual deposit/withdrawal.
  Cash adjustments use conditional updates, transactional ledger entries and
  idempotency receipts. Balance reads calculate investment totals and net worth
  when all active investments can be valued and the balance remains unchanged.
- Profile deletion marks the profile, removes associated records in bounded
  batches and can be resumed. The profile creation receipt is removed with
  the profile; retrying the original creation after deletion can recreate it.
  The profile UI handles pending and interrupted deletion.
- Application-level rules cover gig payout/reversal, investment transfers,
  and daily, monthly, quarterly, annual and simple growth. Persistence and
  endpoints remain incomplete and have not been verified for financial use.
- `FinancialFeatures__Enabled` defaults to disabled in the application;
  currency changes and cash adjustments are gated. Development enables
  financial writes for testing; release verification remains outstanding.
- Investment and gig domain records, persisted Cosmos documents, paginated
  owner-scoped reads, creation/update mutations and balance transition hooks
  are now connected to the balance store and API routes. Fixed-rate and
  market-linked investment terms are represented; market-linked funding and
  valuation remain unavailable.
- Investment kinds, terms, growth and valuation live in the separate
  `Khata.Investments` project behind `IInvestmentType`; the application and
  store handle only generic investment state, type and opaque terms. See the
  [module design](./investment-module-design.md).
- The profile and investment pages use the selected Story design, with
  paginated investment, gig and ledger reads, independent errors and retries,
  and a link to profile editing and deletion. Available individual investment
  values and growth are shown with their valuation dates; aggregate values are
  shown when available. Standalone historical investment creation has been
  removed. When a balance has
  no currency, parents can set it to USD separately in profile editing;
  investment views link there and explain the requirement. Parents can add
  planned or completed gigs, complete planned gigs, create fixed-rate
  investments, fund unfunded investments, and record virtual cash deposits
  and withdrawals when financial writes are enabled.

## Remaining work

### Historical gig-to-investment journey

The selected direction is **Option B: guided historical journey**. A parent
records a past gig, its past payout and a new investment funded with the
entire payout on the **same effective date**. Reconstruct the cash ledger
from those events rather than treating the investment as an already-funded
opening position with no ledger. The parent can remove an incorrectly
recorded journey as a whole; its events leave normal views and an audit trail
remains. Standalone historical gig or investment entry, individual historical
event deletion and linking an investment already recorded separately are out
of scope. The new container starts empty; existing records are not migrated.

- [ ] **Partially implemented:** Ledger list and detail reads reconstruct
  chronological cash from explicitly dated events, validate the projection,
  and detect changed history between pages. Mutation receipts expose their
  original recorded snapshots separately. This changes the ledger contract;
  real Cosmos consistency, deletion races and full-history read costs require
  verification before rollout.
- [x] Journey creation and removal reject any negative intermediate historical
  balance, even if current cash is nonnegative. Ledger reads still display
  negative balances caused by existing payout reversals.
- [ ] **Partially implemented:** The owner-scoped store creates the gig,
  historical payout, investment, funding entry, journey and receipt in one
  conditional batch, with matching retries and history validation. A gated API
  and UI are present. `HistoricalJourney__Enabled` defaults to false independently
  of `FinancialFeatures__Enabled`; keep it disabled until live Cosmos
  verification of the deployed API and rollout checks are complete.
- [ ] **Partially implemented:** The owner-scoped store conditionally removes
  the linked journey, gig, investment and ledger entries in one batch, retaining
  an audit snapshot and idempotency receipt. It validates dependencies and
  reconstructs cash history before deletion. A gated undo API and confirmation
  UI are present; deployed API verification remains outstanding.
- [x] Remove standalone historical investment creation and its replay-only
  path. Older API versions must be drained before this restriction is effective.
- [ ] **Partially implemented:** Option B provides a one-page guided form,
  live preview, review and whole-journey removal. Same-tab pending requests
  retain their exact key and payload for retry; clearing recovery requires an
  explicit warning and confirmation. Server-backed recovery with one unresolved
  request per profile is exposed by the API and loaded by the UI, but journey
  creation recovery has a payload mismatch and is not yet reliably resumable
  across devices. New journey actions wait until recovery is resolved or
  explicitly discarded. A request that never reaches the server cannot be
  recovered. Deployed end-to-end verification remains outstanding. An
  internal store protocol reserves one request per balance and fences delayed
  preparation after discard with a durable marker. Guarded creation and removal
  atomically complete the recovery record with their financial writes;
  acknowledgement releases the slot while retaining the marker.
  the protocol is now connected to the journey API and UI: journey creation and
  removal prepare and execute through guarded recovery methods. Remaining work:
  establish a capacity limit that retains markers for the profile's lifetime,
  drain older API versions, and verify cross-device and deletion races before
  enabling it.
- [ ] Verify owner isolation, backdated events, negative-balance
  checks, concurrent writes/deletes, idempotency and real Cosmos workflows.

### Investment creation and growth experience

See the [investment experience design](./investment-experience-design.md).
The selected UX direction is **Option A: Story garden**.
These tasks are not complete and do not authorize enabling financial writes.

- [ ] **Partially implemented:** Parents can record cash deposits and
  withdrawals from the profile. The UI validates amounts and available cash,
  and retains exact requests for same-tab retries. Automated UI checks cover
  invalid and insufficient amounts, server rejection, response validation
  and retry after reload. The deployed happy path and insufficient-funds
  validation have been verified; live uncertain-response retry has not.
- [ ] **Partially implemented:** Owner-scoped investment reads now return
  server-calculated values, growth and UTC valuation dates, or an explicit
  unavailable reason for unsupported valuation, invalid funding details and
  calculation overflow. Closed records retain their separate closing value.
  Complete validation and integration of valuation responses.
- [ ] **Partially implemented:** Balance reads calculate investment totals
  across pages and net worth at one UTC valuation date, excluding unfunded and
  closed investments. They report unavailable for an unvalued investment,
  changed balance, repeated continuation token, or more than 500 pages. The
  version check relies on the API's configured strong Cosmos consistency and
  financial mutations updating the balance version. The single-investment
  deployed happy path is verified; live multi-page and concurrency behavior
  remain unverified.
- [ ] **Partially implemented:** Parents can create a fixed-rate investment
  and separately fund it from available cash. Unfunded investments remain
  visible and can be funded later. The deployed happy path has been verified;
  accessibility verification remains outstanding. The previous standalone
  historical form has been removed.
- [ ] **Partially implemented:** Same-tab requests retain their idempotency key
  and exact payload for retries across reloads. After a conflict or uncertain
  outcome, clearing recovery requires confirmation and refreshed activity.
  Verify stale versions, lost browser storage and multi-device behavior.
- [ ] **Partially implemented:** Show individual values, growth, valuation
  dates, historical origin and unavailable states in the profile and investment
  views. Complete the remaining Option A experience.
- [ ] Verify owner isolation, date and rate boundaries, rounding, paging,
  unchanged cash for historical records, retries, concurrent writes,
  deletion races and the complete local end-to-end flows.

1. **Partially implemented:** Implement and complete investment and gig persistence and APIs under
   `/api/balances/{balanceId}`, including pagination, versions and validation.
   Keep market-linked pricing deferred as described in the design.
2. **Partially implemented:** Cash-to-investment funding and gig state changes
   post or reverse payouts in one owner-partition batch with the profile
   deletion guard, ledger entry, full-outcome lifetime receipt (limit of
   10,000 per profile) and replay/conflict handling. Investment-to-cash and
   investment-to-investment transitions await valuation; reversal ledger
   entries record the gig as their source but not the original payout entry.
3. Implement net-worth and investment valuations, then complete the profile
   and investment pages with gated financial write, transfer and gig flows.
4. Verify all financial write contracts and rollout compatibility, including
   idempotency, monetary limits and precision, deletion races, stale versions,
   concurrent operations, the new container and receipt cleanup.
5. Test against development Cosmos and the deployed routing/authentication
   stack; verify real profile workflows and mobile UI. Review privacy, backup
   retention and recovery before release.
6. Before enabling financial writes, block writes and drain older API versions
   that bypass the deletion guard. Deploy and verify the compatible API and UI;
   do not roll back to an unguarded API once financial records exist.

## Last verification

- The development frontend recorded a $1.25 withdrawal and a $1.25 deposit
  on the synthetic profile. Cash returned to $12.00 and both activity entries
  persisted after reload. A $12.01 withdrawal was rejected with $12.00
  available. Five automated frontend tests passed, including a simulated
  uncertain response and identical retry; that retry was not exercised live.
- Balance API unit tests cover empty and multi-page totals, unavailable
  valuations, changed balances, repeated tokens and missing currency. The
  frontend production build and full unit suite passed, with nine live Cosmos
  tests skipped. Development deployment succeeded; an authenticated browser
  showed $12 cash, $8 invested and $20 net worth for the synthetic profile,
  and $8 on its investments page. Live multi-page and concurrency behavior
  remain unverified.
- An authenticated Safari session against development created a synthetic
  profile, set its currency to USD, recorded a completed $20 virtual gig, and
  funded a new 5% fixed-rate investment with $8. The UI showed $12 cash, an
  active investment with an $8 original and current value, and both ledger
  events; these persisted after reload. The synthetic profile remains in
  development.
- A development Cosmos test passed for a planned gig, completed payout,
  fixed-rate investment creation and funding, same-key retries, owner
  isolation and ledger entries. Mocked browser checks covered the core flow,
  insufficient funds, a retry after an uncertain gig response, and recovery
  across a mobile-sized reload. The new UI was deployed to development; its
  assets and API health were verified through Front Door. Development enables
  financial writes for testing; historical journeys remain disabled.
- Eight opt-in live Cosmos journey-store tests passed against development
  Azure Cosmos, including recovery execution, discard, acknowledgement,
  concurrent requests, undo and profile-deletion races.
- The development API and frontend were deployed to the development Front Door.
  Deployed health passed, the frontend returned 200, anonymous session access
  returned 401, and the server-backed historical journey recovery route now
  resolves to the authenticated API (401 rather than 404). Both
  `FinancialFeatures__Enabled` and `HistoricalJourney__Enabled` were verified
  as false after deployment. Authenticated browser writes and live Google
  sign-in remain manual verification work.
- Eight opt-in store tests passed against development Azure Cosmos using the
  new shared container, with synthetic records cleaned up: authentication and
  accounts; owner isolation, concurrent journey creation, replay, ledger paging,
  undo and audit; same-key concurrent creation and removal retries; and a
  profile-deletion race. Four exercise internal recovery preparation,
  execution versus discard, acknowledgement, delayed requests, profile
  deletion and rejection of an unguarded receipt. These checks do not exercise
  the deployed API, browser, TTL expiry, or a complete server-backed recovery
  workflow.
- 20 focused journey-store tests passed, including rejection of negative
  intermediate cash even when the final balance is nonnegative, and a
  conditional creation conflict. These are mocked Cosmos tests.
- Consolidation targets a single `/ownerId`-partitioned `khata-data`
  container; old containers are not deleted or migrated. The unit suite,
  solution and frontend builds, and Bicep compilation passed. The new
  container and selected store workflows were tested in development Azure;
  deployed API, TTL and routing verification remain outstanding.
- Chronological ledger store and API tests and the frontend production build
  passed. Mocked browser checks covered dates, balances, pagination, changed and
  invalid history, and a mobile viewport. Live Cosmos has not been tested.
- Frontend production build and mocked browser checks covered the gated form,
  USD requirement, validation, exact save and undo retries after reload,
  uncertain outcomes, stale-version reconfirmation, changed investment details,
  keyboard focus and mobile layout. No live Cosmos workflow was tested.
- 70 targeted API, journey-store, cash-history and balance-store tests and the
  solution build passed. The journey API is behind an additional default-off
  gate; live Cosmos verification is still outstanding.
- 34 focused journey-store, cash-history and API tests passed, including atomic
  undo, audit snapshots, matching and conflicting retries, owner isolation,
  dependency checks, invalid history and conditional-write conflicts. The
  solution build passed. These tests use mocked Cosmos responses; journey
  creation and undo have not been verified against live Cosmos.
- 42 focused financial persistence, API and balance-rule tests passed for the
  journey store and existing financial behavior.
- 11 targeted balance-rule tests passed, including chronological backfills,
  grouped payout/funding, invalid events and negative or oversized balances.
  The reconstruction rule is now used by the journey store.
- 22 targeted API and store tests, the frontend build, and a mocked browser
  check passed for retirement of standalone historical entry and preservation
  of existing records. No live Cosmos verification was performed.
- 104 unit tests passed; mocked browser checks cover historical recording,
  unchanged cash, retry after an unknown outcome and mobile validation
  (2026-11-29). Aggregate valuation and
  guided create-and-fund remain unimplemented; no live Cosmos verification for
  these changes.
- Frontend build and mocked browser checks passed for profile currency setup,
  investment navigation, disabled writes, stale versions, uncertain outcomes
  and concurrent profile edits (2026-11-29). Currency setup has not been
  verified against live Cosmos.
- Frontend production build and mocked browser checks for available and
  unavailable values, older API responses, closed investments and mobile
  layout (2026-11-29).
- Frontend production build and mocked browser checks for profile and
  investment navigation, pagination, list retry, value availability and mobile
  layout (2026-11-27); no live Cosmos verification.
- 91 unit tests passed; the .NET solution and frontend builds passed.
- Added investment/gig persistence and API surfaces, profile routing and the
  initial profile balance/investment/gig page.
- Mocked browser checks covered pending deletion and recovery after an
  interrupted deletion.
- The new balance and deletion implementation has **not** been verified
  against live Cosmos or deployed as part of this feature. The previously
  deployed managed-profiles release is separate.
