namespace Khata.Application;

public sealed record CashHistoryEvent(
    string Id, DateOnly EffectiveDate, DateTimeOffset RecordedAt,
    string TransactionId, int Sequence, long AmountCents);

public sealed record CashHistoryPoint(CashHistoryEvent Event, long CashAfterCents);

public static class CashHistory
{
    public static IReadOnlyList<CashHistoryPoint> Reconstruct(IEnumerable<CashHistoryEvent> events, bool allowNegative = false)
    {
        ArgumentNullException.ThrowIfNull(events);
        var items = events.ToArray();
        if (items.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) ||
                              string.IsNullOrWhiteSpace(item.TransactionId) || item.Sequence < 0 ||
                              !FinancialAmounts.IsRepresentable(item.AmountCents)))
            throw new ArgumentException("Cash history contains an invalid event.", nameof(events));
        if (items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != items.Length ||
            items.GroupBy(item => item.TransactionId, StringComparer.Ordinal).Any(group =>
                group.Select(item => (item.EffectiveDate, item.RecordedAt)).Distinct().Count() != 1 ||
                group.Select(item => item.Sequence).Distinct().Count() != group.Count()))
            throw new ArgumentException("Cash history contains duplicate or inconsistent events.", nameof(events));

        var ordered = items.OrderBy(item => item.EffectiveDate)
            .ThenBy(item => item.RecordedAt)
            .ThenBy(item => item.TransactionId, StringComparer.Ordinal)
            .ThenBy(item => item.Sequence)
            .ThenBy(item => item.Id, StringComparer.Ordinal);
        var result = new List<CashHistoryPoint>(items.Length);
        long balance = 0;
        foreach (var item in ordered)
        {
            balance = checked(balance + item.AmountCents);
            if (!FinancialAmounts.IsRepresentable(balance))
                throw new OverflowException("Cash history exceeds the supported balance range.");
            if (balance < 0 && !allowNegative)
                throw new InvalidOperationException("Cash history would have a negative balance.");
            result.Add(new CashHistoryPoint(item, balance));
        }
        return result;
    }
}
