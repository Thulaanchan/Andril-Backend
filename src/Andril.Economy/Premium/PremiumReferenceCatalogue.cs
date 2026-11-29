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
    public static PremiumReferencePlan Find(string id) => Plans.SingleOrDefault(p => p.Id == id)
        ?? throw new ArgumentException("Unsupported Premium reference plan.", nameof(id));
}
