namespace Andril.Hobbies.Preferences;

/// <summary>
/// Owner-private Hobbies preferences (interests, activity style, and people discovery opt-in).
/// Contains no Event state. Possession is never authorization evidence.
/// </summary>
public sealed class HobbiesPreferences
{
    public const int MaxInterests = 20;
    public const int MaxInterestLength = 64;
    public const int MaxActivityStyleLength = 100;

    public Guid OwnerProfileId { get; private set; }
    public string InterestsJson { get; private set; } = "[]";
    public string? ActivityStyle { get; private set; }
    public bool IsDiscoverableForConnections { get; private set; }
    public long Revision { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private HobbiesPreferences() { }

    public HobbiesPreferences(
        Guid ownerProfileId,
        IReadOnlyList<string> interests,
        string? activityStyle,
        bool isDiscoverableForConnections,
        DateTimeOffset updatedAtUtc)
    {
        if (ownerProfileId == Guid.Empty)
            throw new ArgumentException("Owner Hobbies profile ID is required.", nameof(ownerProfileId));
        OwnerProfileId = ownerProfileId;
        Update(interests, activityStyle, isDiscoverableForConnections, expectedRevision: 0, updatedAtUtc);
    }

    public IReadOnlyList<string> GetInterests() =>
        System.Text.Json.JsonSerializer.Deserialize<string[]>(InterestsJson) ?? [];

    public void Update(
        IReadOnlyList<string> interests,
        string? activityStyle,
        bool isDiscoverableForConnections,
        long expectedRevision,
        DateTimeOffset updatedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(interests);
        if (Revision != expectedRevision)
            throw new InvalidOperationException("Hobbies preferences revision conflict.");
        if (interests.Count > MaxInterests)
            throw new ArgumentException($"At most {MaxInterests} interests are permitted.", nameof(interests));

        var normalized = new List<string>(interests.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in interests)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Interests must not contain blank values.", nameof(interests));
            var trimmed = raw.Trim();
            if (trimmed.Length > MaxInterestLength || trimmed.Any(char.IsControl))
                throw new ArgumentException("Invalid interest value.", nameof(interests));
            if (seen.Add(trimmed))
                normalized.Add(trimmed);
        }

        string? cleanStyle = null;
        if (activityStyle is not null)
        {
            var s = activityStyle.Trim();
            if (s.Length > 0)
            {
                if (s.Length > MaxActivityStyleLength || s.Any(char.IsControl))
                    throw new ArgumentException("Invalid activity style.", nameof(activityStyle));
                cleanStyle = s;
            }
        }

        InterestsJson = System.Text.Json.JsonSerializer.Serialize(normalized);
        ActivityStyle = cleanStyle;
        IsDiscoverableForConnections = isDiscoverableForConnections;
        Revision++;
        UpdatedAtUtc = updatedAtUtc.ToUniversalTime();
    }

    public override string ToString() => "HobbiesPreferences [private fields omitted]";
}

public sealed record HobbiesPreferencesDto(
    IReadOnlyList<string> Interests,
    string? ActivityStyle,
    bool IsDiscoverableForConnections,
    long Revision,
    DateTimeOffset UpdatedAtUtc);

public enum HobbiesCommunityOutcome
{
    Available,
    Saved,
    Denied,
    Invalid,
    NotFound,
    Conflict,
    Unavailable
}

public sealed record HobbiesPreferencesResult(HobbiesCommunityOutcome Outcome, HobbiesPreferencesDto? Preferences = null);

public interface IHobbiesPreferencesRepository
{
    Task<HobbiesPreferencesResult> ReadAsync(CancellationToken cancellationToken = default);
    Task<HobbiesPreferencesResult> UpsertAsync(
        IReadOnlyList<string> interests,
        string? activityStyle,
        bool isDiscoverableForConnections,
        long? expectedRevision,
        CancellationToken cancellationToken = default);
}
