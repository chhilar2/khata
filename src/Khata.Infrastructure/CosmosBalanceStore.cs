using System.Net;
using Khata.Application;
using Khata.Investments;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json;
using BalanceDocument = Khata.Infrastructure.CosmosManagedProfileStore.BalanceDocument;
using ProfileDocument = Khata.Infrastructure.CosmosManagedProfileStore.Document;

namespace Khata.Infrastructure;

public sealed partial class CosmosBalanceStore(Container container, TimeProvider clock, InvestmentTypeRegistry? investmentTypes = null) : IBalanceStore
{
    private readonly InvestmentTypeRegistry investments = investmentTypes ?? InvestmentTypeRegistry.Default;

    internal sealed class LedgerDocument
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "balance-ledger";
        public required string Operation { get; set; }
        public long AmountCents { get; set; }
        public long CashAfterCents { get; set; }
        public string? SourceId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public DateOnly? EffectiveOn { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? TransactionId { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? Sequence { get; set; }
        public bool Historical { get; set; }
    }

    internal sealed class FinancialReceipt
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "financial-receipt";
        public required string Fingerprint { get; set; }
        public required LedgerDocument Entry { get; set; }
    }

    internal sealed class InvestmentDocument
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "investment";
        public string InvestmentType { get; set; } = "fixed-rate";
        public string State { get; set; } = "unfunded";
        public string Terms { get; set; } = "";
        public long PrincipalCents { get; set; }
        public DateOnly? FundedOn { get; set; }
        public DateOnly? ClosedOn { get; set; }
        public long? ClosingValueCents { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? Origin { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public DateTimeOffset? RecordedAt { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? JourneyId { get; set; }
        [JsonProperty("_etag", NullValueHandling = NullValueHandling.Ignore)]
        public string? ETag { get; set; }
    }

    internal sealed class GigDocument
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "gig";
        public required string Name { get; set; }
        public string? Description { get; set; }
        public DateOnly StartDate { get; set; }
        public long PayoutCents { get; set; }
        public string State { get; set; } = "planned";
        public long? CompletionAmountCents { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public DateOnly? CompletedOn { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? JourneyId { get; set; }
        [JsonProperty("_etag", NullValueHandling = NullValueHandling.Ignore)]
        public string? ETag { get; set; }
    }

    internal sealed class HistoricalJourneyDocument
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "historical-journey";
        public required string GigId { get; set; }
        public required string InvestmentId { get; set; }
        public required string PayoutEntryId { get; set; }
        public required string FundingEntryId { get; set; }
        public DateOnly EffectiveDate { get; set; }
        public DateTimeOffset RecordedAt { get; set; }
    }

    internal sealed class HistoricalJourneyAudit
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "historical-journey-audit";
        public required HistoricalJourneyDocument Journey { get; set; }
        public required GigDocument Gig { get; set; }
        public required InvestmentDocument Investment { get; set; }
        public required LedgerDocument Payout { get; set; }
        public required LedgerDocument Funding { get; set; }
        public DateTimeOffset UndoneAt { get; set; }
    }

    internal sealed class MutationReceipt
    {
        public required string Id { get; set; }
        public required string OwnerId { get; set; }
        public required string ProfileId { get; set; }
        public required string BalanceId { get; set; }
        public string Kind { get; set; } = "financial-mutation-receipt";
        public required string Fingerprint { get; set; }
        public required string ResourceType { get; set; }
        public required string ResourceId { get; set; }
        public string? Outcome { get; set; }
    }

    private const int ReceiptLimit = 10_000;

    private sealed record ReceiptRead(MutationReceipt Receipt, bool Matches);

    private static string Snapshot<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static T? Restore<T>(MutationReceipt receipt) =>
        string.IsNullOrEmpty(receipt.Outcome) ? default : System.Text.Json.JsonSerializer.Deserialize<T>(receipt.Outcome);

    public async Task<Balance?> GetForProfileAsync(string ownerId, string profileId, CancellationToken cancellationToken)
    {
        var profile = await ReadProfile(ownerId, profileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting)
            return null;
        if (string.IsNullOrEmpty(profile.Resource.BalanceId))
            throw new InvalidOperationException("The profile balance is missing.");
        var balance = await GetAsync(ownerId, profile.Resource.BalanceId, cancellationToken);
        if (balance is not null && balance.ProfileId == profileId)
            return balance;
        var latest = await ReadProfile(ownerId, profileId, cancellationToken);
        if (latest is null || latest.Resource.Deleting)
            return null;
        throw new InvalidOperationException("The profile balance is missing.");
    }

    public async Task<Balance?> GetAsync(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        var response = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (response is null)
            return null;
        var profile = await ReadProfile(ownerId, response.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return null;
        return ToBalance(response.Resource, response.ETag);
    }

    public async Task<BalanceUpdateResult> SetCurrencyAsync(string ownerId, string balanceId, string currency,
        string version, CancellationToken cancellationToken)
    {
        if (currency != "USD")
            throw new ArgumentOutOfRangeException(nameof(currency));
        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return new BalanceUpdateResult(BalanceUpdateStatus.Missing);
        var profile = await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return new BalanceUpdateResult(BalanceUpdateStatus.Missing);
        if (balance.ETag != version || balance.Resource.Currency is not (null or "USD"))
            return new BalanceUpdateResult(BalanceUpdateStatus.Conflict);

        profile.Resource.ETag = null;
        balance.Resource.Currency = currency;
        balance.Resource.ETag = null;
        using var batch = await container.CreateTransactionalBatch(new PartitionKey(ownerId))
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new BalanceUpdateResult(BalanceUpdateStatus.Updated, ToBalance(balance.Resource, batch[1].ETag));
        if (batch.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            return new BalanceUpdateResult(BalanceUpdateStatus.Conflict);
        throw new InvalidOperationException($"Balance update failed with Cosmos status {(int)batch.StatusCode}.");
    }

    private sealed record CashHistoryCursor(string OwnerHash, string BalanceId, string Version, string HistoryHash, int Offset);
    private const int CashHistoryPageSize = 25;

    public async Task<LedgerPage?> ListLedgerAsync(string ownerId, string balanceId, string? continuationToken,
        CancellationToken cancellationToken)
    {
        var balance = await GetAsync(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return null;
        var ownerHash = AuthenticationService.Hash(ownerId);
        var cursor = continuationToken is null ? null : DecodeCashHistoryCursor(continuationToken);
        if (cursor is not null && (cursor.OwnerHash != ownerHash || cursor.BalanceId != balanceId))
            throw new InvalidBalanceContinuationException(new FormatException("The continuation token belongs to another balance."));
        if (cursor is not null && cursor.Version != balance.Version)
            throw new CashHistoryChangedException();

        var entries = await ReconstructLedger(ownerId, balance, cancellationToken);
        if (entries is null)
            return null;
        var historyHash = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(entries));
        if (cursor is not null && cursor.HistoryHash != historyHash)
            throw new CashHistoryChangedException();
        var offset = cursor?.Offset ?? 0;
        if (offset > entries.Length || (cursor is not null && offset == entries.Length))
            throw new InvalidBalanceContinuationException(new FormatException("The continuation offset is invalid."));
        var page = entries.Skip(offset).Take(CashHistoryPageSize).ToArray();
        var next = offset + page.Length;
        return new LedgerPage(page, next < entries.Length
            ? EncodeCashHistoryCursor(new CashHistoryCursor(ownerHash, balanceId, balance.Version, historyHash, next))
            : null);
    }

    private async Task<CashHistoryEntry[]?> ReconstructLedger(string ownerId, Balance balance, CancellationToken cancellationToken)
    {
        List<LedgerDocument> documents;
        IReadOnlyList<CashHistoryPoint> points;
        try
        {
            documents = await ReadCashHistory(ownerId, balance.ProfileId, balance.Id, cancellationToken);
            points = CashHistory.Reconstruct(documents.Select(ToCashHistoryEvent), allowNegative: true);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidCashHistoryException(ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidCashHistoryException(ex);
        }
        catch (OverflowException ex)
        {
            throw new InvalidCashHistoryException(ex);
        }

        var current = await GetAsync(ownerId, balance.Id, cancellationToken);
        if (current is null)
            return null;
        if (current.Version != balance.Version)
            throw new CashHistoryChangedException();
        if ((points.Count == 0 ? 0m : points[^1].CashAfterCents / 100m) != current.Cash)
            throw new InvalidCashHistoryException();

        var byId = documents.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        return points.Select(point =>
        {
            var source = byId[point.Event.Id];
            return new CashHistoryEntry(source.Id, balance.Id, source.Operation, source.AmountCents / 100m,
                point.CashAfterCents / 100m, point.Event.EffectiveDate, source.CreatedAt,
                point.Event.TransactionId, point.Event.Sequence, source.Historical);
        }).Reverse().ToArray();
    }

    private static string EncodeCashHistoryCursor(CashHistoryCursor cursor) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(cursor)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static CashHistoryCursor DecodeCashHistoryCursor(string token)
    {
        try
        {
            if (token.Length is 0 or > 8192 || token.Length % 4 == 1 ||
                token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new FormatException("The continuation token is invalid.");
            var encoded = token.Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
            var cursor = System.Text.Json.JsonSerializer.Deserialize<CashHistoryCursor>(Convert.FromBase64String(encoded));
            if (cursor is null || string.IsNullOrEmpty(cursor.OwnerHash) || string.IsNullOrEmpty(cursor.BalanceId) ||
                string.IsNullOrEmpty(cursor.Version) || string.IsNullOrEmpty(cursor.HistoryHash) || cursor.Offset <= 0 ||
                cursor.Offset % CashHistoryPageSize != 0)
                throw new FormatException("The continuation token is invalid.");
            return cursor;
        }
        catch (FormatException ex)
        {
            throw new InvalidBalanceContinuationException(ex);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidBalanceContinuationException(ex);
        }
    }

    public async Task<CashHistoryEntry?> GetLedgerEntryAsync(string ownerId, string balanceId, string entryId, CancellationToken cancellationToken)
    {
        var balance = await GetAsync(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return null;
        var entries = await ReconstructLedger(ownerId, balance, cancellationToken);
        return entries?.FirstOrDefault(entry => entry.Id == entryId);
    }

    public async Task<LedgerWriteResult> AdjustCashAsync(string ownerId, string balanceId, Guid requestId, string operation,
        decimal amount, string version, CancellationToken cancellationToken)
    {
        if (operation is not ("deposit" or "withdrawal") || !FinancialAmounts.TryCents(amount, out var cents))
            throw new ArgumentOutOfRangeException(nameof(amount));
        var partition = new PartitionKey(ownerId);
        var receiptId = "financial-request-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new { balanceId, operation, cents }));
        var replay = await ReadReceipt(ownerId, receiptId, fingerprint, cancellationToken);
        if (replay is not null)
            return replay;

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return await ReceiptOr(ownerId, receiptId, fingerprint, LedgerWriteStatus.Missing, cancellationToken);
        var profile = await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return await ReceiptOr(ownerId, receiptId, fingerprint, LedgerWriteStatus.Missing, cancellationToken);
        if (balance.ETag != version || balance.Resource.Currency != "USD")
            return await ReceiptOr(ownerId, receiptId, fingerprint, LedgerWriteStatus.Conflict, cancellationToken);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return new LedgerWriteResult(LedgerWriteStatus.ReceiptLimitReached);
        var delta = operation == "deposit" ? cents : -cents;
        var resultingCash = checked(balance.Resource.CashCents + delta);
        if (delta < 0 && resultingCash < 0)
            return await ReceiptOr(ownerId, receiptId, fingerprint, LedgerWriteStatus.InsufficientFunds, cancellationToken);
        if (!FinancialAmounts.IsRepresentable(resultingCash))
            return await ReceiptOr(ownerId, receiptId, fingerprint, LedgerWriteStatus.LimitExceeded, cancellationToken);

        var entry = CreateLedgerEntry(ownerId, profile.Resource.Id, balanceId, operation, delta, resultingCash);
        var receipt = new FinancialReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, Entry = entry
        };
        profile.Resource.ETag = null;
        balance.Resource.ETag = null;
        balance.Resource.CashCents = resultingCash;
        balance.Resource.ReceiptCount++;
        using var batch = await container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .CreateItem(entry).CreateItem(receipt).ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new LedgerWriteResult(LedgerWriteStatus.Created, ToEntry(entry));
        if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            return await ReadReceipt(ownerId, receiptId, fingerprint, cancellationToken)
                ?? new LedgerWriteResult(LedgerWriteStatus.Conflict);
        throw new InvalidOperationException($"Cash adjustment failed with Cosmos status {(int)batch.StatusCode}.");
    }

    public async Task<InvestmentPage?> ListInvestmentsAsync(string ownerId, string balanceId, string? continuationToken, CancellationToken cancellationToken)
    {
        if (await GetAsync(ownerId, balanceId, cancellationToken) is null)
            return null;
        var query = new QueryDefinition("SELECT * FROM c WHERE c.kind = @kind AND c.balanceId = @balanceId")
            .WithParameter("@kind", "investment").WithParameter("@balanceId", balanceId);
        try
        {
            using var iterator = container.GetItemQueryIterator<InvestmentDocument>(query, continuationToken,
                new QueryRequestOptions { PartitionKey = new PartitionKey(ownerId), MaxItemCount = 25 });
            var page = await iterator.ReadNextAsync(cancellationToken);
            return new InvestmentPage(page.Select(doc =>
            {
                if (doc.OwnerId != ownerId || doc.BalanceId != balanceId)
                    throw new InvalidOperationException("The stored investment is invalid.");
                return ToInvestment(doc, doc.ETag);
            }).ToArray(), page.ContinuationToken);
        }
        catch (CosmosException ex) when (continuationToken is not null && ex.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new InvalidBalanceContinuationException(ex);
        }
    }

    public async Task<Investment?> GetInvestmentAsync(string ownerId, string balanceId, string investmentId, CancellationToken cancellationToken)
    {
        if (await GetAsync(ownerId, balanceId, cancellationToken) is null)
            return null;
        try
        {
            var response = await container.ReadItemAsync<InvestmentDocument>(investmentId, new PartitionKey(ownerId), cancellationToken: cancellationToken);
            var doc = response.Resource;
            if (doc.OwnerId != ownerId || doc.BalanceId != balanceId || doc.Kind != "investment")
                return null;
            return ToInvestment(doc, response.ETag);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<InvestmentWriteResult> CreateInvestmentAsync(string ownerId, string balanceId, Guid requestId,
        string type, string terms, string version, CancellationToken cancellationToken)
    {
        var investmentType = investments.FindValid(type, terms);
        if (investmentType is null)
            return new InvestmentWriteResult(InvestmentWriteStatus.ValidationFailed);

        var partition = new PartitionKey(ownerId);
        var receiptId = "investment-request-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
            { balanceId, type = investmentType.Id, terms }));
        if (await ReadMutationReceipt(ownerId, receiptId, fingerprint, "investment", cancellationToken) is { } replay)
            return replay.Matches
                ? await ReplayInvestment(replay.Receipt, ownerId, balanceId, cancellationToken)
                : new InvestmentWriteResult(InvestmentWriteStatus.Conflict);

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return new InvestmentWriteResult(InvestmentWriteStatus.Missing);
        var profile = await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return new InvestmentWriteResult(InvestmentWriteStatus.Missing);
        if (balance.ETag != version || balance.Resource.Currency != "USD" || balance.Resource.ReceiptCount >= ReceiptLimit)
        {
            if (await ReadMutationReceipt(ownerId, receiptId, fingerprint, "investment", cancellationToken) is { } committed)
                return committed.Matches
                    ? await ReplayInvestment(committed.Receipt, ownerId, balanceId, cancellationToken)
                    : new InvestmentWriteResult(InvestmentWriteStatus.Conflict);
            return new InvestmentWriteResult(balance.ETag != version || balance.Resource.Currency != "USD"
                ? InvestmentWriteStatus.Conflict : InvestmentWriteStatus.ReceiptLimitReached);
        }

        var doc = new InvestmentDocument
        {
            Id = Guid.NewGuid().ToString("N"), OwnerId = ownerId, ProfileId = profile.Resource.Id,
            BalanceId = balanceId, InvestmentType = investmentType.Id,
            State = "unfunded", Terms = terms
        };
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "investment", ResourceId = doc.Id,
            Outcome = Snapshot(ToInvestment(doc, "snapshot"))
        };
        profile.Resource.ETag = null;
        balance.Resource.ETag = null;
        balance.Resource.ReceiptCount++;
        using var batch = await container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .CreateItem(doc).CreateItem(receipt).ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new InvestmentWriteResult(InvestmentWriteStatus.Created, ToInvestment(doc, batch[2].ETag));
        if (batch.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return await ReadMutationReceipt(ownerId, receiptId, fingerprint, "investment", cancellationToken) is { Matches: true } committed
                ? await ReplayInvestment(committed.Receipt, ownerId, balanceId, cancellationToken)
                : new InvestmentWriteResult(InvestmentWriteStatus.Conflict);
        }
        throw new InvalidOperationException($"Investment creation failed with Cosmos status {(int)batch.StatusCode}.");
    }

    public async Task<HistoricalJourneyWriteResult> RecordHistoricalJourneyAsync(string ownerId, string balanceId, Guid requestId,
        string name, string? description, DateOnly gigStartDate, DateOnly effectiveDate, decimal payout, string terms,
        string version, CancellationToken cancellationToken) =>
        await RecordHistoricalJourneyCoreAsync(ownerId, balanceId, requestId, name, description, gigStartDate, effectiveDate,
            payout, terms, version, null, cancellationToken);

    private async Task<HistoricalJourneyWriteResult> RecordHistoricalJourneyCoreAsync(string ownerId, string balanceId, Guid requestId,
        string name, string? description, DateOnly gigStartDate, DateOnly effectiveDate, decimal payout, string terms,
        string version, JourneyRecoveryGuard? recovery, CancellationToken cancellationToken)
    {
        var type = investments.FindValid("fixed-rate", terms);
        var now = clock.GetUtcNow();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl) ||
            description?.Length > 1000 || description?.Any(char.IsControl) == true ||
            gigStartDate > effectiveDate || effectiveDate > DateOnly.FromDateTime(now.UtcDateTime) ||
            !FinancialAmounts.TryCents(payout, out var payoutCents) || type is null)
            return new(HistoricalJourneyWriteStatus.ValidationFailed);

        var receiptId = "historical-journey-request-" + requestId.ToString("N");
        var trimmedName = name.Trim();
        var trimmedDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
            { balanceId, name = trimmedName, description = trimmedDescription, gigStartDate, effectiveDate, payoutCents, terms }));
        var prior = await ReadMutationReceipt(ownerId, receiptId, fingerprint, "historical-journey", cancellationToken);
        if (prior is not null)
            return prior.Matches ? await ReplayHistoricalJourney(prior.Receipt, ownerId, balanceId, cancellationToken)
                : new(HistoricalJourneyWriteStatus.Conflict);
        if (recovery?.Completed == true)
            return new(HistoricalJourneyWriteStatus.Conflict);

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        var profile = balance is null ? null : await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (balance is null || profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.Missing, cancellationToken);
        if (balance.ETag != version || balance.Resource.Currency != "USD")
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.Conflict, cancellationToken);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.ReceiptLimitReached, cancellationToken);

        var journeyId = Guid.NewGuid().ToString("N");
        var gigId = Guid.NewGuid().ToString("N");
        var investmentId = Guid.NewGuid().ToString("N");
        var payoutId = Guid.NewGuid().ToString("N");
        var fundingId = Guid.NewGuid().ToString("N");
        IReadOnlyList<CashHistoryPoint> reconstructed;
        try
        {
            var documents = await ReadCashHistory(ownerId, profile.Resource.Id, balanceId, cancellationToken);
            var history = documents.Select(ToCashHistoryEvent).ToList();
            history.Add(new CashHistoryEvent(payoutId, effectiveDate, now, journeyId, 0, payoutCents));
            history.Add(new CashHistoryEvent(fundingId, effectiveDate, now, journeyId, 1, -payoutCents));
            reconstructed = CashHistory.Reconstruct(history);
        }
        catch (InvalidOperationException)
        {
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.InvalidHistory, cancellationToken);
        }
        catch (ArgumentException)
        {
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.InvalidHistory, cancellationToken);
        }
        catch (OverflowException)
        {
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.LimitExceeded, cancellationToken);
        }
        if (reconstructed[^1].CashAfterCents != balance.Resource.CashCents)
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.InvalidHistory, cancellationToken);

        var gig = new GigDocument
        {
            Id = gigId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Name = trimmedName, Description = trimmedDescription, StartDate = gigStartDate,
            PayoutCents = payoutCents, State = "completed", CompletionAmountCents = payoutCents,
            CompletedOn = effectiveDate, JourneyId = journeyId
        };
        var investment = new InvestmentDocument
        {
            Id = investmentId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            InvestmentType = type.Id, State = "active", Terms = terms, PrincipalCents = payoutCents,
            FundedOn = effectiveDate, Origin = "historical", RecordedAt = now, JourneyId = journeyId
        };
        var journey = new HistoricalJourneyDocument
        {
            Id = journeyId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            GigId = gigId, InvestmentId = investmentId, PayoutEntryId = payoutId, FundingEntryId = fundingId,
            EffectiveDate = effectiveDate, RecordedAt = now
        };
        LedgerDocument Entry(string id, string operation, long cents, string sourceId, int sequence) => new()
        {
            Id = id, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Operation = operation, AmountCents = cents, SourceId = sourceId, CreatedAt = now,
            EffectiveOn = effectiveDate, TransactionId = journeyId, Sequence = sequence, Historical = true,
            CashAfterCents = reconstructed.Single(point => point.Event.Id == id).CashAfterCents
        };
        var payoutEntry = Entry(payoutId, "gig-payout", payoutCents, gigId, 0);
        var fundingEntry = Entry(fundingId, "investment-funding", -payoutCents, investmentId, 1);
        var snapshot = new HistoricalJourney(journeyId, effectiveDate, ToGig(gig, "snapshot"), ToInvestment(investment, "snapshot"));
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "historical-journey", ResourceId = journeyId,
            Outcome = Snapshot(snapshot)
        };
        profile.Resource.ETag = null;
        balance.Resource.ETag = null;
        balance.Resource.ReceiptCount++;
        var transaction = container.CreateTransactionalBatch(new PartitionKey(ownerId))
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .CreateItem(gig).CreateItem(investment).CreateItem(journey)
            .CreateItem(payoutEntry).CreateItem(fundingEntry).CreateItem(receipt);
        if (recovery is not null)
            CompleteRecovery(transaction, recovery);
        using var batch = await transaction.ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new(HistoricalJourneyWriteStatus.Created, snapshot with
                { Gig = ToGig(gig, batch[2].ETag), Investment = ToInvestment(investment, batch[3].ETag) });
        if (batch.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            return await HistoricalJourneyReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyWriteStatus.Conflict, cancellationToken);
        throw new InvalidOperationException($"Historical journey creation failed with Cosmos status {(int)batch.StatusCode}.");
    }

    private async Task<List<LedgerDocument>> ReadCashHistory(string ownerId, string profileId, string balanceId, CancellationToken cancellationToken)
    {
        var query = new QueryDefinition("SELECT * FROM c WHERE c.kind = @kind AND c.balanceId = @balanceId")
            .WithParameter("@kind", "balance-ledger").WithParameter("@balanceId", balanceId);
        using var iterator = container.GetItemQueryIterator<LedgerDocument>(query, requestOptions:
            new QueryRequestOptions { PartitionKey = new PartitionKey(ownerId) });
        var history = new List<LedgerDocument>();
        while (iterator.HasMoreResults)
        {
            var page = await iterator.ReadNextAsync(cancellationToken);
            foreach (var entry in page)
            {
                if (entry.Kind != "balance-ledger" || entry.OwnerId != ownerId || entry.ProfileId != profileId ||
                    entry.BalanceId != balanceId ||
                    !entry.EffectiveOn.HasValue || string.IsNullOrWhiteSpace(entry.TransactionId) ||
                    !entry.Sequence.HasValue)
                    throw new InvalidOperationException("The stored cash history is invalid.");
                history.Add(entry);
            }
        }
        return history;
    }

    private static CashHistoryEvent ToCashHistoryEvent(LedgerDocument entry) =>
        new(entry.Id, entry.EffectiveOn!.Value, entry.CreatedAt, entry.TransactionId!, entry.Sequence!.Value, entry.AmountCents);

    public async Task<HistoricalJourneyUndoResult> UndoHistoricalJourneyAsync(string ownerId, string balanceId, string journeyId,
        Guid requestId, string balanceVersion, CancellationToken cancellationToken) =>
        await UndoHistoricalJourneyCoreAsync(ownerId, balanceId, journeyId, requestId, balanceVersion, null, cancellationToken);

    private async Task<HistoricalJourneyUndoResult> UndoHistoricalJourneyCoreAsync(string ownerId, string balanceId, string journeyId,
        Guid requestId, string balanceVersion, JourneyRecoveryGuard? recovery, CancellationToken cancellationToken)
    {
        var receiptId = "historical-journey-undo-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new { balanceId, journeyId }));
        var prior = await ReadMutationReceipt(ownerId, receiptId, fingerprint, "historical-journey-undo", cancellationToken);
        if (prior is not null)
            return prior.Matches ? await ReplayHistoricalJourneyUndo(prior.Receipt, ownerId, balanceId, cancellationToken)
                : new(HistoricalJourneyUndoStatus.Conflict);
        if (recovery?.Completed == true)
            return new(HistoricalJourneyUndoStatus.Conflict);

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        var profile = balance is null ? null : await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (balance is null || profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Missing, cancellationToken);
        if (balance.ETag != balanceVersion || balance.Resource.Currency != "USD")
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Conflict, cancellationToken);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.ReceiptLimitReached, cancellationToken);
        if (string.IsNullOrEmpty(profile.ETag))
            throw new InvalidOperationException("The stored managed profile has no version.");

        var partition = new PartitionKey(ownerId);
        ItemResponse<HistoricalJourneyDocument> journeyResponse;
        ItemResponse<GigDocument> gigResponse;
        ItemResponse<InvestmentDocument> investmentResponse;
        ItemResponse<LedgerDocument> payoutResponse;
        ItemResponse<LedgerDocument> fundingResponse;
        try
        {
            journeyResponse = await container.ReadItemAsync<HistoricalJourneyDocument>(journeyId, partition, cancellationToken: cancellationToken);
            var stored = journeyResponse.Resource;
            if (stored.Kind != "historical-journey" || stored.Id != journeyId || stored.OwnerId != ownerId ||
                stored.ProfileId != profile.Resource.Id || stored.BalanceId != balanceId)
                return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Missing, cancellationToken);
            gigResponse = await container.ReadItemAsync<GigDocument>(stored.GigId, partition, cancellationToken: cancellationToken);
            investmentResponse = await container.ReadItemAsync<InvestmentDocument>(stored.InvestmentId, partition, cancellationToken: cancellationToken);
            payoutResponse = await container.ReadItemAsync<LedgerDocument>(stored.PayoutEntryId, partition, cancellationToken: cancellationToken);
            fundingResponse = await container.ReadItemAsync<LedgerDocument>(stored.FundingEntryId, partition, cancellationToken: cancellationToken);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Missing, cancellationToken);
        }

        var journey = journeyResponse.Resource;
        var gig = gigResponse.Resource;
        var investment = investmentResponse.Resource;
        var payout = payoutResponse.Resource;
        var funding = fundingResponse.Resource;
        if (gig.Kind != "gig" || gig.OwnerId != ownerId || gig.ProfileId != profile.Resource.Id || gig.BalanceId != balanceId ||
            gig.Id != journey.GigId || gig.JourneyId != journeyId || gig.State != "completed" ||
            gig.PayoutCents <= 0 || gig.CompletionAmountCents != gig.PayoutCents || gig.CompletedOn != journey.EffectiveDate ||
            investment.Kind != "investment" || investment.OwnerId != ownerId || investment.ProfileId != profile.Resource.Id ||
            investment.BalanceId != balanceId || investment.Id != journey.InvestmentId || investment.JourneyId != journeyId ||
            investment.State != "active" || investment.PrincipalCents != gig.PayoutCents || investment.FundedOn != journey.EffectiveDate ||
            investment.ClosedOn is not null || investment.ClosingValueCents is not null)
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Conflict, cancellationToken);

        bool IsJourneyEntry(LedgerDocument entry, string id, string operation, string source, long amount, int sequence) =>
            entry.Id == id && entry.Kind == "balance-ledger" && entry.OwnerId == ownerId &&
            entry.ProfileId == profile.Resource.Id && entry.BalanceId == balanceId && entry.Operation == operation &&
            entry.SourceId == source && entry.AmountCents == amount && entry.EffectiveOn == journey.EffectiveDate &&
            entry.CreatedAt == journey.RecordedAt && entry.TransactionId == journeyId && entry.Sequence == sequence && entry.Historical;
        if (!IsJourneyEntry(payout, journey.PayoutEntryId, "gig-payout", gig.Id, gig.PayoutCents, 0) ||
            !IsJourneyEntry(funding, journey.FundingEntryId, "investment-funding", investment.Id, -gig.PayoutCents, 1))
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Conflict, cancellationToken);
        if (string.IsNullOrEmpty(journeyResponse.ETag) || string.IsNullOrEmpty(gigResponse.ETag) ||
            string.IsNullOrEmpty(investmentResponse.ETag) || string.IsNullOrEmpty(payoutResponse.ETag) ||
            string.IsNullOrEmpty(fundingResponse.ETag))
            throw new InvalidOperationException("The stored historical journey has no version.");

        try
        {
            var documents = await ReadCashHistory(ownerId, profile.Resource.Id, balanceId, cancellationToken);
            if (documents.Count(entry => IsJourneyEntry(entry, payout.Id, "gig-payout", gig.Id, gig.PayoutCents, 0)) != 1 ||
                documents.Count(entry => IsJourneyEntry(entry, funding.Id, "investment-funding", investment.Id, -gig.PayoutCents, 1)) != 1 ||
                documents.Any(entry => entry.Id != payout.Id && entry.Id != funding.Id &&
                    (entry.SourceId == gig.Id || entry.SourceId == investment.Id || entry.TransactionId == journeyId)))
                return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Conflict, cancellationToken);
            var original = CashHistory.Reconstruct(documents.Select(ToCashHistoryEvent));
            var remaining = CashHistory.Reconstruct(documents.Where(entry => entry.Id != payout.Id && entry.Id != funding.Id)
                .Select(ToCashHistoryEvent));
            if ((original.Count == 0 ? 0 : original[^1].CashAfterCents) != balance.Resource.CashCents ||
                (remaining.Count == 0 ? 0 : remaining[^1].CashAfterCents) != balance.Resource.CashCents)
                return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.InvalidHistory, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.InvalidHistory, cancellationToken);
        }
        catch (ArgumentException)
        {
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.InvalidHistory, cancellationToken);
        }
        catch (OverflowException)
        {
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.InvalidHistory, cancellationToken);
        }

        var undoneAt = clock.GetUtcNow();
        var auditId = Guid.NewGuid().ToString("N");
        var audit = new HistoricalJourneyAudit
        {
            Id = auditId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Journey = journey, Gig = gig, Investment = investment,
            Payout = payout, Funding = funding, UndoneAt = undoneAt
        };
        var outcome = new HistoricalJourneyUndo(journeyId, auditId, undoneAt);
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "historical-journey-undo", ResourceId = auditId,
            Outcome = Snapshot(outcome)
        };
        profile.Resource.ETag = null;
        balance.Resource.ETag = null;
        balance.Resource.ReceiptCount++;
        var transaction = container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = balanceVersion })
            .DeleteItem(journey.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = journeyResponse.ETag })
            .DeleteItem(gig.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = gigResponse.ETag })
            .DeleteItem(investment.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = investmentResponse.ETag })
            .DeleteItem(payout.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = payoutResponse.ETag })
            .DeleteItem(funding.Id, new TransactionalBatchItemRequestOptions { IfMatchEtag = fundingResponse.ETag })
            .CreateItem(audit).CreateItem(receipt);
        if (recovery is not null)
            CompleteRecovery(transaction, recovery);
        using var batch = await transaction.ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new(HistoricalJourneyUndoStatus.Undone, outcome);
        if (batch.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            return await HistoricalJourneyUndoReceiptOr(ownerId, balanceId, receiptId, fingerprint, HistoricalJourneyUndoStatus.Conflict, cancellationToken);
        throw new InvalidOperationException($"Historical journey undo failed with Cosmos status {(int)batch.StatusCode}.");
    }

    private async Task<HistoricalJourneyUndoResult> HistoricalJourneyUndoReceiptOr(string ownerId, string balanceId,
        string receiptId, string fingerprint, HistoricalJourneyUndoStatus otherwise, CancellationToken cancellationToken)
    {
        var receipt = await ReadMutationReceipt(ownerId, receiptId, fingerprint, "historical-journey-undo", cancellationToken);
        return receipt is null ? new(otherwise)
            : receipt.Matches ? await ReplayHistoricalJourneyUndo(receipt.Receipt, ownerId, balanceId, cancellationToken)
            : new(HistoricalJourneyUndoStatus.Conflict);
    }

    private async Task<HistoricalJourneyUndoResult> ReplayHistoricalJourneyUndo(MutationReceipt receipt, string ownerId,
        string balanceId, CancellationToken cancellationToken)
    {
        var snapshot = Restore<HistoricalJourneyUndo>(receipt);
        if (snapshot is null || receipt.BalanceId != balanceId || receipt.ResourceId != snapshot.AuditId ||
            await GetAsync(ownerId, balanceId, cancellationToken) is null)
            return new(HistoricalJourneyUndoStatus.Missing);
        try
        {
            var audit = (await container.ReadItemAsync<HistoricalJourneyAudit>(snapshot.AuditId, new PartitionKey(ownerId),
                cancellationToken: cancellationToken)).Resource;
            return audit.Kind == "historical-journey-audit" && audit.Id == snapshot.AuditId && audit.OwnerId == ownerId &&
                audit.ProfileId == receipt.ProfileId && audit.BalanceId == balanceId && audit.Journey.Id == snapshot.JourneyId
                ? new(HistoricalJourneyUndoStatus.Replayed, snapshot)
                : new(HistoricalJourneyUndoStatus.Missing);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new(HistoricalJourneyUndoStatus.Missing);
        }
    }

    private async Task<HistoricalJourneyWriteResult> HistoricalJourneyReceiptOr(string ownerId, string balanceId,
        string receiptId, string fingerprint, HistoricalJourneyWriteStatus otherwise, CancellationToken cancellationToken)
    {
        var receipt = await ReadMutationReceipt(ownerId, receiptId, fingerprint, "historical-journey", cancellationToken);
        return receipt is null ? new(otherwise)
            : receipt.Matches ? await ReplayHistoricalJourney(receipt.Receipt, ownerId, balanceId, cancellationToken)
            : new(HistoricalJourneyWriteStatus.Conflict);
    }

    private async Task<HistoricalJourneyWriteResult> ReplayHistoricalJourney(MutationReceipt receipt, string ownerId,
        string balanceId, CancellationToken cancellationToken)
    {
        var snapshot = Restore<HistoricalJourney>(receipt);
        if (snapshot is null || receipt.BalanceId != balanceId || receipt.ResourceId != snapshot.Id)
            return new(HistoricalJourneyWriteStatus.Missing);
        try
        {
            var journey = (await container.ReadItemAsync<HistoricalJourneyDocument>(snapshot.Id, new PartitionKey(ownerId),
                cancellationToken: cancellationToken)).Resource;
            if (journey.Kind != "historical-journey" || journey.Id != snapshot.Id || journey.OwnerId != ownerId ||
                journey.ProfileId != receipt.ProfileId || journey.BalanceId != balanceId ||
                journey.EffectiveDate != snapshot.EffectiveDate || journey.GigId != snapshot.Gig.Id ||
                journey.InvestmentId != snapshot.Investment.Id)
                return new(HistoricalJourneyWriteStatus.Missing);
            var gig = await GetGigAsync(ownerId, balanceId, journey.GigId, cancellationToken);
            var investment = await GetInvestmentAsync(ownerId, balanceId, journey.InvestmentId, cancellationToken);
            return gig is null || investment is null ? new(HistoricalJourneyWriteStatus.Missing)
                : new(HistoricalJourneyWriteStatus.Replayed, snapshot with
                    { Gig = snapshot.Gig with { Version = gig.Version, JourneyId = gig.JourneyId },
                        Investment = snapshot.Investment with { Version = investment.Version, JourneyId = investment.JourneyId } });
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new(HistoricalJourneyWriteStatus.Missing);
        }
    }

    public async Task<GigPage?> ListGigsAsync(string ownerId, string balanceId, string? continuationToken, CancellationToken cancellationToken)
    {
        if (await GetAsync(ownerId, balanceId, cancellationToken) is null)
            return null;
        var query = new QueryDefinition("SELECT * FROM c WHERE c.kind = @kind AND c.balanceId = @balanceId")
            .WithParameter("@kind", "gig").WithParameter("@balanceId", balanceId);
        try
        {
            using var iterator = container.GetItemQueryIterator<GigDocument>(query, continuationToken,
                new QueryRequestOptions { PartitionKey = new PartitionKey(ownerId), MaxItemCount = 25 });
            var page = await iterator.ReadNextAsync(cancellationToken);
            return new GigPage(page.Select(doc =>
            {
                if (doc.OwnerId != ownerId || doc.BalanceId != balanceId)
                    throw new InvalidOperationException("The stored gig is invalid.");
                return ToGig(doc, doc.ETag);
            }).ToArray(), page.ContinuationToken);
        }
        catch (CosmosException ex) when (continuationToken is not null && ex.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new InvalidBalanceContinuationException(ex);
        }
    }

    public async Task<Gig?> GetGigAsync(string ownerId, string balanceId, string gigId, CancellationToken cancellationToken)
    {
        if (await GetAsync(ownerId, balanceId, cancellationToken) is null)
            return null;
        try
        {
            var response = await container.ReadItemAsync<GigDocument>(gigId, new PartitionKey(ownerId), cancellationToken: cancellationToken);
            var doc = response.Resource;
            return doc.OwnerId == ownerId && doc.BalanceId == balanceId && doc.Kind == "gig"
                ? ToGig(doc, response.ETag) : null;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<GigWriteResult> CreateGigAsync(string ownerId, string balanceId, Guid requestId,
        string name, string? description, DateOnly startDate, decimal payout, GigState state,
        string version, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl) ||
            description?.Length > 1000 || description?.Any(char.IsControl) == true ||
            !FinancialAmounts.TryCents(payout, out var payoutCents) || payoutCents <= 0 ||
            !Enum.IsDefined(state))
            return new GigWriteResult(GigWriteStatus.ValidationFailed);

        var partition = new PartitionKey(ownerId);
        var receiptId = "gig-request-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
        {
            balanceId, name = name.Trim(), description = description?.Trim(), startDate = startDate.ToString("yyyy-MM-dd"),
            payoutCents, state = state.ToString()
        }));
        if (await ReadMutationReceipt(ownerId, receiptId, fingerprint, "gig", cancellationToken) is { } replay)
            return replay.Matches
                ? await ReplayGig(replay.Receipt, ownerId, balanceId, cancellationToken)
                : new GigWriteResult(GigWriteStatus.Conflict);

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return new GigWriteResult(GigWriteStatus.Missing);
        var profile = await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return new GigWriteResult(GigWriteStatus.Missing);
        if (balance.ETag != version || balance.Resource.Currency != "USD")
            return new GigWriteResult(GigWriteStatus.Conflict);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return new GigWriteResult(GigWriteStatus.ReceiptLimitReached);

        var newGigId = Guid.NewGuid().ToString("N");
        var change = BalanceRules.ChangeGigState(null, state, payout);
        var resultingCash = balance.Resource.CashCents;
        LedgerDocument? entry = null;
        if (change.CreatesPayout)
        {
            resultingCash = checked(balance.Resource.CashCents + payoutCents);
            if (!FinancialAmounts.IsRepresentable(resultingCash))
                return new GigWriteResult(GigWriteStatus.ValidationFailed);
            entry = CreateLedgerEntry(ownerId, profile.Resource.Id, balanceId, "gig-payout",
                payoutCents, resultingCash, newGigId);
        }

        var doc = new GigDocument
        {
            Id = newGigId, OwnerId = ownerId, ProfileId = profile.Resource.Id,
            BalanceId = balanceId, Name = name.Trim(), Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            StartDate = startDate, PayoutCents = payoutCents, State = state.ToString().ToLowerInvariant(),
            CompletionAmountCents = change.CreatesPayout ? payoutCents : null,
            CompletedAt = change.CreatesPayout ? clock.GetUtcNow() : null
        };
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "gig", ResourceId = doc.Id,
            Outcome = Snapshot(ToGig(doc, "snapshot"))
        };
        profile.Resource.ETag = null;
        balance.Resource.ETag = null;
        balance.Resource.CashCents = resultingCash;
        balance.Resource.ReceiptCount++;
        var batch = container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .CreateItem(doc).CreateItem(receipt);
        if (entry is not null)
            batch.CreateItem(entry);
        using var result = await batch.ExecuteAsync(cancellationToken);
        if (result.IsSuccessStatusCode)
            return new GigWriteResult(GigWriteStatus.Created, ToGig(doc, result[2].ETag));
        if (result.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return await ReadMutationReceipt(ownerId, receiptId, fingerprint, "gig", cancellationToken) is { Matches: true } committed
                ? await ReplayGig(committed.Receipt, ownerId, balanceId, cancellationToken)
                : new GigWriteResult(GigWriteStatus.Conflict);
        }
        throw new InvalidOperationException($"Gig creation failed with Cosmos status {(int)result.StatusCode}.");
    }

    public async Task<GigWriteResult> UpdateGigAsync(string ownerId, string balanceId, string gigId, Guid requestId,
        string name, string? description, DateOnly startDate, decimal payout, GigState state,
        string version, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 || name.Any(char.IsControl) ||
            description?.Length > 1000 || description?.Any(char.IsControl) == true ||
            !FinancialAmounts.TryCents(payout, out var payoutCents) || payoutCents <= 0 ||
            !Enum.IsDefined(state))
            return new GigWriteResult(GigWriteStatus.ValidationFailed);

        var partition = new PartitionKey(ownerId);
        var receiptId = "gig-request-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
        {
            balanceId, gigId, name = name.Trim(), description = description?.Trim(),
            startDate = startDate.ToString("yyyy-MM-dd"), payoutCents, state = state.ToString()
        }));
        if (await ReadMutationReceipt(ownerId, receiptId, fingerprint, "gig", cancellationToken) is { } replay)
            return replay.Matches
                ? await ReplayGig(replay.Receipt, ownerId, balanceId, cancellationToken)
                : new GigWriteResult(GigWriteStatus.Conflict);

        ItemResponse<GigDocument> gigResponse;
        try
        {
            gigResponse = await container.ReadItemAsync<GigDocument>(gigId, partition, cancellationToken: cancellationToken);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new GigWriteResult(GigWriteStatus.Missing);
        }
        var gig = gigResponse.Resource;
        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        var profile = balance is null ? null : await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (gig.Kind != "gig" || gig.OwnerId != ownerId || gig.BalanceId != balanceId ||
            balance is null || profile is null || profile.Resource.Deleting ||
            profile.Resource.BalanceId != balanceId || gig.ProfileId != profile.Resource.Id)
            return new GigWriteResult(GigWriteStatus.Missing);
        if (gig.JourneyId is not null)
            return new GigWriteResult(GigWriteStatus.Conflict);
        if (gigResponse.ETag != version)
            return new GigWriteResult(GigWriteStatus.Conflict);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return new GigWriteResult(GigWriteStatus.ReceiptLimitReached);
        if (!Enum.TryParse<GigState>(gig.State, true, out var previous))
            throw new InvalidOperationException("The stored gig state is invalid.");
        if (previous == GigState.Completed && state == GigState.Completed)
            return new GigWriteResult(GigWriteStatus.Conflict);
        if (previous == GigState.Completed)
        {
            name = gig.Name;
            description = gig.Description;
            startDate = gig.StartDate;
            payoutCents = gig.PayoutCents;
        }

        var change = BalanceRules.ChangeGigState(previous, state, payoutCents / 100m);
        var deltaCents = change.CreatesPayout ? payoutCents : change.ReversesPayout ? -payoutCents : 0;
        var resultingCash = checked(balance.Resource.CashCents + deltaCents);
        if (!change.ReversesPayout && resultingCash < 0)
            return new GigWriteResult(GigWriteStatus.Conflict);
        if (!FinancialAmounts.IsRepresentable(resultingCash))
            return new GigWriteResult(GigWriteStatus.ValidationFailed);

        LedgerDocument? entry = null;
        if (change.CreatesPayout || change.ReversesPayout)
            entry = CreateLedgerEntry(ownerId, profile.Resource.Id, balanceId,
                change.CreatesPayout ? "gig-payout" : "gig-payout-reversal",
                deltaCents, resultingCash, gigId);

        gig.Name = name.Trim();
        gig.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        gig.StartDate = startDate;
        gig.PayoutCents = payoutCents;
        gig.State = state.ToString().ToLowerInvariant();
        if (change.CreatesPayout)
        {
            gig.CompletionAmountCents = payoutCents;
            gig.CompletedAt = clock.GetUtcNow();
        }
        else if (change.ReversesPayout)
        {
            gig.CompletionAmountCents = null;
            gig.CompletedAt = null;
        }
        gig.ETag = null;
        balance.Resource.CashCents = resultingCash;
        balance.Resource.ReceiptCount++;
        balance.Resource.ETag = null;
        profile.Resource.ETag = null;
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "gig", ResourceId = gigId,
            Outcome = Snapshot(ToGig(gig, "snapshot"))
        };
        var batch = container.CreateTransactionalBatch(partition)
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = balance.ETag })
            .ReplaceItem(gigId, gig, new TransactionalBatchItemRequestOptions { IfMatchEtag = version })
            .CreateItem(receipt);
        if (entry is not null)
            batch.CreateItem(entry);
        using var result = await batch.ExecuteAsync(cancellationToken);
        if (result.IsSuccessStatusCode)
            return new GigWriteResult(GigWriteStatus.Updated, ToGig(gig, result[2].ETag));
        if (result.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            return await ReadMutationReceipt(ownerId, receiptId, fingerprint, "gig", cancellationToken) is { Matches: true } committed
                ? await ReplayGig(committed.Receipt, ownerId, balanceId, cancellationToken)
                : new GigWriteResult(GigWriteStatus.Conflict);
        throw new InvalidOperationException($"Gig update failed with Cosmos status {(int)result.StatusCode}.");
    }

    public async Task<TransitionResult> TransitionAsync(string ownerId, string balanceId, Guid requestId,
        string source, string destination, decimal amount, string sourceVersion, string destinationVersion,
        string balanceVersion, CancellationToken cancellationToken)
    {
        if (!FinancialAmounts.TryCents(amount, out var amountCents) || amountCents <= 0)
            return new TransitionResult(TransitionStatus.ValidationFailed, 0m, balanceVersion);
        var receiptId = "transition-request-" + requestId.ToString("N");
        var fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
        { balanceId, source, destination, amountCents }));
        if (await ReadMutationReceipt(ownerId, receiptId, fingerprint, "transition", cancellationToken) is { } prior)
            return prior.Matches
                ? await ReplayTransition(prior.Receipt, ownerId, balanceId, cancellationToken)
                : new TransitionResult(TransitionStatus.Conflict, 0m, balanceVersion);

        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        if (balance is null)
            return new TransitionResult(TransitionStatus.Missing, 0m, balanceVersion);
        var profile = await ReadProfile(ownerId, balance.Resource.ProfileId, cancellationToken);
        if (profile is null || profile.Resource.Deleting || profile.Resource.BalanceId != balanceId)
            return new TransitionResult(TransitionStatus.Missing, 0m, balanceVersion);
        TransitionResult Failure(TransitionStatus status) =>
            new(status, balance.Resource.CashCents / 100m, balance.ETag ?? balanceVersion);
        if (balance.ETag != balanceVersion || balance.Resource.Currency != "USD")
            return Failure(TransitionStatus.Conflict);
        // Transitions out of investments need valuation, which is not available yet.
        if (source != "cash" || destination == "cash")
            return Failure(source == "cash" ? TransitionStatus.ValidationFailed : TransitionStatus.ValueUnavailable);
        if (balance.Resource.ReceiptCount >= ReceiptLimit)
            return Failure(TransitionStatus.ReceiptLimitReached);

        ItemResponse<InvestmentDocument> destinationResponse;
        try
        {
            destinationResponse = await container.ReadItemAsync<InvestmentDocument>(destination, new PartitionKey(ownerId), cancellationToken: cancellationToken);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return Failure(TransitionStatus.ValidationFailed);
        }
        var doc = destinationResponse.Resource;
        if (doc.Kind != "investment" || doc.OwnerId != ownerId || doc.BalanceId != balanceId ||
            doc.ProfileId != profile.Resource.Id)
            return Failure(TransitionStatus.ValidationFailed);
        if (destinationResponse.ETag != destinationVersion)
            return Failure(TransitionStatus.Conflict);
        if (doc.State != "unfunded" || investments.FindValid(doc.InvestmentType, doc.Terms)?.CanFund != true)
            return Failure(TransitionStatus.ValidationFailed);
        if (balance.Resource.CashCents < amountCents)
            return Failure(TransitionStatus.InsufficientFunds);

        var resultingCash = balance.Resource.CashCents - amountCents;
        doc.State = "active";
        doc.PrincipalCents = amountCents;
        doc.FundedOn = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        doc.ETag = null;
        balance.Resource.CashCents = resultingCash;
        balance.Resource.ReceiptCount++;
        balance.Resource.ETag = null;
        profile.Resource.ETag = null;
        var entry = CreateLedgerEntry(ownerId, profile.Resource.Id, balanceId, "investment-funding",
            -amountCents, resultingCash, doc.Id);
        var receipt = new MutationReceipt
        {
            Id = receiptId, OwnerId = ownerId, ProfileId = profile.Resource.Id, BalanceId = balanceId,
            Fingerprint = fingerprint, ResourceType = "transition", ResourceId = doc.Id,
            Outcome = Snapshot(new TransitionResult(TransitionStatus.Updated, resultingCash / 100m, "snapshot",
                Destination: ToInvestment(doc, "snapshot"), Entry: ToEntry(entry)))
        };
        using var batch = await container.CreateTransactionalBatch(new PartitionKey(ownerId))
            .ReplaceItem(profile.Resource.Id, profile.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = profile.ETag })
            .ReplaceItem(balanceId, balance.Resource, new TransactionalBatchItemRequestOptions { IfMatchEtag = balanceVersion })
            .ReplaceItem(destination, doc, new TransactionalBatchItemRequestOptions { IfMatchEtag = destinationVersion })
            .CreateItem(entry).CreateItem(receipt).ExecuteAsync(cancellationToken);
        if (batch.IsSuccessStatusCode)
            return new TransitionResult(TransitionStatus.Updated, resultingCash / 100m, batch[1].ETag,
                Destination: ToInvestment(doc, batch[2].ETag), Entry: ToEntry(entry));
        if (batch.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            return await ReadMutationReceipt(ownerId, receiptId, fingerprint, "transition", cancellationToken) is { Matches: true } committed
                ? await ReplayTransition(committed.Receipt, ownerId, balanceId, cancellationToken)
                : new TransitionResult(TransitionStatus.Conflict, 0m, balanceVersion);
        throw new InvalidOperationException($"Transition failed with Cosmos status {(int)batch.StatusCode}.");
    }

    private async Task<TransitionResult> ReplayTransition(MutationReceipt receipt, string ownerId,
        string balanceId, CancellationToken cancellationToken)
    {
        var snapshot = Restore<TransitionResult>(receipt);
        var balance = await ReadBalance(ownerId, balanceId, cancellationToken);
        var current = await GetInvestmentAsync(ownerId, balanceId, receipt.ResourceId, cancellationToken);
        if (snapshot?.Destination is null || balance is null || current is null)
            return new TransitionResult(TransitionStatus.Missing, 0m, "");
        return snapshot with
        {
            Status = TransitionStatus.Replayed,
            BalanceVersion = balance.ETag ?? "",
            Destination = snapshot.Destination with { Version = current.Version }
        };
    }

    private LedgerDocument CreateLedgerEntry(string ownerId, string profileId, string balanceId,
        string operation, long amountCents, long cashAfterCents, string? sourceId = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = clock.GetUtcNow();
        return new()
        {
            Id = id, OwnerId = ownerId, ProfileId = profileId,
            BalanceId = balanceId, Operation = operation, AmountCents = amountCents,
            CashAfterCents = cashAfterCents, SourceId = sourceId, CreatedAt = now,
            EffectiveOn = DateOnly.FromDateTime(now.UtcDateTime), TransactionId = id, Sequence = 0
        };
    }

    private async Task<InvestmentWriteResult> ReplayInvestment(MutationReceipt receipt, string ownerId,
        string balanceId, CancellationToken cancellationToken)
    {
        var snapshot = Restore<Investment>(receipt);
        var current = await GetInvestmentAsync(ownerId, balanceId, receipt.ResourceId, cancellationToken);
        return snapshot is null || current is null
            ? new InvestmentWriteResult(InvestmentWriteStatus.Missing)
            : new InvestmentWriteResult(InvestmentWriteStatus.Replayed, snapshot with { Version = current.Version });
    }

    private async Task<GigWriteResult> ReplayGig(MutationReceipt receipt, string ownerId,
        string balanceId, CancellationToken cancellationToken)
    {
        var snapshot = Restore<Gig>(receipt);
        var current = await GetGigAsync(ownerId, balanceId, receipt.ResourceId, cancellationToken);
        return snapshot is null || current is null
            ? new GigWriteResult(GigWriteStatus.Missing)
            : new GigWriteResult(GigWriteStatus.Replayed, snapshot with { Version = current.Version });
    }

    private async Task<ReceiptRead?> ReadMutationReceipt(string ownerId, string receiptId,
        string fingerprint, string resourceType, CancellationToken cancellationToken)
    {
        try
        {
            var receipt = (await container.ReadItemAsync<MutationReceipt>(receiptId, new PartitionKey(ownerId),
                cancellationToken: cancellationToken)).Resource;
            if (receipt.OwnerId != ownerId || receipt.Id != receiptId || receipt.Kind != "financial-mutation-receipt" ||
                receipt.ResourceType != resourceType || string.IsNullOrEmpty(receipt.Fingerprint))
                throw new InvalidOperationException("The stored financial mutation receipt is invalid.");
            return new ReceiptRead(receipt, AuthenticationService.FixedEquals(receipt.Fingerprint, fingerprint));
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private Investment ToInvestment(InvestmentDocument doc, string? version)
    {
        if (string.IsNullOrEmpty(version) || !Enum.TryParse<InvestmentState>(doc.State, true, out var state) ||
            investments.FindValid(doc.InvestmentType, doc.Terms) is null)
            throw new InvalidOperationException("The stored investment is invalid.");
        return new Investment(doc.Id, doc.BalanceId, doc.InvestmentType, state, doc.PrincipalCents / 100m,
            doc.FundedOn, doc.ClosedOn, doc.ClosingValueCents.HasValue ? doc.ClosingValueCents.Value / 100m : null,
            doc.Terms, version, doc.Origin, doc.RecordedAt, doc.JourneyId);
    }

    private static Gig ToGig(GigDocument doc, string? version)
    {
        if (string.IsNullOrEmpty(version) || !Enum.TryParse<GigState>(doc.State, true, out var state))
            throw new InvalidOperationException("The stored gig is invalid.");
        return new Gig(doc.Id, doc.BalanceId, doc.Name, doc.Description, doc.StartDate,
            doc.PayoutCents / 100m, state,
            doc.CompletionAmountCents.HasValue ? doc.CompletionAmountCents.Value / 100m : null,
            doc.CompletedAt, version, doc.CompletedOn, doc.JourneyId);
    }

    private async Task<LedgerWriteResult> ReceiptOr(string ownerId, string receiptId, string fingerprint,
        LedgerWriteStatus otherwise, CancellationToken cancellationToken) =>
        await ReadReceipt(ownerId, receiptId, fingerprint, cancellationToken) ?? new LedgerWriteResult(otherwise);

    private async Task<LedgerWriteResult?> ReadReceipt(string ownerId, string receiptId, string fingerprint,
        CancellationToken cancellationToken)
    {
        try
        {
            var receipt = (await container.ReadItemAsync<FinancialReceipt>(receiptId, new PartitionKey(ownerId),
                cancellationToken: cancellationToken)).Resource;
            if (receipt.OwnerId != ownerId || receipt.Id != receiptId || receipt.Kind != "financial-receipt" ||
                receipt.Entry is null || receipt.Entry.Kind != "balance-ledger" ||
                receipt.Entry.OwnerId != ownerId || receipt.Entry.ProfileId != receipt.ProfileId ||
                receipt.Entry.BalanceId != receipt.BalanceId || string.IsNullOrEmpty(receipt.Fingerprint))
                throw new InvalidOperationException("The stored financial receipt is invalid.");
            return AuthenticationService.FixedEquals(receipt.Fingerprint, fingerprint)
                ? new LedgerWriteResult(LedgerWriteStatus.Replayed, ToEntry(receipt.Entry))
                : new LedgerWriteResult(LedgerWriteStatus.Conflict);
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static LedgerEntry ToEntry(LedgerDocument entry) => new(
        entry.Id, entry.BalanceId, entry.Operation, entry.AmountCents / 100m, entry.CashAfterCents / 100m, entry.CreatedAt);

    private async Task<ItemResponse<ProfileDocument>?> ReadProfile(string ownerId, string profileId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await container.ReadItemAsync<ProfileDocument>(profileId, new PartitionKey(ownerId), cancellationToken: cancellationToken);
            if (result.Resource.Kind != "managed-profile" || result.Resource.OwnerId != ownerId || result.Resource.Id != profileId)
                throw new InvalidOperationException("The stored managed profile is invalid.");
            return result;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<ItemResponse<BalanceDocument>?> ReadBalance(string ownerId, string balanceId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await container.ReadItemAsync<BalanceDocument>(balanceId, new PartitionKey(ownerId), cancellationToken: cancellationToken);
            if (result.Resource.Kind != "balance" || result.Resource.OwnerId != ownerId || result.Resource.Id != balanceId ||
                !Guid.TryParseExact(result.Resource.ProfileId, "N", out _) ||
                !FinancialAmounts.IsRepresentable(result.Resource.CashCents))
                throw new InvalidOperationException("The stored balance is invalid.");
            return result;
        }
        catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Balance ToBalance(BalanceDocument document, string? version) =>
        !string.IsNullOrEmpty(version)
            ? new Balance(document.Id, document.ProfileId, document.Currency, document.CashCents / 100m, version)
            : throw new InvalidOperationException("The stored balance has no version.");
}
