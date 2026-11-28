using System.Text.Json;

namespace Khata.Investments;

public readonly record struct InvestmentValuation(decimal? Amount)
{
    public static InvestmentValuation Unavailable => new(null);
    public bool IsAvailable => Amount.HasValue;
}

/// <summary>Kind-specific behavior of an investment. The application only handles opaque, normalized terms.</summary>
public interface IInvestmentType
{
    string Id { get; }
    IReadOnlyList<string> Aliases { get; }
    bool CanFund { get; }

    /// <summary>Validates a create request and returns normalized terms, or null if invalid.</summary>
    string? NormalizeRequest(JsonElement request);

    bool IsValid(string terms);

    InvestmentValuation Value(string terms, decimal principal, DateOnly fundedOn, DateOnly asOf);

    IReadOnlyDictionary<string, object?> Describe(string terms);
}

public sealed class InvestmentTypeRegistry
{
    public const int MaxTermsLength = 1024;

    private readonly Dictionary<string, IInvestmentType> types = new(StringComparer.OrdinalIgnoreCase);

    public InvestmentTypeRegistry(IEnumerable<IInvestmentType> investmentTypes)
    {
        foreach (var type in investmentTypes)
            foreach (var name in type.Aliases.Prepend(type.Id))
                if (!types.TryAdd(name, type))
                    throw new ArgumentException($"Duplicate investment type name '{name}'.");
    }

    public static InvestmentTypeRegistry Default { get; } =
        new([new FixedRateInvestmentType(), new MarketLinkedInvestmentType()]);

    public IInvestmentType? Find(string? name) =>
        name is not null && types.TryGetValue(name, out var type) ? type : null;

    /// <summary>Finds a type by its canonical ID and checks that stored terms are valid for it.</summary>
    public IInvestmentType? FindValid(string? id, string? terms) =>
        Find(id) is { } type && string.Equals(type.Id, id, StringComparison.Ordinal) &&
        terms is { Length: > 0 and <= MaxTermsLength } && type.IsValid(terms)
            ? type : null;
}
