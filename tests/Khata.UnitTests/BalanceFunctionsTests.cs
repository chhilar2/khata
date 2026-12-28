using System.Net;
using System.Text.Json;
using Khata.Api;
using Khata.Application;
using Khata.Investments;
using Microsoft.Extensions.Configuration;
using Moq;

namespace Khata.UnitTests;

public class BalanceFunctionsTests
{
    private const string Token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ProfileId = "0123456789abcdef0123456789abcdef";
    private const string BalanceId = "11111111111111111111111111111111";
    private const string JourneyId = "22222222222222222222222222222222";
    private const string JourneyBody = """{"name":"Chores","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100.00","annualRatePercent":"10.00","compounding":"annually"}""";
    private static readonly AuthSettings Settings = new("https://app.example", "client", "AzureCli", null,
        "https://cosmos.example", "database", "container");

    [Fact]
    public async Task ProfileBalanceIsOwnerScopedAndIncludesEmptyInvestmentTotal()
    {
        var (functions, store) = Create();
        var balance = new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\"");
        store.Setup(s => s.GetForProfileAsync("user-one", ProfileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(balance);
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>())).ReturnsAsync(balance);
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([], null));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await functions.GetProfileBalance(ManagedProfileFunctionsTests.Request(token: null), ProfileId, default)).StatusCode);
        var response = await functions.GetProfileBalance(ManagedProfileFunctionsTests.Request(), ProfileId, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.True(json.RootElement.GetProperty("netWorthAvailable").GetBoolean());
        Assert.Equal("10.00", json.RootElement.GetProperty("netWorth").GetString());
        Assert.Equal("0.00", json.RootElement.GetProperty("investmentTotal").GetString());
        Assert.Equal("10.00", json.RootElement.GetProperty("cash").GetString());
        Assert.True(json.RootElement.GetProperty("financialWritesEnabled").GetBoolean());
        Assert.False(json.RootElement.GetProperty("historicalJourneyEnabled").GetBoolean());
        store.Verify(s => s.GetForProfileAsync("user-one", ProfileId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BalanceTotalsIncludeEveryPageAndIgnoreUnfundedAndClosedInvestments()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)));
        var balance = new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\"");
        var terms = FixedRateInvestmentType.Serialize(4m, CompoundingModel.Annually);
        var active = new Investment("active", BalanceId, "fixed-rate", InvestmentState.Active,
            250m, new DateOnly(2025, 1, 1), null, null, terms, "\"v1\"");
        var unfunded = active with { Id = "unfunded", State = InvestmentState.Unfunded, Principal = 0m, FundedOn = null };
        var closed = active with { Id = "closed", State = InvestmentState.Closed, ClosedOn = new DateOnly(2025, 6, 1), ClosingValue = 260m };
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>())).ReturnsAsync(balance);
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([unfunded, closed], "next"));
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, "next", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([active], null));

        var response = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.True(json.RootElement.GetProperty("investmentTotalAvailable").GetBoolean());
        Assert.Equal("260.00", json.RootElement.GetProperty("investmentTotal").GetString());
        Assert.Equal("270.00", json.RootElement.GetProperty("netWorth").GetString());
        Assert.Equal("2026-01-01", json.RootElement.GetProperty("valuationAsOf").GetString());
        store.Verify(s => s.ListInvestmentsAsync("user-one", BalanceId, "next", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("market-linked", """{"Reference":"ABC"}""")]
    [InlineData("fixed-rate", "{}")]
    public async Task BalanceTotalsAreUnavailableWhenAnInvestmentCannotBeValued(string type, string terms)
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var balance = new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\"");
        var investment = new Investment("investment", BalanceId, type, InvestmentState.Active,
            100m, new DateOnly(2025, 1, 1), null, null, terms, "\"v1\"");
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>())).ReturnsAsync(balance);
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([investment], null));

        var response = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.False(json.RootElement.GetProperty("investmentTotalAvailable").GetBoolean());
        Assert.False(json.RootElement.GetProperty("netWorthAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("investmentTotal").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("netWorth").ValueKind);
        Assert.False(string.IsNullOrEmpty(json.RootElement.GetProperty("valuationUnavailableReason").GetString()));
    }

    [Fact]
    public async Task BalanceTotalsAreUnavailableIfBalanceChangesDuringPagination()
    {
        var (functions, store) = Create();
        var balance = new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\"");
        store.SetupSequence(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(balance).ReturnsAsync(balance with { Cash = 5m, Version = "\"v2\"" });
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([], null));

        var response = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.False(json.RootElement.GetProperty("netWorthAvailable").GetBoolean());
        Assert.Equal("5.00", json.RootElement.GetProperty("cash").GetString());
        Assert.Equal("\"v2\"", json.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task BalanceTotalsAreUnavailableWhenPaginationRepeats()
    {
        var (functions, store) = Create();
        var balance = new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\"");
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>())).ReturnsAsync(balance);
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([], "next"));

        var response = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.False(json.RootElement.GetProperty("investmentTotalAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("investmentTotal").ValueKind);
        store.Verify(s => s.ListInvestmentsAsync("user-one", BalanceId, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task BalanceWithoutCurrencyDoesNotLoadInvestmentTotals()
    {
        var (functions, store) = Create();
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Balance(BalanceId, ProfileId, null, 0m, "\"v1\""));

        var response = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.False(json.RootElement.GetProperty("netWorthAvailable").GetBoolean());
        store.Verify(s => s.ListInvestmentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CurrencyUpdateRequiresOriginCsrfVersionAndUsd()
    {
        var (functions, store) = Create();
        const string body = """{"currency":"USD"}""";
        Assert.Equal(HttpStatusCode.Forbidden, (await functions.SetCurrency(
            ManagedProfileFunctionsTests.Request(body, csrf: "bad"), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.SetCurrency(
            ManagedProfileFunctionsTests.Request(body, version: "*"), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.SetCurrency(
            ManagedProfileFunctionsTests.Request("""{"currency":"EUR"}"""), BalanceId, default)).StatusCode);
        store.Setup(s => s.SetCurrencyAsync("user-one", BalanceId, "USD", "\"v1\"", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BalanceUpdateResult(BalanceUpdateStatus.Conflict));
        Assert.Equal(HttpStatusCode.Conflict, (await functions.SetCurrency(
            ManagedProfileFunctionsTests.Request(body), BalanceId, default)).StatusCode);
        store.Verify(s => s.SetCurrencyAsync("user-one", BalanceId, "USD", "\"v1\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CashAdjustmentIsIdempotentAndOwnerScoped()
    {
        var (functions, store) = Create();
        const string body = """{"operation":"deposit","amount":"2.50"}""";
        const string requestId = "01234567-89ab-cdef-0123-456789abcdef";
        var entry = new LedgerEntry("22222222222222222222222222222222", BalanceId, "deposit", 2.50m, 7.50m, DateTimeOffset.UtcNow);
        store.Setup(s => s.AdjustCashAsync("user-one", BalanceId, Guid.Parse(requestId), "deposit", 2.50m, "\"v1\"", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LedgerWriteResult(LedgerWriteStatus.Replayed, entry));

        var response = await functions.AdjustCash(ManagedProfileFunctionsTests.Request(body), BalanceId, default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"/api/balances/{BalanceId}/ledger/{entry.Id}", response.Headers.GetValues("Location").Single());
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.Equal("2.50", json.RootElement.GetProperty("amount").GetString());
        Assert.Equal("7.50", json.RootElement.GetProperty("cashAfterAtRecording").GetString());
        store.Verify(s => s.AdjustCashAsync("user-one", BalanceId, Guid.Parse(requestId), "deposit", 2.50m, "\"v1\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CashHistoryReturnsEffectiveDatesAndReconstructedCashForOwner()
    {
        var (functions, store) = Create();
        var entry = new CashHistoryEntry("33333333333333333333333333333333", BalanceId, "investment-funding", -100m, 0m,
            new DateOnly(2024, 1, 15), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), JourneyId, 1, true);
        store.Setup(s => s.ListLedgerAsync("user-one", BalanceId, "next", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LedgerPage([entry], "following"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await functions.ListLedger(
            ManagedProfileFunctionsTests.Request(token: null), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.ListLedger(
            ManagedProfileFunctionsTests.Request(query: "?continuationToken=a&continuationToken=b"), BalanceId, default)).StatusCode);
        var response = await functions.ListLedger(
            ManagedProfileFunctionsTests.Request(query: "?continuationToken=next"), BalanceId, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        var item = json.RootElement.GetProperty("items")[0];
        Assert.Equal("2024-01-15", item.GetProperty("effectiveOn").GetString());
        Assert.Equal("0.00", item.GetProperty("cashAfter").GetString());
        Assert.Equal("-100.00", item.GetProperty("amount").GetString());
        Assert.Equal(JourneyId, item.GetProperty("transactionId").GetString());
        Assert.True(item.GetProperty("historical").GetBoolean());
        Assert.Equal("following", json.RootElement.GetProperty("continuationToken").GetString());
        store.Verify(s => s.ListLedgerAsync("user-one", BalanceId, "next", It.IsAny<CancellationToken>()), Times.Once);
        store.Setup(s => s.GetLedgerEntryAsync("user-one", BalanceId, entry.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(entry);
        var detail = await functions.GetLedgerEntry(ManagedProfileFunctionsTests.Request(), BalanceId, entry.Id, default);
        detail.Body.Position = 0;
        using var detailJson = await JsonDocument.ParseAsync(detail.Body);
        Assert.Equal("2024-01-15", detailJson.RootElement.GetProperty("effectiveOn").GetString());
        Assert.Equal("0.00", detailJson.RootElement.GetProperty("cashAfter").GetString());
    }

    [Fact]
    public async Task CashHistoryReportsInvalidOrChangedPaginationExplicitly()
    {
        var (functions, store) = Create();
        store.SetupSequence(s => s.ListLedgerAsync("user-one", BalanceId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidBalanceContinuationException(new FormatException()))
            .ThrowsAsync(new CashHistoryChangedException())
            .ThrowsAsync(new InvalidCashHistoryException());
        var invalidToken = await functions.ListLedger(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        var changed = await functions.ListLedger(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        var invalidHistory = await functions.ListLedger(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        Assert.Equal(HttpStatusCode.BadRequest, invalidToken.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, invalidHistory.StatusCode);
        changed.Body.Position = invalidHistory.Body.Position = 0;
        using var changedJson = await JsonDocument.ParseAsync(changed.Body);
        using var invalidJson = await JsonDocument.ParseAsync(invalidHistory.Body);
        Assert.Equal("history-changed", changedJson.RootElement.GetProperty("code").GetString());
        Assert.Equal("history-invalid", invalidJson.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task FinancialWritesAreDisabledByDefault()
    {
        var (functions, store) = Create(enabled: false);
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Balance(BalanceId, ProfileId, "USD", 0m, "\"v1\""));
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([], null));
        var balance = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        balance.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(balance.Body);
        Assert.False(json.RootElement.GetProperty("financialWritesEnabled").GetBoolean());
        var response = await functions.AdjustCash(ManagedProfileFunctionsTests.Request("""{"operation":"deposit","amount":"1.00"}"""), BalanceId, default);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        store.Verify(s => s.AdjustCashAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task InvestmentReadsReturnDatedValuesWithoutChangingOwnerScope()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)));
        var investment = new Investment("investment", BalanceId, "fixed-rate", InvestmentState.Active,
            250m, new DateOnly(2025, 1, 1), null, null,
            FixedRateInvestmentType.Serialize(4m, CompoundingModel.Annually), "\"v1\"");
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([investment], "next"));
        store.Setup(s => s.GetInvestmentAsync("user-one", BalanceId, investment.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(investment);

        var list = await functions.ListInvestments(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        list.Body.Position = 0;
        using var listJson = await JsonDocument.ParseAsync(list.Body);
        var item = listJson.RootElement.GetProperty("items")[0];
        Assert.True(item.GetProperty("valuationAvailable").GetBoolean());
        Assert.Equal("260.00", item.GetProperty("currentValue").GetString());
        Assert.Equal("10.00", item.GetProperty("growth").GetString());
        Assert.Equal("2026-01-01", item.GetProperty("valuationAsOf").GetString());
        Assert.Equal("next", listJson.RootElement.GetProperty("continuationToken").GetString());

        var single = await functions.GetInvestment(ManagedProfileFunctionsTests.Request(), BalanceId, investment.Id, default);
        single.Body.Position = 0;
        using var singleJson = await JsonDocument.ParseAsync(single.Body);
        Assert.Equal("260.00", singleJson.RootElement.GetProperty("currentValue").GetString());
        store.Verify(s => s.GetInvestmentAsync("user-one", BalanceId, investment.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task InvestmentReadsDoNotInventValuesForUnavailableCases()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var terms = FixedRateInvestmentType.Serialize(100m, CompoundingModel.Daily);
        var items = new[]
        {
            new Investment("unfunded", BalanceId, "fixed-rate", InvestmentState.Unfunded, 0m, null, null, null, terms, "\"v1\""),
            new Investment("market", BalanceId, "market-linked", InvestmentState.Active, 100m, new DateOnly(2025, 1, 1), null, null, """{"Reference":"ABC"}""", "\"v1\""),
            new Investment("overflow", BalanceId, "fixed-rate", InvestmentState.Active, 100m, new DateOnly(1900, 1, 1), null, null, terms, "\"v1\""),
            new Investment("future", BalanceId, "fixed-rate", InvestmentState.Active, 100m, new DateOnly(2027, 1, 1), null, null, terms, "\"v1\""),
            new Investment("closed", BalanceId, "fixed-rate", InvestmentState.Closed, 100m, new DateOnly(2025, 1, 1), new DateOnly(2025, 6, 1), 104m, terms, "\"v1\"")
        };
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage(items, null));
        var response = await functions.ListInvestments(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.False(item.GetProperty("valuationAvailable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("currentValue").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("growth").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("valuationAsOf").ValueKind);
            Assert.False(string.IsNullOrEmpty(item.GetProperty("valuationUnavailableReason").GetString()));
        }
        Assert.Equal("104.00", json.RootElement.GetProperty("items")[4].GetProperty("closingValue").GetString());
    }

    [Fact]
    public async Task HistoricalJourneyRequiresBothFeatureFlagsAndWriteAuthorization()
    {
        var (functions, store) = Create(historicalEnabled: true);
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Balance(BalanceId, ProfileId, "USD", 0m, "\"v1\""));
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([], null));
        var balance = await functions.GetBalance(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        balance.Body.Position = 0;
        using var balanceJson = await JsonDocument.ParseAsync(balance.Body);
        Assert.True(balanceJson.RootElement.GetProperty("historicalJourneyEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await functions.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody, token: null), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await functions.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody, origin: "https://other.example"), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await functions.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(csrf: "bad"), BalanceId, JourneyId, default)).StatusCode);
        var defaultDisabled = Create().Item1;
        var financialDisabled = Create(enabled: false, historicalEnabled: true).Item1;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await defaultDisabled.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await defaultDisabled.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await financialDisabled.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await financialDisabled.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default)).StatusCode);
        store.Verify(s => s.RecordHistoricalJourneyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<decimal>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(s => s.UndoHistoricalJourneyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100","annualRatePercent":"10","compounding":"annually","payout":"500"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100","compounding":"annually"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-03","effectiveDate":"2024-01-02","payout":"100","annualRatePercent":"10","compounding":"annually"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2026-01-02","payout":"100","annualRatePercent":"10","compounding":"annually"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"0","annualRatePercent":"10","compounding":"annually"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100","annualRatePercent":"101","compounding":"annually"}""")]
    [InlineData("""{"name":"A","description":5,"gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100","annualRatePercent":"10","compounding":"annually"}""")]
    [InlineData("""{"name":"A","gigStartDate":"2024-01-01","effectiveDate":"2024-01-02","payout":"100","annualRatePercent":"10","compounding":"annually","extra":true}""")]
    public async Task HistoricalJourneyRejectsInvalidInput(string body)
    {
        var (functions, store) = Create(historicalEnabled: true, clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var response = await functions.RecordHistoricalJourney(ManagedProfileFunctionsTests.Request(body), BalanceId, default);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        store.Verify(s => s.RecordHistoricalJourneyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<decimal>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HistoricalJourneyValidatesIdsAndMutationHeaders()
    {
        var (functions, _) = Create(historicalEnabled: true);
        Assert.Equal(HttpStatusCode.NotFound, (await functions.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody), "invalid", default)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await functions.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(), BalanceId, "invalid", default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody, requestId: "invalid"), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(version: "*"), BalanceId, JourneyId, default)).StatusCode);
    }

    [Fact]
    public async Task HistoricalJourneyRecordsExactDetailsAndReturnsLinkedResourcesOnRetry()
    {
        var (functions, store) = Create(historicalEnabled: true, clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var requestId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var start = new DateOnly(2024, 1, 1);
        var effective = new DateOnly(2024, 1, 2);
        var terms = FixedRateInvestmentType.Serialize(10.00m, CompoundingModel.Annually);
        var gig = new Gig("gig", BalanceId, "Chores", null, start, 100m, GigState.Completed, 100m, null, "\"gig\"", effective, JourneyId);
        var investment = new Investment("investment", BalanceId, "fixed-rate", InvestmentState.Active,
            100m, effective, null, null, terms, "\"investment\"", "historical", null, JourneyId);
        var journey = new HistoricalJourney(JourneyId, effective, gig, investment);
        store.Setup(s => s.PrepareJourneyRecoveryAsync("user-one", BalanceId,
            It.IsAny<JourneyRecoveryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JourneyRecoveryResult(JourneyRecoveryStatus.Prepared));
        store.SetupSequence(s => s.ExecutePreparedJourneyCreationAsync("user-one", BalanceId, requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoricalJourneyWriteResult(HistoricalJourneyWriteStatus.Created, journey))
            .ReturnsAsync(new HistoricalJourneyWriteResult(HistoricalJourneyWriteStatus.Replayed, journey));
        var created = await functions.RecordHistoricalJourney(ManagedProfileFunctionsTests.Request(JourneyBody), BalanceId, default);
        var replay = await functions.RecordHistoricalJourney(ManagedProfileFunctionsTests.Request(JourneyBody), BalanceId, default);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        created.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(created.Body);
        Assert.Equal(JourneyId, json.RootElement.GetProperty("id").GetString());
        Assert.Equal("2024-01-02", json.RootElement.GetProperty("effectiveDate").GetString());
        Assert.Equal("100.00", json.RootElement.GetProperty("gig").GetProperty("payout").GetString());
        Assert.Equal("100.00", json.RootElement.GetProperty("investment").GetProperty("principal").GetString());
        Assert.Equal("10.00", json.RootElement.GetProperty("investment").GetProperty("terms").GetProperty("annualRatePercent").GetString());
        Assert.Equal(JourneyId, json.RootElement.GetProperty("gig").GetProperty("journeyId").GetString());
        Assert.Equal(JourneyId, json.RootElement.GetProperty("investment").GetProperty("journeyId").GetString());
        replay.Body.Position = 0;
        using var replayJson = await JsonDocument.ParseAsync(replay.Body);
        Assert.True(replayJson.RootElement.GetProperty("replayed").GetBoolean());
    }

    [Fact]
    public async Task UndoReturnsOwnerScopedReplayAndConflicts()
    {
        var (functions, store) = Create(historicalEnabled: true);
        var requestId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var undone = new HistoricalJourneyUndo(JourneyId, "audit", DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        store.Setup(s => s.PrepareJourneyRecoveryAsync("user-one", BalanceId,
            It.IsAny<JourneyRecoveryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JourneyRecoveryResult(JourneyRecoveryStatus.Prepared));
        store.SetupSequence(s => s.ExecutePreparedJourneyUndoAsync("user-one", BalanceId, requestId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoricalJourneyUndoResult(HistoricalJourneyUndoStatus.Undone, undone))
            .ReturnsAsync(new HistoricalJourneyUndoResult(HistoricalJourneyUndoStatus.Replayed, undone))
            .ReturnsAsync(new HistoricalJourneyUndoResult(HistoricalJourneyUndoStatus.Conflict));
        var first = await functions.UndoHistoricalJourney(ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default);
        var replay = await functions.UndoHistoricalJourney(ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default);
        var conflict = await functions.UndoHistoricalJourney(ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        replay.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(replay.Body);
        Assert.Equal(JourneyId, json.RootElement.GetProperty("journeyId").GetString());
        Assert.True(json.RootElement.GetProperty("replayed").GetBoolean());
        store.Verify(s => s.ExecutePreparedJourneyUndoAsync("user-one", BalanceId, requestId, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Theory]
    [InlineData(HistoricalJourneyWriteStatus.Missing, HttpStatusCode.NotFound)]
    [InlineData(HistoricalJourneyWriteStatus.Conflict, HttpStatusCode.Conflict)]
    [InlineData(HistoricalJourneyWriteStatus.InvalidHistory, HttpStatusCode.Conflict)]
    [InlineData(HistoricalJourneyWriteStatus.ReceiptLimitReached, HttpStatusCode.Conflict)]
    [InlineData(HistoricalJourneyWriteStatus.ValidationFailed, HttpStatusCode.BadRequest)]
    [InlineData(HistoricalJourneyWriteStatus.LimitExceeded, HttpStatusCode.BadRequest)]
    public async Task HistoricalJourneyReportsStoreFailures(HistoricalJourneyWriteStatus status, HttpStatusCode expected)
    {
        var (functions, store) = Create(historicalEnabled: true, clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        store.Setup(s => s.PrepareJourneyRecoveryAsync("user-one", BalanceId,
            It.IsAny<JourneyRecoveryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JourneyRecoveryResult(JourneyRecoveryStatus.Prepared));
        store.Setup(s => s.ExecutePreparedJourneyCreationAsync("user-one", BalanceId, It.IsAny<Guid>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new HistoricalJourneyWriteResult(status));
        Assert.Equal(expected, (await functions.RecordHistoricalJourney(
            ManagedProfileFunctionsTests.Request(JourneyBody), BalanceId, default)).StatusCode);
    }

    [Theory]
    [InlineData(HistoricalJourneyUndoStatus.Missing, HttpStatusCode.NotFound)]
    [InlineData(HistoricalJourneyUndoStatus.Conflict, HttpStatusCode.Conflict)]
    [InlineData(HistoricalJourneyUndoStatus.InvalidHistory, HttpStatusCode.Conflict)]
    [InlineData(HistoricalJourneyUndoStatus.ReceiptLimitReached, HttpStatusCode.Conflict)]
    public async Task UndoReportsStoreFailures(HistoricalJourneyUndoStatus status, HttpStatusCode expected)
    {
        var (functions, store) = Create(historicalEnabled: true);
        store.Setup(s => s.PrepareJourneyRecoveryAsync("user-one", BalanceId,
            It.IsAny<JourneyRecoveryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JourneyRecoveryResult(JourneyRecoveryStatus.Prepared));
        store.Setup(s => s.ExecutePreparedJourneyUndoAsync("user-one", BalanceId, It.IsAny<Guid>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new HistoricalJourneyUndoResult(status));
        Assert.Equal(expected, (await functions.UndoHistoricalJourney(
            ManagedProfileFunctionsTests.Request(), BalanceId, JourneyId, default)).StatusCode);
    }

    [Fact]
    public async Task LinkedInvestmentAndGigReadsExposeJourneyForLaterRemoval()
    {
        var (functions, store) = Create();
        var gig = new Gig("gig", BalanceId, "Chores", null, new DateOnly(2024, 1, 1), 100m,
            GigState.Completed, 100m, null, "\"gig\"", new DateOnly(2024, 1, 2), JourneyId);
        var investment = new Investment("investment", BalanceId, "fixed-rate", InvestmentState.Active, 100m,
            new DateOnly(2024, 1, 2), null, null, FixedRateInvestmentType.Serialize(10m, CompoundingModel.Annually),
            "\"investment\"", "historical", null, JourneyId);
        store.Setup(s => s.ListGigsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GigPage([gig], null));
        store.Setup(s => s.ListInvestmentsAsync("user-one", BalanceId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentPage([investment], null));
        var gigResponse = await functions.ListGigs(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        var investmentResponse = await functions.ListInvestments(ManagedProfileFunctionsTests.Request(), BalanceId, default);
        gigResponse.Body.Position = investmentResponse.Body.Position = 0;
        using var gigJson = await JsonDocument.ParseAsync(gigResponse.Body);
        using var investmentJson = await JsonDocument.ParseAsync(investmentResponse.Body);
        Assert.Equal(JourneyId, gigJson.RootElement.GetProperty("items")[0].GetProperty("journeyId").GetString());
        Assert.Equal(JourneyId, investmentJson.RootElement.GetProperty("items")[0].GetProperty("journeyId").GetString());
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static (BalanceFunctions, Mock<IBalanceStore>) Create(bool enabled = true, TimeProvider? clock = null, bool historicalEnabled = false)
    {
        var authStore = new Mock<IAuthenticationStore>();
        authStore.Setup(s => s.GetSessionAsync(AuthenticationService.Hash(Token), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserSession(AuthenticationService.Hash(Token), "user-one", DateTimeOffset.UtcNow.AddMinutes(5)));
        var authentication = new AuthenticationService(authStore.Object, Mock.Of<IIdentityProvider>(),
            Mock.Of<IAccountStore>(), TimeProvider.System);
        var balances = new Mock<IBalanceStore>();
        var options = new Dictionary<string, string?>();
        if (enabled) options["FinancialFeatures:Enabled"] = "true";
        if (historicalEnabled) options["HistoricalJourney:Enabled"] = "true";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(options).Build();
        return (new BalanceFunctions(authentication, balances.Object, Settings, configuration, clock: clock), balances);
    }
}
