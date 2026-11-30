using System.Net;
using Khata.Application;
using Khata.Infrastructure;
using Khata.Investments;
using Microsoft.Azure.Cosmos;
using Moq;
using BalanceDocument = Khata.Infrastructure.CosmosManagedProfileStore.BalanceDocument;
using ProfileDocument = Khata.Infrastructure.CosmosManagedProfileStore.Document;
using GigDocument = Khata.Infrastructure.CosmosBalanceStore.GigDocument;
using InvestmentDocument = Khata.Infrastructure.CosmosBalanceStore.InvestmentDocument;
using LedgerDocument = Khata.Infrastructure.CosmosBalanceStore.LedgerDocument;
using JourneyDocument = Khata.Infrastructure.CosmosBalanceStore.HistoricalJourneyDocument;
using JourneyAudit = Khata.Infrastructure.CosmosBalanceStore.HistoricalJourneyAudit;
using Receipt = Khata.Infrastructure.CosmosBalanceStore.MutationReceipt;

namespace Khata.UnitTests;

public class HistoricalJourneyStoreTests
{
    private const string ProfileId = "0123456789abcdef0123456789abcdef";
    private const string BalanceId = "11111111111111111111111111111111";
    private static readonly Guid RequestId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    private static readonly DateOnly GigStartDate = new(2023, 12, 20);
    private static readonly DateOnly EffectiveDate = new(2024, 1, 1);
    private static readonly string Terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Annually);
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RecordsLinkedJourneyAndDatedLedgerEntriesAtomicallyAndReplays()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD", CashCents = 1000 };
        var container = SetupContainer(balance);
        SetupHistory(container, new LedgerDocument
        {
            Id = "deposit", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Operation = "deposit",
            AmountCents = 1000, CashAfterCents = 1000, CreatedAt = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });
        var batch = new Mock<TransactionalBatch>();
        container.Setup(c => c.CreateTransactionalBatch(new PartitionKey("owner"))).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(It.IsAny<string>(), It.IsAny<ProfileDocument>(),
            It.Is<TransactionalBatchItemRequestOptions>(o => o.IfMatchEtag == "\"profile\""))).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(BalanceId, balance,
            It.Is<TransactionalBatchItemRequestOptions>(o => o.IfMatchEtag == "\"balance\""))).Returns(batch.Object);
        GigDocument? gig = null;
        InvestmentDocument? investment = null;
        JourneyDocument? journey = null;
        Receipt? receipt = null;
        var entries = new List<LedgerDocument>();
        batch.Setup(b => b.CreateItem(It.IsAny<GigDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<GigDocument, TransactionalBatchItemRequestOptions>((item, _) => gig = item).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<InvestmentDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<InvestmentDocument, TransactionalBatchItemRequestOptions>((item, _) => investment = item).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<JourneyDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<JourneyDocument, TransactionalBatchItemRequestOptions>((item, _) => journey = item).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<LedgerDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<LedgerDocument, TransactionalBatchItemRequestOptions>((item, _) => entries.Add(item)).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<Receipt>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<Receipt, TransactionalBatchItemRequestOptions>((item, _) => receipt = item).Returns(batch.Object);
        var response = new Mock<TransactionalBatchResponse>();
        response.SetupGet(r => r.IsSuccessStatusCode).Returns(true);
        var operation = new Mock<TransactionalBatchOperationResult>();
        operation.SetupGet(o => o.ETag).Returns("\"resource\"");
        response.Setup(r => r[2]).Returns(operation.Object);
        response.Setup(r => r[3]).Returns(operation.Object);
        batch.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response.Object);

        var store = new CosmosBalanceStore(container.Object, new FixedClock());
        var created = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "  Chores  ", null,
            GigStartDate, EffectiveDate, 20m, Terms, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyWriteStatus.Created, created.Status);
        Assert.NotNull(gig);
        Assert.NotNull(investment);
        Assert.NotNull(journey);
        Assert.NotNull(receipt);
        Assert.Equal(journey.Id, gig.JourneyId);
        Assert.Equal(journey.Id, investment.JourneyId);
        Assert.Equal(journey.Id, created.Journey!.Gig.JourneyId);
        Assert.Equal(journey.Id, created.Journey.Investment.JourneyId);
        Assert.Equal(EffectiveDate, gig.CompletedOn);
        Assert.Equal(GigStartDate, gig.StartDate);
        Assert.Null(gig.CompletedAt);
        Assert.Equal(EffectiveDate, investment.FundedOn);
        Assert.Equal("Chores", gig.Name);
        Assert.Equal(1000, balance.CashCents);
        Assert.Equal(1, balance.ReceiptCount);
        Assert.Equal(2, entries.Count);
        Assert.Equal(new long[] { 2000, -2000 }, entries.Select(item => item.AmountCents));
        Assert.Equal(new long[] { 2000, 0 }, entries.Select(item => item.CashAfterCents));
        Assert.All(entries, item => { Assert.Equal(EffectiveDate, item.EffectiveOn); Assert.Equal(journey.Id, item.TransactionId); });
        Assert.Equal(new int?[] { 0, 1 }, entries.Select(item => item.Sequence));
        Assert.Equal(journey.PayoutEntryId, entries[0].Id);
        Assert.Equal(journey.FundingEntryId, entries[1].Id);

        container.Setup(c => c.ReadItemAsync<Receipt>(receipt.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(receipt, "\"receipt\""));
        container.Setup(c => c.ReadItemAsync<JourneyDocument>(journey.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(journey, "\"journey\""));
        container.Setup(c => c.ReadItemAsync<GigDocument>(gig.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(gig, "\"gig\""));
        container.Setup(c => c.ReadItemAsync<InvestmentDocument>(investment.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(investment, "\"investment\""));
        var replay = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 20m, Terms, "\"old\"", default);
        var conflict = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 21m, Terms, "\"old\"", default);
        Assert.Equal(HistoricalJourneyWriteStatus.Replayed, replay.Status);
        Assert.Equal(journey.Id, replay.Journey!.Id);
        Assert.Equal("\"gig\"", replay.Journey.Gig.Version);
        Assert.Equal(journey.Id, replay.Journey.Gig.JourneyId);
        Assert.Equal(journey.Id, replay.Journey.Investment.JourneyId);
        Assert.Equal(HistoricalJourneyWriteStatus.Conflict, conflict.Status);
        container.Verify(c => c.CreateTransactionalBatch(new PartitionKey("owner")), Times.Once);
    }

    [Fact]
    public async Task RejectsInvalidHistoryAndStaleOrDeletingProfileWithoutWriting()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD", CashCents = 100 };
        var container = SetupContainer(balance);
        SetupHistory(container);
        var store = new CosmosBalanceStore(container.Object, new FixedClock());
        var invalidHistory = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 20m, Terms, "\"balance\"", default);
        var stale = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 20m, Terms, "\"old\"", default);
        container.Setup(c => c.ReadItemAsync<ProfileDocument>(ProfileId, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(Profile(deleting: true), "\"profile\""));
        var deleting = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 20m, Terms, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyWriteStatus.InvalidHistory, invalidHistory.Status);
        Assert.Equal(HistoricalJourneyWriteStatus.Conflict, stale.Status);
        Assert.Equal(HistoricalJourneyWriteStatus.Missing, deleting.Status);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Theory]
    [InlineData(-100L, -100L, HistoricalJourneyWriteStatus.InvalidHistory)]
    [InlineData(FinancialAmounts.MaxCents, FinancialAmounts.MaxCents, HistoricalJourneyWriteStatus.LimitExceeded)]
    public async Task RejectsNegativeOrUnrepresentableHistoricalBalances(long currentCash, long existingMovement,
        HistoricalJourneyWriteStatus expected)
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD", CashCents = currentCash };
        var container = SetupContainer(balance);
        SetupHistory(container, new LedgerDocument
        {
            Id = "legacy", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Operation = "deposit",
            AmountCents = existingMovement, CashAfterCents = currentCash, CreatedAt = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });

        var result = await new CosmosBalanceStore(container.Object, new FixedClock()).RecordHistoricalJourneyAsync(
            "owner", BalanceId, RequestId, "Chores", null, GigStartDate, new DateOnly(2025, 1, 1), 0.01m, Terms, "\"balance\"", default);

        Assert.Equal(expected, result.Status);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task RejectsFutureDateAndInvalidAmountsWithoutReadingOrWriting()
    {
        var container = new Mock<Container>(MockBehavior.Strict);
        var store = new CosmosBalanceStore(container.Object, new FixedClock());
        var future = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, new DateOnly(2026, 1, 2), 20m, Terms, "\"balance\"", default);
        var zero = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            GigStartDate, EffectiveDate, 0m, Terms, "\"balance\"", default);
        var reversedDates = await store.RecordHistoricalJourneyAsync("owner", BalanceId, RequestId, "Chores", null,
            EffectiveDate.AddDays(1), EffectiveDate, 20m, Terms, "\"balance\"", default);
        Assert.Equal(HistoricalJourneyWriteStatus.ValidationFailed, future.Status);
        Assert.Equal(HistoricalJourneyWriteStatus.ValidationFailed, zero.Status);
        Assert.Equal(HistoricalJourneyWriteStatus.ValidationFailed, reversedDates.Status);
    }

    [Fact]
    public async Task JourneyGigCannotBeChangedSeparately()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD" };
        var container = SetupContainer(balance);
        const string gigId = "22222222222222222222222222222222";
        container.Setup(c => c.ReadItemAsync<Receipt>("gig-request-" + RequestId.ToString("N"),
            new PartitionKey("owner"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        container.Setup(c => c.ReadItemAsync<GigDocument>(gigId, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(new GigDocument
            {
                Id = gigId, OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Name = "Chores",
                StartDate = EffectiveDate, PayoutCents = 2000, State = "completed", JourneyId = "journey"
            }, "\"gig\""));

        var result = await new CosmosBalanceStore(container.Object, new FixedClock()).UpdateGigAsync(
            "owner", BalanceId, gigId, RequestId, "Chores", null, EffectiveDate, 20m, GigState.Cancelled, "\"gig\"", default);

        Assert.Equal(GigWriteStatus.Conflict, result.Status);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task CannotRecordJourneyForAnotherOwnersBalance()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD" };
        var container = SetupContainer(balance);
        container.Setup(c => c.ReadItemAsync<Receipt>("historical-journey-request-" + RequestId.ToString("N"),
            new PartitionKey("other"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        container.Setup(c => c.ReadItemAsync<BalanceDocument>(BalanceId, new PartitionKey("other"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));

        var result = await new CosmosBalanceStore(container.Object, new FixedClock()).RecordHistoricalJourneyAsync(
            "other", BalanceId, RequestId, "Chores", null, GigStartDate, EffectiveDate, 20m, Terms, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyWriteStatus.Missing, result.Status);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task MissingJourneyCannotBeRecreatedByReplayingItsReceipt()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD" };
        var container = SetupContainer(balance);
        var gig = new Gig("gig", BalanceId, "Chores", null, GigStartDate, 20m, GigState.Completed, 20m, null, "snapshot", EffectiveDate);
        var investment = new Investment("investment", BalanceId, "fixed-rate", InvestmentState.Active, 20m,
            EffectiveDate, null, null, Terms, "snapshot", "historical", Now);
        var receipt = new Receipt
        {
            Id = "historical-journey-request-" + RequestId.ToString("N"), OwnerId = "owner",
            ProfileId = ProfileId, BalanceId = BalanceId, ResourceId = "journey", ResourceType = "historical-journey",
            Fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
                { balanceId = BalanceId, name = "Chores", description = (string?)null, gigStartDate = GigStartDate, effectiveDate = EffectiveDate, payoutCents = 2000L, terms = Terms })),
            Outcome = System.Text.Json.JsonSerializer.Serialize(new HistoricalJourney("journey", EffectiveDate, gig, investment))
        };
        container.Setup(c => c.ReadItemAsync<Receipt>(receipt.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(receipt, "\"receipt\""));
        container.Setup(c => c.ReadItemAsync<JourneyDocument>("journey", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));

        var result = await new CosmosBalanceStore(container.Object, new FixedClock()).RecordHistoricalJourneyAsync(
            "owner", BalanceId, RequestId, "Chores", null, GigStartDate, EffectiveDate, 20m, Terms, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyWriteStatus.Missing, result.Status);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task RetryFindsReceiptCommittedBeforeStaleVersionCheck()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD" };
        var container = SetupContainer(balance);
        var gig = new GigDocument
        {
            Id = "gig", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Name = "Chores",
            StartDate = GigStartDate, PayoutCents = 2000, State = "completed", CompletionAmountCents = 2000,
            CompletedOn = EffectiveDate, JourneyId = "journey"
        };
        var investment = new InvestmentDocument
        {
            Id = "investment", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId,
            InvestmentType = "fixed-rate", State = "active", Terms = Terms, PrincipalCents = 2000,
            FundedOn = EffectiveDate, Origin = "historical", RecordedAt = Now, JourneyId = "journey"
        };
        var snapshot = new HistoricalJourney("journey", EffectiveDate,
            new Gig(gig.Id, BalanceId, "Chores", null, GigStartDate, 20m, GigState.Completed, 20m, null, "snapshot", EffectiveDate),
            new Investment(investment.Id, BalanceId, "fixed-rate", InvestmentState.Active, 20m, EffectiveDate, null, null, Terms, "snapshot", "historical", Now));
        var receipt = new Receipt
        {
            Id = "historical-journey-request-" + RequestId.ToString("N"), OwnerId = "owner",
            ProfileId = ProfileId, BalanceId = BalanceId, ResourceId = "journey", ResourceType = "historical-journey",
            Fingerprint = AuthenticationService.Hash(System.Text.Json.JsonSerializer.Serialize(new
                { balanceId = BalanceId, name = "Chores", description = (string?)null, gigStartDate = GigStartDate, effectiveDate = EffectiveDate, payoutCents = 2000L, terms = Terms })),
            Outcome = System.Text.Json.JsonSerializer.Serialize(snapshot)
        };
        container.SetupSequence(c => c.ReadItemAsync<Receipt>(receipt.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0))
            .ReturnsAsync(Item(receipt, "\"receipt\""));
        container.Setup(c => c.ReadItemAsync<JourneyDocument>("journey", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(new JourneyDocument
            {
                Id = "journey", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId,
                GigId = gig.Id, InvestmentId = investment.Id, PayoutEntryId = "payout", FundingEntryId = "funding",
                EffectiveDate = EffectiveDate, RecordedAt = Now
            }, "\"journey\""));
        container.Setup(c => c.ReadItemAsync<GigDocument>(gig.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(gig, "\"gig\""));
        container.Setup(c => c.ReadItemAsync<InvestmentDocument>(investment.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(investment, "\"investment\""));

        var result = await new CosmosBalanceStore(container.Object, new FixedClock()).RecordHistoricalJourneyAsync(
            "owner", BalanceId, RequestId, "Chores", null, GigStartDate, EffectiveDate, 20m, Terms, "\"old\"", default);

        Assert.Equal(HistoricalJourneyWriteStatus.Replayed, result.Status);
        Assert.Equal("journey", result.Journey!.Id);
        container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task UndoDeletesWholeJourneyWithAuditAndReplaysWithoutWritingAgain()
    {
        var fixture = SetupUndo();
        var batch = new Mock<TransactionalBatch>();
        fixture.Container.Setup(c => c.CreateTransactionalBatch(new PartitionKey("owner"))).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(ProfileId, It.IsAny<ProfileDocument>(),
            It.Is<TransactionalBatchItemRequestOptions>(o => o.IfMatchEtag == "\"profile\""))).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(BalanceId, fixture.Balance,
            It.Is<TransactionalBatchItemRequestOptions>(o => o.IfMatchEtag == "\"balance\""))).Returns(batch.Object);
        foreach (var (id, etag) in new[] { ("journey", "\"journey\""), ("gig", "\"gig\""),
                     ("investment", "\"investment\""), ("payout", "\"payout\""), ("funding", "\"funding\"") })
            batch.Setup(b => b.DeleteItem(id, It.Is<TransactionalBatchItemRequestOptions>(o => o.IfMatchEtag == etag)))
                .Returns(batch.Object);
        JourneyAudit? audit = null;
        Receipt? receipt = null;
        batch.Setup(b => b.CreateItem(It.IsAny<JourneyAudit>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<JourneyAudit, TransactionalBatchItemRequestOptions>((item, _) => audit = item).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<Receipt>(), It.IsAny<TransactionalBatchItemRequestOptions>()))
            .Callback<Receipt, TransactionalBatchItemRequestOptions>((item, _) => receipt = item).Returns(batch.Object);
        var response = new Mock<TransactionalBatchResponse>();
        response.SetupGet(r => r.IsSuccessStatusCode).Returns(true);
        batch.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response.Object);

        var store = new CosmosBalanceStore(fixture.Container.Object, new FixedClock());
        var result = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyUndoStatus.Undone, result.Status);
        Assert.NotNull(audit);
        Assert.NotNull(receipt);
        Assert.Equal("journey", audit.Journey.Id);
        Assert.Equal("gig", audit.Gig.Id);
        Assert.Equal(Terms, audit.Investment.Terms);
        Assert.Equal(new long[] { 2000, -2000 }, new[] { audit.Payout.AmountCents, audit.Funding.AmountCents });
        Assert.Equal(0, fixture.Balance.CashCents);
        Assert.Equal(1, fixture.Balance.ReceiptCount);
        Assert.Equal(audit.Id, result.Undo!.AuditId);
        batch.Verify(b => b.DeleteItem(It.IsAny<string>(), It.IsAny<TransactionalBatchItemRequestOptions>()), Times.Exactly(5));

        fixture.Container.Setup(c => c.ReadItemAsync<Receipt>(receipt.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(receipt, "\"receipt\""));
        fixture.Container.Setup(c => c.ReadItemAsync<JourneyAudit>(audit.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(audit, "\"audit\""));
        var replay = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"old\"", default);
        var conflict = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "other-journey", RequestId, "\"old\"", default);
        Assert.Equal(HistoricalJourneyUndoStatus.Replayed, replay.Status);
        Assert.Equal(result.Undo, replay.Undo);
        Assert.Equal(HistoricalJourneyUndoStatus.Conflict, conflict.Status);

        fixture.Container.SetupSequence(c => c.ReadItemAsync<Receipt>(receipt.Id, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0))
            .ReturnsAsync(Item(receipt, "\"receipt\""));
        fixture.Container.Setup(c => c.ReadItemAsync<JourneyDocument>("journey", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        var raced = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        Assert.Equal(HistoricalJourneyUndoStatus.Replayed, raced.Status);
        Assert.Equal(result.Undo, raced.Undo);
        fixture.Container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Once);
    }

    [Fact]
    public async Task UndoRejectsDependentEntriesAndInvalidHistoryWithoutWriting()
    {
        var fixture = SetupUndo();
        var dependency = LegacyEntry("dependent", 100, sourceId: "investment");
        SetupHistory(fixture.Container, fixture.Payout, fixture.Funding, dependency);
        var store = new CosmosBalanceStore(fixture.Container.Object, new FixedClock());
        var dependent = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);

        SetupHistory(fixture.Container, fixture.Payout, fixture.Funding, LegacyEntry("withdrawal", -100));
        var negative = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        SetupHistory(fixture.Container, fixture.Payout, fixture.Funding, LegacyEntry("duplicate", 0), LegacyEntry("duplicate", 0));
        var duplicate = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        SetupHistory(fixture.Container, fixture.Payout, fixture.Funding, LegacyEntry("deposit", 100));
        var projectionMismatch = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);

        Assert.Equal(HistoricalJourneyUndoStatus.Conflict, dependent.Status);
        Assert.Equal(HistoricalJourneyUndoStatus.InvalidHistory, negative.Status);
        Assert.Equal(HistoricalJourneyUndoStatus.InvalidHistory, duplicate.Status);
        Assert.Equal(HistoricalJourneyUndoStatus.InvalidHistory, projectionMismatch.Status);
        fixture.Container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task UndoRejectsChangedLinksStaleVersionAndDeletingProfile()
    {
        var fixture = SetupUndo();
        var store = new CosmosBalanceStore(fixture.Container.Object, new FixedClock());
        var stale = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"old\"", default);
        fixture.Funding.SourceId = "other";
        var changed = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        fixture.Container.Setup(c => c.ReadItemAsync<ProfileDocument>(ProfileId, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(Profile(deleting: true), "\"profile\""));
        var deleting = await store.UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        Assert.Equal(HistoricalJourneyUndoStatus.Conflict, stale.Status);
        Assert.Equal(HistoricalJourneyUndoStatus.Conflict, changed.Status);
        Assert.Equal(HistoricalJourneyUndoStatus.Missing, deleting.Status);
        fixture.Container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    [Fact]
    public async Task UndoConditionalBatchRejectsConcurrentMutation()
    {
        var fixture = SetupUndo();
        var batch = new Mock<TransactionalBatch>();
        fixture.Container.Setup(c => c.CreateTransactionalBatch(new PartitionKey("owner"))).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(It.IsAny<string>(), It.IsAny<ProfileDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>())).Returns(batch.Object);
        batch.Setup(b => b.ReplaceItem(It.IsAny<string>(), It.IsAny<BalanceDocument>(), It.IsAny<TransactionalBatchItemRequestOptions>())).Returns(batch.Object);
        batch.Setup(b => b.DeleteItem(It.IsAny<string>(), It.IsAny<TransactionalBatchItemRequestOptions>())).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<JourneyAudit>(), It.IsAny<TransactionalBatchItemRequestOptions>())).Returns(batch.Object);
        batch.Setup(b => b.CreateItem(It.IsAny<Receipt>(), It.IsAny<TransactionalBatchItemRequestOptions>())).Returns(batch.Object);
        var response = new Mock<TransactionalBatchResponse>();
        response.SetupGet(r => r.StatusCode).Returns(HttpStatusCode.PreconditionFailed);
        batch.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(response.Object);

        var result = await new CosmosBalanceStore(fixture.Container.Object, new FixedClock())
            .UndoHistoricalJourneyAsync("owner", BalanceId, "journey", RequestId, "\"balance\"", default);
        Assert.Equal(HistoricalJourneyUndoStatus.Conflict, result.Status);
        batch.Verify(b => b.ExecuteAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UndoCannotAccessAnotherOwnersJourney()
    {
        var fixture = SetupUndo();
        fixture.Container.Setup(c => c.ReadItemAsync<Receipt>("historical-journey-undo-" + RequestId.ToString("N"),
            new PartitionKey("other"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        fixture.Container.Setup(c => c.ReadItemAsync<BalanceDocument>(BalanceId, new PartitionKey("other"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        var result = await new CosmosBalanceStore(fixture.Container.Object, new FixedClock())
            .UndoHistoricalJourneyAsync("other", BalanceId, "journey", RequestId, "\"balance\"", default);
        Assert.Equal(HistoricalJourneyUndoStatus.Missing, result.Status);
        fixture.Container.Verify(c => c.CreateTransactionalBatch(It.IsAny<PartitionKey>()), Times.Never);
    }

    private sealed record UndoFixture(Mock<Container> Container, BalanceDocument Balance, LedgerDocument Payout, LedgerDocument Funding);

    private static UndoFixture SetupUndo()
    {
        var balance = new BalanceDocument { Id = BalanceId, OwnerId = "owner", ProfileId = ProfileId, Currency = "USD" };
        var container = SetupContainer(balance);
        container.Setup(c => c.ReadItemAsync<Receipt>("historical-journey-undo-" + RequestId.ToString("N"),
            new PartitionKey("owner"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        var journey = new JourneyDocument
        {
            Id = "journey", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId,
            GigId = "gig", InvestmentId = "investment", PayoutEntryId = "payout", FundingEntryId = "funding",
            EffectiveDate = EffectiveDate, RecordedAt = Now
        };
        var gig = new GigDocument
        {
            Id = "gig", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Name = "Chores",
            StartDate = GigStartDate, PayoutCents = 2000, State = "completed", CompletionAmountCents = 2000,
            CompletedOn = EffectiveDate, JourneyId = "journey"
        };
        var investment = new InvestmentDocument
        {
            Id = "investment", OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Terms = Terms,
            State = "active", PrincipalCents = 2000, FundedOn = EffectiveDate, Origin = "historical",
            RecordedAt = Now, JourneyId = "journey"
        };
        LedgerDocument Entry(string id, string operation, string source, long amount, int sequence) => new()
        {
            Id = id, OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Operation = operation,
            SourceId = source, AmountCents = amount, CreatedAt = Now, EffectiveOn = EffectiveDate,
            TransactionId = "journey", Sequence = sequence
        };
        var payout = Entry("payout", "gig-payout", "gig", 2000, 0);
        var funding = Entry("funding", "investment-funding", "investment", -2000, 1);
        container.Setup(c => c.ReadItemAsync<JourneyDocument>("journey", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(journey, "\"journey\""));
        container.Setup(c => c.ReadItemAsync<GigDocument>("gig", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(gig, "\"gig\""));
        container.Setup(c => c.ReadItemAsync<InvestmentDocument>("investment", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(investment, "\"investment\""));
        container.Setup(c => c.ReadItemAsync<LedgerDocument>("payout", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(payout, "\"payout\""));
        container.Setup(c => c.ReadItemAsync<LedgerDocument>("funding", new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(funding, "\"funding\""));
        SetupHistory(container, payout, funding);
        return new UndoFixture(container, balance, payout, funding);
    }

    private static LedgerDocument LegacyEntry(string id, long amount, string? sourceId = null) => new()
    {
        Id = id, OwnerId = "owner", ProfileId = ProfileId, BalanceId = BalanceId, Operation = "deposit",
        AmountCents = amount, SourceId = sourceId, CreatedAt = Now.AddDays(-1)
    };

    private static Mock<Container> SetupContainer(BalanceDocument balance)
    {
        var container = new Mock<Container>();
        container.Setup(c => c.ReadItemAsync<Receipt>("historical-journey-request-" + RequestId.ToString("N"),
            new PartitionKey("owner"), It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CosmosException("Missing", HttpStatusCode.NotFound, 0, "test", 0));
        container.Setup(c => c.ReadItemAsync<BalanceDocument>(BalanceId, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(balance, "\"balance\""));
        container.Setup(c => c.ReadItemAsync<ProfileDocument>(ProfileId, new PartitionKey("owner"),
            It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(Item(Profile(), "\"profile\""));
        return container;
    }

    private static void SetupHistory(Mock<Container> container, params LedgerDocument[] entries)
    {
        var iterator = new Mock<FeedIterator<LedgerDocument>>();
        var feed = new Mock<FeedResponse<LedgerDocument>>();
        feed.Setup(f => f.GetEnumerator()).Returns(() => ((IEnumerable<LedgerDocument>)entries).GetEnumerator());
        iterator.SetupSequence(i => i.HasMoreResults).Returns(true).Returns(false);
        iterator.Setup(i => i.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(feed.Object);
        container.Setup(c => c.GetItemQueryIterator<LedgerDocument>(It.IsAny<QueryDefinition>(), null,
            It.IsAny<QueryRequestOptions>())).Returns(iterator.Object);
    }

    private static ProfileDocument Profile(bool deleting = false) => new()
    {
        Id = ProfileId, OwnerId = "owner", Kind = "managed-profile", DisplayName = "Test", BalanceId = BalanceId, Deleting = deleting,
        CreatedAt = Now, UpdatedAt = Now
    };

    private static ItemResponse<T> Item<T>(T value, string etag)
    {
        var response = new Mock<ItemResponse<T>>();
        response.SetupGet(r => r.Resource).Returns(value);
        response.SetupGet(r => r.ETag).Returns(etag);
        return response.Object;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
