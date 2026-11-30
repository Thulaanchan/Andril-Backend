namespace Andril.Economy.Premium;

// M2 reference prices, not verified production-provider offers or benefit grants.
public sealed record PremiumReferencePlan(string Id, string Coverage, int CalendarMonths, int UsdMinorUnits);

public static class PremiumReferenceCatalogue
{
    public static IReadOnlyList<PremiumReferencePlan> Plans { get; } = Array.AsReadOnly(new[]
    {
        new PremiumReferencePlan("learning-monthly", "learning", 1, 149),
        new PremiumReferencePlan("hobbies-monthly", "hobbies", 1, 149),
        new PremiumReferencePlan("social-monthly", "social", 1, 149),
        new PremiumReferencePlan("full-monthly", "full", 1, 299),
        new PremiumReferencePlan("full-quarterly", "full", 3, 799),
        new PremiumReferencePlan("full-half-yearly", "full", 6, 1499)
    });

    /// <summary>
    /// Normalizes internal SKUs (P01–P03) and legacy catalogue identifiers into canonical plan IDs.
    /// </summary>
    public static string NormalizeSku(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return id.Trim().ToUpperInvariant() switch
        {
            "ANDRIL-LEARNING-MONTHLY" => "learning-monthly",
            "ANDRIL-HOBBIES-MONTHLY" => "hobbies-monthly",
            "ANDRIL-SOCIAL-MONTHLY" => "social-monthly",
            "ANDRIL-FULL-1M" => "full-monthly",
            "ANDRIL-FULL-3M" => "full-quarterly",
            "ANDRIL-FULL-6M" => "full-half-yearly",
            _ => id.Trim().ToLowerInvariant()
        };
    }

    public static PremiumReferencePlan Find(string id)
    {
        var normalized = NormalizeSku(id);
        return Plans.SingleOrDefault(p => p.Id == normalized)
            ?? throw new ArgumentException("Unsupported Premium reference plan.", nameof(id));
    }
}

