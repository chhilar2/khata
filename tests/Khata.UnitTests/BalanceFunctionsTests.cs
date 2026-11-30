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
    private static readonly AuthSettings Settings = new("https://app.example", "client", "AzureCli", null,
        "https://cosmos.example", "database", "container");

    [Fact]
    public async Task ProfileBalanceIsOwnerScopedAndDoesNotClaimAnAvailableNetWorth()
    {
        var (functions, store) = Create();
        store.Setup(s => s.GetOrCreateForProfileAsync("user-one", ProfileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Balance(BalanceId, ProfileId, "USD", 10m, "\"v1\""));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await functions.GetProfileBalance(ManagedProfileFunctionsTests.Request(token: null), ProfileId, default)).StatusCode);
        var response = await functions.GetProfileBalance(ManagedProfileFunctionsTests.Request(), ProfileId, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.False(json.RootElement.GetProperty("netWorthAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("netWorth").ValueKind);
        Assert.Equal("10.00", json.RootElement.GetProperty("cash").GetString());
        Assert.True(json.RootElement.GetProperty("financialWritesEnabled").GetBoolean());
        store.Verify(s => s.GetOrCreateForProfileAsync("user-one", ProfileId, It.IsAny<CancellationToken>()), Times.Once);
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
        Assert.Equal("7.50", json.RootElement.GetProperty("cashAfter").GetString());
        store.Verify(s => s.AdjustCashAsync("user-one", BalanceId, Guid.Parse(requestId), "deposit", 2.50m, "\"v1\"", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FinancialWritesAreDisabledByDefault()
    {
        var (functions, store) = Create(enabled: false);
        store.Setup(s => s.GetAsync("user-one", BalanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Balance(BalanceId, ProfileId, "USD", 0m, "\"v1\""));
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
    public async Task HistoricalInvestmentRequiresAuthorizationAndValidTermsAndDate()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        const string body = """{"principal":"250.00","startDate":"2025-01-01","annualRatePercent":"4.00","compounding":"annually"}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await functions.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request(body, token: null), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await functions.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request(body, csrf: "bad"), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request(body.Replace("2025-01-01", "2026-01-02")), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request(body.Replace("250.00", "0")), BalanceId, default)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await functions.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request("""{"principal":"5","startDate":"2025-01-01"}"""), BalanceId, default)).StatusCode);
        var disabled = Create(enabled: false).Item1;
        Assert.Equal(HttpStatusCode.Forbidden, (await disabled.RecordHistoricalInvestment(
            ManagedProfileFunctionsTests.Request(body), BalanceId, default)).StatusCode);
        store.Verify(s => s.ReplayHistoricalInvestmentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<DateOnly>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HistoricalInvestmentReturnsOriginAndValuation()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        var terms = FixedRateInvestmentType.Serialize(4.00m, CompoundingModel.Annually);
        var requestId = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var investment = new Investment("22222222222222222222222222222222", BalanceId, "fixed-rate", InvestmentState.Active,
            250m, new DateOnly(2025, 1, 1), null, null, terms, "\"investment\"", "historical",
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        store.Setup(s => s.ReplayHistoricalInvestmentAsync("user-one", BalanceId, requestId, terms, 250m,
            new DateOnly(2025, 1, 1), "\"v1\"", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentWriteResult(InvestmentWriteStatus.Replayed, investment));
        var response = await functions.RecordHistoricalInvestment(ManagedProfileFunctionsTests.Request(
            """{"principal":"250.00","startDate":"2025-01-01","annualRatePercent":"4.00","compounding":"annually"}"""), BalanceId, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(response.Body);
        Assert.Equal("historical", json.RootElement.GetProperty("origin").GetString());
        Assert.Equal("2025-01-01", json.RootElement.GetProperty("fundedOn").GetString());
        Assert.Equal("260.00", json.RootElement.GetProperty("currentValue").GetString());
        Assert.Equal("10.00", json.RootElement.GetProperty("growth").GetString());
    }

    [Fact]
    public async Task HistoricalInvestmentRejectsNewStandaloneRequests()
    {
        var (functions, store) = Create(clock: new FixedTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        store.Setup(s => s.ReplayHistoricalInvestmentAsync("user-one", BalanceId, It.IsAny<Guid>(), It.IsAny<string>(),
                250m, new DateOnly(2025, 1, 1), "\"v1\"", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new InvestmentWriteResult(InvestmentWriteStatus.CreationDisabled));
        var response = await functions.RecordHistoricalInvestment(ManagedProfileFunctionsTests.Request(
            """{"principal":"250.00","startDate":"2025-01-01","annualRatePercent":"4.00","compounding":"annually"}"""), BalanceId, default);
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        store.Verify(s => s.ReplayHistoricalInvestmentAsync("user-one", BalanceId, It.IsAny<Guid>(), It.IsAny<string>(),
            250m, new DateOnly(2025, 1, 1), "\"v1\"", It.IsAny<CancellationToken>()), Times.Once);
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

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static (BalanceFunctions, Mock<IBalanceStore>) Create(bool enabled = true, TimeProvider? clock = null)
    {
        var authStore = new Mock<IAuthenticationStore>();
        authStore.Setup(s => s.GetSessionAsync(AuthenticationService.Hash(Token), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserSession(AuthenticationService.Hash(Token), "user-one", DateTimeOffset.UtcNow.AddMinutes(5)));
        var authentication = new AuthenticationService(authStore.Object, Mock.Of<IIdentityProvider>(),
            Mock.Of<IAccountStore>(), TimeProvider.System);
        var balances = new Mock<IBalanceStore>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(enabled
            ? new Dictionary<string, string?> { ["FinancialFeatures:Enabled"] = "true" }
            : new Dictionary<string, string?>()).Build();
        return (new BalanceFunctions(authentication, balances.Object, Settings, configuration, clock: clock), balances);
    }
}
