using System.Globalization;
using System.Text.Json;

namespace Khata.Investments;

public sealed class FixedRateInvestmentType : IInvestmentType
{
    private sealed record Terms(decimal AnnualRatePercent, string Compounding);

    public string Id => "fixed-rate";
    public IReadOnlyList<string> Aliases { get; } = ["fixed"];
    public bool CanFund => true;

    public string? NormalizeRequest(JsonElement request)
    {
        decimal rate = 0;
        if (request.TryGetProperty("annualRatePercent", out var rateElement) &&
            !(rateElement.ValueKind == JsonValueKind.Number && rateElement.TryGetDecimal(out rate) ||
              rateElement.ValueKind == JsonValueKind.String &&
              decimal.TryParse(rateElement.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out rate)))
            return null;
        var model = CompoundingModel.Annually;
        if (request.TryGetProperty("compounding", out var compounding) &&
            (compounding.ValueKind != JsonValueKind.String || !TryParseModel(compounding.GetString(), out model)))
            return null;
        return IsValidRate(rate) ? Serialize(rate, model) : null;
    }

    public bool IsValid(string terms) => TryRead(terms, out _, out _);

    public InvestmentValuation Value(string terms, decimal principal, DateOnly fundedOn, DateOnly asOf) =>
        TryRead(terms, out var rate, out var model)
            ? new InvestmentValuation(InvestmentGrowth.Value(principal, rate, model, fundedOn, asOf))
            : throw new InvalidOperationException("The investment terms are invalid.");

    public IReadOnlyDictionary<string, object?> Describe(string terms) =>
        TryRead(terms, out var rate, out var model)
            ? new Dictionary<string, object?>
            {
                ["annualRatePercent"] = rate.ToString("0.00", CultureInfo.InvariantCulture),
                ["compounding"] = model.ToString().ToLowerInvariant()
            }
            : throw new InvalidOperationException("The investment terms are invalid.");

    public static string Serialize(decimal annualRatePercent, CompoundingModel model) =>
        JsonSerializer.Serialize(new Terms(annualRatePercent, model.ToString().ToLowerInvariant()));

    private static bool IsValidRate(decimal rate) =>
        rate is >= 0 and <= 100 && decimal.Round(rate, 2) == rate;

    private static bool TryRead(string terms, out decimal rate, out CompoundingModel model)
    {
        rate = 0;
        model = default;
        try
        {
            var value = JsonSerializer.Deserialize<Terms>(terms);
            if (value is null || !IsValidRate(value.AnnualRatePercent) ||
                !TryParseModel(value.Compounding, out model))
                return false;
            rate = value.AnnualRatePercent;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseModel(string? value, out CompoundingModel model)
    {
        var parsed = value?.ToLowerInvariant() switch
        {
            "daily" => CompoundingModel.Daily,
            "monthly" => CompoundingModel.Monthly,
            "quarterly" => CompoundingModel.Quarterly,
            "annual" or "annually" => CompoundingModel.Annually,
            "simple" => CompoundingModel.Simple,
            _ => (CompoundingModel?)null
        };
        model = parsed.GetValueOrDefault();
        return parsed.HasValue;
    }
}
