# Investment module extraction design

Implemented. A refactor of the investment code described in
[profile-investments-and-gigs-design.md](./profile-investments-and-gigs-design.md)
and [balance-transitions-and-gig-payouts-design.md](./balance-transitions-and-gig-payouts-design.md).
External behavior, routes and stored data stay the same.

## Goal and scope

Move investment kinds and their growth rules into a separate project so the
application only knows top-level facts about an investment: its identity, type,
state, principal, funding and closing dates, and current value. Everything
kind-specific (rates, compounding, market references, valuation) lives in the
module.

Excluded: new investment kinds, market pricing, valuation delivery, API or
storage changes.

## Current state

Kind-specific logic is spread across the application and infrastructure:

- `Khata.Application`: `InvestmentGrowth`, `CompoundingModel`,
  `InvestmentKind`, and `BalanceTransfer`, which hard-codes the fixed-rate
  checks and the growth call.
- `Investment` carries `AnnualRatePercent` and `Compounding` for every kind.
- `CosmosBalanceStore` and `BalanceFunctions` validate and format rates,
  compounding and market references, using fixed-rate and market-linked
  strings.

## Proposed approach

Add `Khata.Investments`, which references nothing else in the solution.
`Khata.Application` references it; it never references them back.

```text
Khata.Api -> Khata.Application -> Khata.Investments
Khata.Infrastructure -> Khata.Application
```

The module exposes one extension point:

```csharp
interface IInvestmentType {
  string Id { get; }                              // "fixed-rate", "market-linked"
  TermsResult Validate(JsonElement terms);        // returns normalized terms
  bool CanFund { get; }
  ValuationResult Value(InvestmentTerms terms, decimal principal,
                        DateOnly fundedOn, DateOnly asOf);
  object Describe(InvestmentTerms terms);         // display fields for the API
}
```

- `ValuationResult` is a value or `Unavailable`; market-linked always returns
  `Unavailable` until priced.
- A registry resolves an `IInvestmentType` by ID. An unknown ID is a
  validation error.
- Fixed-rate growth moves unchanged into the module with its tests; rate and
  compounding become fixed-rate terms.

The application model becomes generic: `Investment(Id, Type, State, Principal,
FundedOn, ClosedOn, ClosingValue, Terms, Version)`, where `Terms` is opaque
normalized JSON. Application code and the store never inspect it.

Flow changes:

- **Create:** the store asks the type to validate terms and persists the
  normalized result.
- **Fund or transfer:** `BalanceTransfer` checks only state, funding and the
  type's `CanFund`. For a withdrawal it requests the type's current value and
  rejects an `Unavailable` result or a mismatched amount.
- **Read:** responses include a `terms` object produced by `Describe`; there
  are no kind-specific top-level fields.

## Data and compatibility

Implemented in `Khata.Investments`. Financial writes have only ever been
enabled in development, so investment documents now store `InvestmentType` and
normalized `Terms` instead of the earlier rate, compounding and market
reference fields; no migration is provided. Unknown stored types or invalid
terms fail closed as an invalid stored investment. Kind-specific fields are returned only under `terms`; the earlier top-level
`annualRatePercent` and `compounding` fields were removed and the profile
UI reads `terms`.

## Operations

Registry composition happens once at startup in the Functions host. Terms are
bounded in size and validated by the type, since they come from users. Errors
and logs must not include names or balances. Adding a kind later means
adding a type and registering it, with no changes to the application or store.

## Delivery and verification

1. Create the project, move growth and its tests, and keep the old types as
   thin forwards until callers move.
2. Introduce the registry and generic `Investment`; migrate `BalanceTransfer`,
   the store and handlers.
3. Remove the forwards and the application-level kind and compounding enums.

Checks: existing growth and transfer tests pass unchanged apart from
namespaces; API responses for investment create, get and list are identical
for fixed-rate; a market-linked transfer-out is rejected as unavailable; an
unknown type is rejected; the application project has no reference to
rate or compounding types.

## Assumptions and open decisions

- Assumed one project, not separate abstractions and implementations
  projects, because there is a single consumer.
- Open: should the module be allowed to reference domain types from
  `Khata.Domain`?
