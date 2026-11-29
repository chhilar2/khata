# Investment creation and growth experience

Proposal; partially implemented. Builds on the
[profile finance design](./profile-investments-and-gigs-design.md),
[investment module](./investment-module-design.md), and
[transition design](./balance-transitions-and-gig-payouts-design.md).

## Goal and scope

Give parents a simple, guided way to create and fund a fixed-rate investment
or record an already-funded historical investment for a managed profile, then
understand its current value and growth. The
records are virtual practice money, not real financial products or transfers.
Use plain language suitable for discussing with a high school student; the
parent operates the portal.

The selected visual direction is **Option A: Story garden** from the investment
UX mocks.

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
  cash and flag insufficient funds. To record an already-funded historical
  investment, ask for its original principal and start date (no later than the
  server's current date). Explain that growth uses that date and that cash will
  not be deducted, now or retroactively. The review distinguishes the two paths
  and shows the terms, date and cash effect before confirmation.
- **Confirm:** For a new investment, create it and then fund it from cash. These are
  **two separate server transactions**, not one atomic operation. Show progress
  and prevent duplicate submits. If creation succeeds but funding fails, show
  “Created, not funded” and offer a way to resume funding that same investment;
  never claim the cash moved. A successful funding shows the updated cash and
  active investment, with a link to its details.
  For a historical investment, record an already-funded opening position with
  its original principal and start date; no cash transition is made. Show the
  recorded start date and that cash is unchanged after confirmation.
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
Aggregate net worth and the guided investment workflows remain unimplemented.

Historical recording uses an owner-authorized, idempotent server operation
(`POST /api/balances/{balanceId}/investments/historical`) that atomically creates
an active opening position with principal, terms and
start date, without mutating cash or creating a cash transfer. Persist its
historical origin and recording time so it is distinguishable from funding
performed in the app. Validate the date against the server calendar and use
the start date as the valuation basis. Show the opening position in the
investment's history; do not imply that a past cash movement was recorded.
The investment record and its mutation receipt document the opening position;
cash and its ledger remain unchanged. The profile deletion guard, balance
version and receipt limit are checked in the same transaction.

Both writes use the existing owner/session, origin, CSRF, ETag and separate
idempotency keys. Preserve each pending operation's key and exact request for
safe same-tab retries, and clear it after resolution. On timeout, present an
unknown outcome and retry that same operation rather than starting over.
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
