namespace Khata.Application;

public sealed record Balance(string Id, string ProfileId, string? Currency, decimal Cash, string Version);
public enum BalanceUpdateStatus { Updated, Missing, Conflict }
public sealed record BalanceUpdateResult(BalanceUpdateStatus Status, Balance? Balance = null);
public sealed record LedgerEntry(string Id, string BalanceId, string Kind, decimal Amount,
    decimal CashAfter, DateTimeOffset CreatedAt);
public sealed record CashHistoryEntry(string Id, string BalanceId, string Operation, decimal Amount,
    decimal CashAfter, DateOnly EffectiveOn, DateTimeOffset RecordedAt, string TransactionId, int Sequence, bool Historical);
public sealed record LedgerPage(IReadOnlyList<CashHistoryEntry> Items, string? ContinuationToken);
public enum LedgerWriteStatus { Created, Replayed, Conflict, Missing, InsufficientFunds, LimitExceeded, ReceiptLimitReached }
public sealed record LedgerWriteResult(LedgerWriteStatus Status, LedgerEntry? Entry = null);
public sealed class InvalidBalanceContinuationException(Exception innerException)
    : Exception("Invalid continuation token.", innerException);
public sealed class CashHistoryChangedException() : Exception("Cash history changed; restart pagination.");
public sealed class InvalidCashHistoryException(Exception? innerException = null)
    : Exception("Cash history cannot be reconstructed.", innerException);

public sealed record Investment(
    string Id, string BalanceId, string Type, InvestmentState State, decimal Principal,
    DateOnly? FundedOn, DateOnly? ClosedOn, decimal? ClosingValue, string Terms, string Version,
    string? Origin = null, DateTimeOffset? RecordedAt = null, string? JourneyId = null);

public sealed record InvestmentPage(IReadOnlyList<Investment> Items, string? ContinuationToken);

public enum InvestmentWriteStatus { Created, Replayed, Missing, Conflict, ValidationFailed, MarketLinkedUnavailable, ReceiptLimitReached }
public sealed record InvestmentWriteResult(InvestmentWriteStatus Status, Investment? Investment = null);

public sealed record Gig(
    string Id, string BalanceId, string Name, string? Description, DateOnly StartDate,
    decimal Payout, GigState State, decimal? CompletionAmount, DateTimeOffset? CompletedAt,
    string Version, DateOnly? CompletedOn = null, string? JourneyId = null);

public sealed record GigPage(IReadOnlyList<Gig> Items, string? ContinuationToken);

public enum GigWriteStatus { Created, Updated, Replayed, Missing, Conflict, ValidationFailed, ReceiptLimitReached }
public sealed record GigWriteResult(GigWriteStatus Status, Gig? Gig = null);

public sealed record HistoricalJourney(string Id, DateOnly EffectiveDate, Gig Gig, Investment Investment);
public enum HistoricalJourneyWriteStatus { Created, Replayed, Missing, Conflict, ValidationFailed, InvalidHistory, LimitExceeded, ReceiptLimitReached }
public sealed record HistoricalJourneyWriteResult(HistoricalJourneyWriteStatus Status, HistoricalJourney? Journey = null);
public sealed record HistoricalJourneyUndo(string JourneyId, string AuditId, DateTimeOffset UndoneAt);
public enum HistoricalJourneyUndoStatus { Undone, Replayed, Missing, Conflict, InvalidHistory, ReceiptLimitReached }
public sealed record HistoricalJourneyUndoResult(HistoricalJourneyUndoStatus Status, HistoricalJourneyUndo? Undo = null);
public sealed record JourneyRecoveryRequest(Guid RequestId, string Operation, string Version, string? Body, string? JourneyId);
public enum JourneyRecoveryStatus { Prepared, Completed, Discarded, Conflict, Missing }
public sealed record JourneyRecoveryResult(JourneyRecoveryStatus Status, JourneyRecoveryRequest? Request = null);

public enum TransitionStatus { Updated, Replayed, Missing, Conflict, ValidationFailed,
    InsufficientFunds, LimitExceeded, ValueUnavailable, ReceiptLimitReached }
