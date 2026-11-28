using System.Text.Json;
using Khata.Application;
using Khata.Investments;

namespace Khata.UnitTests;

public class InvestmentTypeTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
    private static readonly InvestmentTypeRegistry Registry = InvestmentTypeRegistry.Default;

    [Fact]
    public void FixedRateNormalizesRequestAndValuesGrowth()
    {
        var type = Registry.Find("FIXED")!;
        var terms = type.NormalizeRequest(Json("""{"annualRatePercent":"10","compounding":"annual"}"""))!;

        Assert.Equal("fixed-rate", type.Id);
        Assert.Equal(110m, type.Value(terms, 100m, new DateOnly(2024, 1, 1), new DateOnly(2025, 1, 1)).Amount);
        Assert.Equal("10.00", type.Describe(terms)["annualRatePercent"]);
        Assert.Equal("annually", type.Describe(terms)["compounding"]);
    }

    [Theory]
    [InlineData("""{"annualRatePercent":101}""")]
    [InlineData("""{"annualRatePercent":1.001}""")]
    [InlineData("""{"annualRatePercent":"x"}""")]
    [InlineData("""{"compounding":"weekly"}""")]
    public void FixedRateRejectsInvalidRequests(string request) =>
        Assert.Null(Registry.Find("fixed-rate")!.NormalizeRequest(Json(request)));

    [Fact]
    public void MarketLinkedStoresReferenceAndHasNoValuationOrFunding()
    {
        var type = Registry.Find("market")!;
        var terms = type.NormalizeRequest(Json("""{"marketReference":" VTI "}"""))!;

        Assert.False(type.CanFund);
        Assert.False(type.Value(terms, 100m, new DateOnly(2024, 1, 1), new DateOnly(2025, 1, 1)).IsAvailable);
        Assert.Equal("VTI", type.Describe(terms)["marketReference"]);
        Assert.Null(type.NormalizeRequest(Json("{}")));
    }

    [Fact]
    public void RegistryRejectsUnknownTypesAliasesAsStoredIdsAndInvalidTerms()
    {
        var terms = FixedRateInvestmentType.Serialize(5m, CompoundingModel.Daily);

        Assert.Null(Registry.Find("bond"));
        Assert.NotNull(Registry.FindValid("fixed-rate", terms));
        Assert.Null(Registry.FindValid("fixed", terms));
        Assert.Null(Registry.FindValid("fixed-rate", "{}"));
        Assert.Null(Registry.FindValid("fixed-rate", new string('x', InvestmentTypeRegistry.MaxTermsLength + 1)));
        Assert.Throws<ArgumentException>(() => new InvestmentTypeRegistry([new FixedRateInvestmentType(), new FixedRateInvestmentType()]));
    }

    [Fact]
    public void TransferOutOfMarketLinkedInvestmentIsUnavailable()
    {
        var source = new InvestmentPosition("m", "market-linked", "{\"Reference\":\"VTI\"}", InvestmentState.Active,
            100m, new DateOnly(2024, 1, 1));

        Assert.Throws<InvalidOperationException>(() =>
            BalanceTransfer.Apply(0m, source, null, 100m, new DateOnly(2025, 1, 1)));
    }
}
