# Investment creation and growth experience

Proposal; partially implemented. Standalone historical investment creation is
removed in favor of the historical gig-to-investment journey described
in [progress](./progress.md). Builds on the
[profile finance design](./profile-investments-and-gigs-design.md),
[investment module](./investment-module-design.md), and
[transition design](./balance-transitions-and-gig-payouts-design.md).

## Goal and scope

Give parents a simple, guided way to create and fund a fixed-rate investment
or record a historical gig-to-investment journey for a managed profile, then
understand its current value and growth. The
records are virtual practice money, not real financial products or transfers.
Use plain language suitable for discussing with a high school student; the
parent operates the portal.

The selected visual direction is **Option A: Story garden** from the investment
UX mocks. The historical journey form uses **Option B: one-page review** from
the historical journey UI mocks.

The first release covers fixed-rate investments only. Stock, ETF, Bond and CD
remain a separate [proposal](./investment-types-design.md). Withdrawing,
closing or transferring out of an investment and partial contributions are
out of scope.

## Experience

- **Entry:** From the Story profile's “Growing savings” panel and investments
  page, show “Add investment” when financial actions are enabled. Explain why
  the action is unavailable when writes are disabled, the profile is deleting,
  or currency is not set. Link to currency setup and cash funding when available.
- **Choose and review:** A guided form asks for a positive USD amount, annual
  rate (0–100%, at most two decimal places), and simple interest or daily,
  monthly, quarterly or annual compounding. For a new investment, show available
  cash and flag insufficient funds. For a historical journey, collect the gig,
  payout and investment details and their shared effective date. Review the
  linked ledger effects and investment terms before confirmation.
- **Confirm:** For a new investment, create it and then fund it from cash. These are
  **two separate server transactions**, not one atomic operation. Show progress
  and prevent duplicate submits. If creation succeeds but funding fails, show
  “Created, not funded” and offer a way to resume funding that same investment;
  never claim the cash moved. A successful funding shows the updated cash and
  active investment, with a link to its details.
  For a historical journey, record the past payout and full investment
  together; the same-date cash movements net to zero.
- **Understand growth:** For an active fixed-rate investment show original
  amount, current value, growth amount (`current value − original amount`),
  rate, compounding, start date and valuation date. Explain that growth is
  calculated from the selected terms and may not change until a period
  completes. For an unfunded item show “Not funded”; for a closed item show
  its recorded closing value, not a live value. A chart is not required.
- **Unavailable states:** Keep principal distinct from current value. If
  valuation fails or is unsupported, show “Current value unavailable,” a
  reason and retry; never substitute principal or imply zero growth. Show a
  total investment value or net worth only when every required open value is
  available, including across all pages.

## Integration and failure handling

The existing API creates an unfunded investment and separately funds it with
a cash-to-investment transition; fixed-rate growth exists in the investment
module. Investment reads now include `valuationAvailable`, `currentValue`,
`growth`, `valuationAsOf` and `valuationUnavailableReason`; unavailable values
are null, while closed investments retain their separate recorded
`closingValue`. Calculate using the module and server date,
with existing currency precision and rounding. An aggregate must account for
all investments, not only the loaded page; expose unavailable rather than an
incomplete total. No client-side financial calculations are authoritative.
Balance reads calculate totals across investment pages and net worth at one
UTC date. Unfunded and closed records are excluded; unavailable valuations,
balance changes, repeated continuation tokens and the 500-page safety limit
leave totals unavailable. Consistency relies on strong Cosmos reads and
financial writes updating the balance version. The deployed single-investment
happy path is verified; live multi-page and concurrency behavior remain
unverified. The profile and investment pages allow
creation of an unfunded fixed-rate investment and a separate funding action;
an unfunded investment can be funded later.

Historical recording uses the separately gated, owner-authorized and
idempotent journey operation to atomically create the gig, payout, investment,
funding entries and receipt. The entire payout is invested on the same
effective date. A whole-journey undo removes those records from normal views
and retains an audit snapshot. The standalone historical investment endpoint
and its replay path have been removed. See the
[balance and gig design](./profile-investments-and-gigs-design.md) for routes
and rollout constraints. The gated journey UI provides a one-page form, live
preview, confirmation and whole-journey removal. The profile ledger shows
effective dates and reconstructed cash balances, and restarts pagination when
history changes. The breaking ledger contract and unverified Cosmos
concurrency and scalability constraints are described in the related design.

Both writes use the existing owner/session, origin, CSRF, ETag and separate
idempotency keys. Preserve each pending operation's key and exact request for
safe same-tab retries, and clear it after resolution. On timeout, present an
unknown outcome and retry that same operation rather than starting over.
Journey recovery uses session storage scoped to the signed-in user and
balance, and blocks new journey actions until resolved or explicitly cleared
after inspection. Losing the tab's recovery state still requires manual
reconciliation; it is not a cross-tab or server-side operation lookup.
On stale versions, reload balance and investment, show what changed, and
require renewed confirmation before using a new request. If recovery state is
lost, do not automatically repeat a potentially completed operation; let the
parent inspect the investment and ledger and explain the uncertainty.
Handle insufficient cash, receipt limit, deletion, session expiry and
unavailable services with specific, actionable messages.

## Delivery and verification

Deliver valuation reads and unavailable states before showing growth, then add
the gated guided form, historical recording and unfunded recovery. Keep deployed financial writes
disabled until the deletion guard and rollout prerequisites in the related
designs are verified. Test owner isolation, amount/rate validation, rounding,
completed-period boundaries, unavailable and paginated totals, stale versions,
duplicate clicks, timeouts and retry/replay for each step, partial success,
and deletion races. For historical records, test past, current and future dates,
growth boundaries from the start date, unchanged cash, duplicate retries and
owner isolation. Check keyboard, screen-reader, mobile, loading, empty and
error states; use synthetic profile data and avoid logging financial details.

## Assumptions and open decisions

- Parents choose the rate and compounding; these are teaching terms, not
  guaranteed real-world returns.
- Use the server's UTC calendar date for valuation; confirm the desired
  profile-local time zone before implementing date-sensitive behavior.
- Durable recovery after a tab/session is lost needs a product decision:
  server-side operation lookup versus manual reconciliation of the investment
  and ledger. Do not silently duplicate a create or funding operation.
