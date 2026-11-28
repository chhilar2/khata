using System.Text.Json;

namespace Khata.Investments;

/// <summary>Stores a market reference and the original amount; pricing is not available yet.</summary>
public sealed class MarketLinkedInvestmentType : IInvestmentType
{
    private const int MaxReferenceLength = 200;

    private sealed record Terms(string Reference);

    public string Id => "market-linked";
    public IReadOnlyList<string> Aliases { get; } = ["market"];
    public bool CanFund => false;

    public string? NormalizeRequest(JsonElement request)
    {
        if (!request.TryGetProperty("marketReference", out var element) || element.ValueKind != JsonValueKind.String)
            return null;
        var reference = element.GetString()?.Trim();
        return IsValidReference(reference) ? JsonSerializer.Serialize(new Terms(reference!)) : null;
    }

    public bool IsValid(string terms)
    {
        try
        {
            return IsValidReference(JsonSerializer.Deserialize<Terms>(terms)?.Reference);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public InvestmentValuation Value(string terms, decimal principal, DateOnly fundedOn, DateOnly asOf) =>
        InvestmentValuation.Unavailable;

    public IReadOnlyDictionary<string, object?> Describe(string terms) =>
        new Dictionary<string, object?> { ["marketReference"] = JsonSerializer.Deserialize<Terms>(terms)?.Reference };

    private static bool IsValidReference(string? reference) =>
        !string.IsNullOrWhiteSpace(reference) && reference.Length <= MaxReferenceLength &&
        !reference.Any(char.IsControl);
}