public sealed record TransitionResult(TransitionStatus Status, decimal Cash, string BalanceVersion,
    Investment? Source = null, Investment? Destination = null, LedgerEntry? Entry = null);

public interface IBalanceStore
{
    Task<Balance?> GetForProfileAsync(string ownerId, string profileId, CancellationToken cancellationToken);
    Task<Balance?> GetAsync(string ownerId, string balanceId, CancellationToken cancellationToken);
    Task<BalanceUpdateResult> SetCurrencyAsync(string ownerId, string balanceId, string currency,
        string version, CancellationToken cancellationToken);
    Task<LedgerPage?> ListLedgerAsync(string ownerId, string balanceId, string? continuationToken, CancellationToken cancellationToken);
    Task<CashHistoryEntry?> GetLedgerEntryAsync(string ownerId, string balanceId, string entryId, CancellationToken cancellationToken);
    Task<LedgerWriteResult> AdjustCashAsync(string ownerId, string balanceId, Guid requestId, string operation,
        decimal amount, string version, CancellationToken cancellationToken);
    Task<InvestmentPage?> ListInvestmentsAsync(string ownerId, string balanceId, string? continuationToken, CancellationToken cancellationToken);
    Task<Investment?> GetInvestmentAsync(string ownerId, string balanceId, string investmentId, CancellationToken cancellationToken);
    Task<InvestmentWriteResult> CreateInvestmentAsync(string ownerId, string balanceId, Guid requestId,
        string type, string terms, string version, CancellationToken cancellationToken);
    Task<HistoricalJourneyWriteResult> RecordHistoricalJourneyAsync(string ownerId, string balanceId, Guid requestId,
        string name, string? description, DateOnly gigStartDate, DateOnly effectiveDate, decimal payout, string terms,
        string version, CancellationToken cancellationToken);
    Task<HistoricalJourneyUndoResult> UndoHistoricalJourneyAsync(string ownerId, string balanceId, string journeyId,
        Guid requestId, string balanceVersion, CancellationToken cancellationToken);
    Task<JourneyRecoveryResult> PrepareJourneyRecoveryAsync(string ownerId, string balanceId,
        JourneyRecoveryRequest request, CancellationToken cancellationToken);
    Task<JourneyRecoveryResult> GetJourneyRecoveryAsync(string ownerId, string balanceId, CancellationToken cancellationToken);
    Task<JourneyRecoveryResult> DiscardJourneyRecoveryAsync(string ownerId, string balanceId, Guid requestId,
        CancellationToken cancellationToken);
    Task<JourneyRecoveryResult> AcknowledgeJourneyRecoveryAsync(string ownerId, string balanceId, Guid requestId,
        CancellationToken cancellationToken);
    Task<HistoricalJourneyWriteResult> ExecutePreparedJourneyCreationAsync(string ownerId, string balanceId,
        Guid requestId, CancellationToken cancellationToken);
    Task<HistoricalJourneyUndoResult> ExecutePreparedJourneyUndoAsync(string ownerId, string balanceId,
        Guid requestId, CancellationToken cancellationToken);
    Task<GigPage?> ListGigsAsync(string ownerId, string balanceId, string? continuationToken, CancellationToken cancellationToken);
    Task<Gig?> GetGigAsync(string ownerId, string balanceId, string gigId, CancellationToken cancellationToken);
    Task<GigWriteResult> CreateGigAsync(string ownerId, string balanceId, Guid requestId,
        string name, string? description, DateOnly startDate, decimal payout, GigState state,
        string version, CancellationToken cancellationToken);
    Task<GigWriteResult> UpdateGigAsync(string ownerId, string balanceId, string gigId, Guid requestId,
        string name, string? description, DateOnly startDate, decimal payout, GigState state,
        string version, CancellationToken cancellationToken);
    Task<TransitionResult> TransitionAsync(string ownerId, string balanceId, Guid requestId,
        string source, string destination, decimal amount, string sourceVersion, string destinationVersion,
        string balanceVersion, CancellationToken cancellationToken);
}
