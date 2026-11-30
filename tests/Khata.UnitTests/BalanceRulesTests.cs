using Khata.Application;

namespace Khata.UnitTests;

public class BalanceRulesTests
{
    [Theory]
    [InlineData(GigState.Planned, GigState.Completed, 25, true, false)]
    [InlineData(GigState.Completed, GigState.InProgress, -25, false, true)]
    [InlineData(GigState.Completed, GigState.Cancelled, -25, false, true)]
    [InlineData(GigState.Completed, GigState.Completed, 0, false, false)]
    [InlineData(GigState.Cancelled, GigState.Planned, 0, false, false)]
    public void GigStateChangesPostOnlyPayoutsAndReversals(
        GigState previous, GigState next, int change, bool creates, bool reverses)
    {
        var result = BalanceRules.ChangeGigState(previous, next, 25m);
        Assert.Equal(change, result.CashChange);
        Assert.Equal(creates, result.CreatesPayout);
        Assert.Equal(reverses, result.ReversesPayout);
    }

    [Fact]
    public void CreatingACompletedGigCreditsItsPayout()
    {
        var result = BalanceRules.ChangeGigState(null, GigState.Completed, 12.50m);
        Assert.True(result.CreatesPayout);
        Assert.Equal(12.50m, result.CashChange);
    }

    [Fact]
    public void ReversalCanOverdrawCashButOtherDebitsCannot()
    {
        Assert.Equal(-20m, BalanceRules.ApplyCashChange(5m, -25m, true));
        Assert.Throws<InvalidOperationException>(() => BalanceRules.ApplyCashChange(5m, -25m, false));
        Assert.Throws<InvalidOperationException>(() => BalanceRules.ApplyCashChange(-20m, -1m, false));
        Assert.Equal(-10m, BalanceRules.ApplyCashChange(-20m, 10m, false));
    }

    [Fact]
    public void RejectsInvalidPayoutsAndStates()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BalanceRules.ChangeGigState(null, GigState.Completed, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => BalanceRules.ChangeGigState(null, GigState.Completed, 1.001m));
        Assert.Throws<ArgumentOutOfRangeException>(() => BalanceRules.ChangeGigState(null, (GigState)99, 1m));
    }

    [Fact]
    public void CashHistoryReconstructsBackdatedJourneyAndKeepsItsEventsTogether()
    {
        var date = new DateOnly(2025, 1, 1);
        var earlier = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var later = earlier.AddDays(1);
        var events = new[]
        {
            new CashHistoryEvent("withdraw", date.AddDays(1), later, "withdraw", 0, -500),
            new CashHistoryEvent("funding", date, later, "journey", 1, -2000),
            new CashHistoryEvent("deposit", date, earlier, "deposit", 0, 1000),
            new CashHistoryEvent("payout", date, later, "journey", 0, 2000)
        };

        var history = CashHistory.Reconstruct(events);

        Assert.Equal(new[] { "deposit", "payout", "funding", "withdraw" }, history.Select(point => point.Event.Id));
        Assert.Equal(new long[] { 1000, 3000, 1000, 500 }, history.Select(point => point.CashAfterCents));
    }

    [Fact]
    public void CashHistoryRejectsDeletionThatWouldMakeHistoryNegative()
    {
        var date = new DateOnly(2025, 1, 1);
        var recorded = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var payout = new CashHistoryEvent("payout", date, recorded, "journey", 0, 2000);
        var funding = new CashHistoryEvent("funding", date, recorded, "journey", 1, -2000);

        Assert.Empty(CashHistory.Reconstruct([]));
        Assert.Equal(0, CashHistory.Reconstruct([funding, payout])[^1].CashAfterCents);
        Assert.Throws<InvalidOperationException>(() => CashHistory.Reconstruct([funding]));
    }

    [Fact]
    public void CashHistoryAllowsNegativeBalancesOnlyWhenRequested()
    {
        var reversal = new CashHistoryEvent("reversal", new DateOnly(2025, 1, 1),
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), "reversal", 0, -100);
        Assert.Throws<InvalidOperationException>(() => CashHistory.Reconstruct([reversal]));
        Assert.Equal(-100, CashHistory.Reconstruct([reversal], allowNegative: true)[0].CashAfterCents);
    }

    [Fact]
    public void CashHistoryRejectsInconsistentEventsAndUnrepresentableBalances()
    {
        var date = new DateOnly(2025, 1, 1);
        var recorded = new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var payout = new CashHistoryEvent("payout", date, recorded, "journey", 0, FinancialAmounts.MaxCents);

        Assert.Throws<ArgumentException>(() => CashHistory.Reconstruct([payout, payout]));
        Assert.Throws<ArgumentException>(() => CashHistory.Reconstruct([
            payout, new CashHistoryEvent("funding", date.AddDays(1), recorded, "journey", 1, -1)]));
        Assert.Throws<OverflowException>(() => CashHistory.Reconstruct([
            payout, new CashHistoryEvent("extra", date, recorded.AddSeconds(1), "extra", 0, 1)]));
    }
}
