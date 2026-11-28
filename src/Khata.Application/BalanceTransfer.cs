using Khata.Investments;

namespace Khata.Application;

public enum InvestmentState { Unfunded, Active, Closed }

public sealed record InvestmentPosition(
    string Id, string Type, string Terms, InvestmentState State, decimal Principal, DateOnly? FundedOn,
    DateOnly? ClosedOn = null, decimal? ClosingValue = null);

public sealed record BalanceTransferResult(decimal Cash, InvestmentPosition? Source,
    InvestmentPosition? Destination, decimal Amount);

public static class BalanceTransfer
{
    public static BalanceTransferResult Apply(decimal cash, InvestmentPosition? source,
        InvestmentPosition? destination, decimal amount, DateOnly asOf, InvestmentTypeRegistry? registry = null)
    {
        registry ??= InvestmentTypeRegistry.Default;
        if (!BalanceRules.IsPositiveAmount(amount))
            throw new ArgumentOutOfRangeException(nameof(amount));
        if (source is null && destination is null ||
            source is not null && destination is not null && source.Id == destination.Id)
            throw new InvalidOperationException("Source and destination must be different.");
        if (destination is not null)
        {
            if (destination.State != InvestmentState.Unfunded || destination.Principal != 0 ||
                destination.FundedOn is not null || destination.ClosedOn is not null || destination.ClosingValue is not null)
                throw new InvalidOperationException("The destination investment is already funded.");
            var destinationType = registry.FindValid(destination.Type, destination.Terms);
            if (destinationType is null)
                throw new InvalidOperationException("The destination investment type is invalid.");
            if (!destinationType.CanFund)
                throw new InvalidOperationException("This investment type is not available for funding.");
        }

        if (source is null)
        {
            cash = BalanceRules.ApplyCashChange(cash, -amount, false);
        }
        else
        {
            if (source.State != InvestmentState.Active || source.FundedOn is null ||
                !BalanceRules.IsPositiveAmount(source.Principal) || source.ClosedOn is not null || source.ClosingValue is not null)
                throw new InvalidOperationException("The source investment is not active.");
            var sourceType = registry.FindValid(source.Type, source.Terms);
            if (sourceType is null)
                throw new InvalidOperationException("The source investment type is invalid.");
            var valuation = sourceType.Value(source.Terms, source.Principal, source.FundedOn.Value, asOf);
            if (valuation.Amount is not { } value)
                throw new InvalidOperationException("The source investment value is unavailable.");
            if (value != amount)
                throw new InvalidOperationException("The investment value changed; refresh before transferring.");
            source = source with { State = InvestmentState.Closed, ClosedOn = asOf, ClosingValue = value };
        }

        if (destination is null)
            cash = BalanceRules.ApplyCashChange(cash, amount, false);
        else
            destination = destination with { State = InvestmentState.Active, Principal = amount, FundedOn = asOf };
        return new BalanceTransferResult(cash, source, destination, amount);
    }
}
