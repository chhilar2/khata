# Investment types design: Stock, ETF, Bond, CD

Proposed, not implemented. Builds on the `IInvestmentType` extension point in
[investment-module-design.md](./investment-module-design.md) (implemented) and
reuses the classification vocabulary from an earlier draft (listed under
"Shared vocabulary"). That draft's large base class, services, caching and
API are not carried over.

## Goal and scope

Let a parent choose, for their child's profile, from four real-life
investment types that a high school student can understand: **Stock**, **ETF**,
**Bond** and **Certificate of Deposit (CD)**. Each grows or changes by its own
rules, all inside `Khata.Investments`. The application keeps knowing only
type, principal, dates and current value.

Excluded: real market data, trading by shares, taxes, fees beyond the CD
penalty, mutual funds and treasuries (can be added as types later), and
investment-to-cash transitions (waiting on valuation, see the
[transitions design](./balance-transitions-and-gig-payouts-design.md)).

## Teaching model

Every type exposes a plain-language profile through `Describe`, so the UI
never hard-codes kind knowledge:

| Type | Idea in one line | Growth rule | Risk | Access to money |
|---|---|---|---|---|
| CD | Lend to a bank for a fixed time at a fixed rate | Compound interest, known up front | Very low | Locked until the term ends; early exit loses interest |
| Bond | Lend to a company or government for interest | Fixed coupon paid on a schedule, value returns at maturity | Low | Held to maturity |
| ETF | A basket of many companies in one purchase | Simulated market movement, damped by diversification | Medium | Any time |
| Stock | A small piece of one company | Simulated market movement, bigger swings | High | Any time |

`Describe` also returns `riskLevel`, `liquidity`, `assetClass`, `incomeType`
and a short `explanation`, so a lesson can say "why did my stock drop but my
CD didn't?".

### Shared vocabulary

Small enums owned by the module and returned as strings by `Describe`:

| Field | Values |
|---|---|
| `assetClass` | Equities, Bonds, Cash |
| `riskLevel` | Low, Medium, High, VeryHigh |
| `liquidity` | HighlyLiquid, Liquid, SemiLiquid, Illiquid |
| `incomeType` | None, Interest, Dividend, CapitalGains |

| Type | Asset class | Risk | Liquidity | Income |
|---|---|---|---|---|
| CD | Cash | Low | Illiquid | Interest |
| Bond | Bonds | Low | SemiLiquid | Interest |
| ETF | Equities | Medium | HighlyLiquid | CapitalGains |
| Stock | Equities | High | HighlyLiquid | CapitalGains |

Other sub-types from the draft (preferred, municipal, convertible, zero-coupon,
real estate, commodities and so on) are out of scope.

## Proposed approach

Add four `IInvestmentType` implementations (IDs `cd`, `bond`, `etf`, `stock`).
Terms stay opaque JSON, validated by each type; `FixedRate` and
`MarketLinked` remain for existing records.

- **CD:** terms `{apyPercent, termMonths}`. Value is principal compounded
  monthly. Before maturity, value is principal plus 50% of the accrued
  interest (the early-withdrawal penalty is a simple, teachable rule).
- **Bond:** terms `{couponPercent, termMonths, couponsPerYear}`. Value is
  principal plus coupons accrued so far; coupons accumulate in the position
  rather than paying out to cash, keeping the ledger unchanged.
- **ETF / Stock:** terms `{symbol, name, volatilityLevel, seed}`. These are
  fictional symbols from a built-in catalog. Value is
  `principal x growth factor`, where the factor comes from a **deterministic
  simulated** monthly return: `drift + volatility x noise(seed, month)`.
  Same inputs always give the same value, so no price storage is needed and
  results are testable. ETFs use lower volatility than stocks.
- **Catalog:** a small read-only list per type (e.g. three fictional stocks,
  two ETFs, preset CD and bond offers). `GET /investment-types` returns it with
  `Describe` text for the picker. Parents pick an offer; free-form rates are
  rejected for the new types, which limits invalid input.

```text
Picker -> GET catalog -> choose offer -> POST investment {type, offerId}
  -> type.NormalizeRequest -> terms stored -> Value(asOf) on every read
```

## Affected components

- `Khata.Investments`: four types, `InvestmentCatalog`, simulation helper
  (pure, no I/O, no clock; callers pass `asOf`).
- `Khata.Api`: catalog endpoint; create accepts `{type, offerId}` for new
  types. Existing request shape for old types is unchanged.
- `Khata.Web`: picker and the plain-language explanation on the Story page.
- Storage: none; `InvestmentType` and `Terms` already hold this.

## Security and safety

- All numbers are simulated and labeled "practice" in the UI to avoid
  implying real returns or advice.
- Terms are capped at the existing 1,024 characters; offers are looked up by
  ID server-side, so clients cannot inject rates.
- The simulation seed is stored with the terms, so history never changes if
  the catalog does.

## Verification

- Unit tests per type: validation, `CanFund`, value at funding date, at
  maturity and after maturity.
- CD early-exit penalty and compounding boundaries.
- Simulation determinism, and that stock variance exceeds ETF variance over
  many seeds.
- Registry rejects duplicate aliases; catalog offers all validate.
- API: unknown offer, mismatched type and oversized terms are rejected.

## Assumptions and open decisions

- Assumed: simulated, deterministic prices are acceptable instead of real
  market data. Real data would need a pricing provider and a privacy review.
- Open: should stock and ETF values ever fall below principal, or should
  the simulation floor losses to keep the lesson gentle?
- Open: should bond coupons pay out to cash instead of accruing?
- Open: should the CD penalty be 50% of interest or another rule?
- Open: can parents define custom offers, or only the built-in catalog?
