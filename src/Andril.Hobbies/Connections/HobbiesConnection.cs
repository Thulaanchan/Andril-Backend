namespace Andril.Hobbies.Connections;

public enum HobbiesConnectionStatus
{
    Pending = 1,
    Accepted = 2,
    Declined = 3,
    Cancelled = 4,
    Disconnected = 5
}

public enum HobbiesConnectionAction
{
    Accept = 1,
    Decline = 2,
    Cancel = 3,
    Disconnect = 4
}

/// <summary>
/// Mutual/request Hobbies user-to-user connection record scoped strictly by Hobbies profiles.
/// Strictly excludes Events and external module identities.
/// </summary>
public sealed class HobbiesConnection
{
    public Guid Id { get; private set; }
    public Guid RequesterProfileId { get; private set; }
    public Guid RecipientProfileId { get; private set; }
    public Guid PairLow { get; private set; }
    public Guid PairHigh { get; private set; }
    public HobbiesConnectionStatus Status { get; private set; }
    public long Revision { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private HobbiesConnection() { }

    public static HobbiesConnection Request(Guid requesterProfileId, Guid recipientProfileId, DateTimeOffset nowUtc)
    {
        if (requesterProfileId == Guid.Empty || recipientProfileId == Guid.Empty || requesterProfileId == recipientProfileId)
            throw new ArgumentException("Two distinct Hobbies profile IDs are required.");

        var (low, high) = OrderPair(requesterProfileId, recipientProfileId);
        return new HobbiesConnection
        {
            Id = Guid.NewGuid(),
            RequesterProfileId = requesterProfileId,
            RecipientProfileId = recipientProfileId,
            PairLow = low,
            PairHigh = high,
            Status = HobbiesConnectionStatus.Pending,
            Revision = 1,
            CreatedAtUtc = nowUtc.ToUniversalTime(),
            UpdatedAtUtc = nowUtc.ToUniversalTime()
        };
    }

    public static (Guid Low, Guid High) OrderPair(Guid first, Guid second) =>
        string.CompareOrdinal(first.ToString("N"), second.ToString("N")) < 0 ? (first, second) : (second, first);

    public void Apply(Guid actorProfileId, HobbiesConnectionAction action, long expectedRevision, DateTimeOffset nowUtc)
    {
        if (actorProfileId != RequesterProfileId && actorProfileId != RecipientProfileId)
            throw new UnauthorizedAccessException("Only connection participants may transition state.");
        if (Revision != expectedRevision)
            throw new InvalidOperationException("Hobbies connection revision conflict.");

        HobbiesConnectionStatus next = action switch
        {
            HobbiesConnectionAction.Accept when Status == HobbiesConnectionStatus.Pending && actorProfileId == RecipientProfileId =>
                HobbiesConnectionStatus.Accepted,
            HobbiesConnectionAction.Decline when Status == HobbiesConnectionStatus.Pending && actorProfileId == RecipientProfileId =>
                HobbiesConnectionStatus.Declined,
            HobbiesConnectionAction.Cancel when Status == HobbiesConnectionStatus.Pending && actorProfileId == RequesterProfileId =>
                HobbiesConnectionStatus.Cancelled,
            HobbiesConnectionAction.Disconnect when Status == HobbiesConnectionStatus.Accepted =>
                HobbiesConnectionStatus.Disconnected,
            _ => throw new ArgumentException("Invalid Hobbies connection transition.")
        };

        Status = next;
        Revision++;
        UpdatedAtUtc = nowUtc.ToUniversalTime();
    }

    public override string ToString() => "HobbiesConnection [private references omitted]";
}

public sealed record HobbiesDiscoveryCardDto(
    Guid ProfileId,
    string DisplayName,
    string? ActivityStyle,
    IReadOnlyList<string> Interests);

public sealed record HobbiesConnectionDto(
    Guid Id,
    Guid PeerProfileId,
    bool IsRequester,
    HobbiesConnectionStatus Status,
    long Revision,
    DateTimeOffset UpdatedAtUtc);

public sealed record HobbiesPeopleDiscoveryResult(
    Andril.Hobbies.Preferences.HobbiesCommunityOutcome Outcome,
    IReadOnlyList<HobbiesDiscoveryCardDto>? People = null);

public sealed record HobbiesConnectionResult(
    Andril.Hobbies.Preferences.HobbiesCommunityOutcome Outcome,
    HobbiesConnectionDto? Connection = null,
    IReadOnlyList<HobbiesConnectionDto>? Connections = null);

public interface IHobbiesDiscoveryAndConnectionRepository
{
    Task<HobbiesPeopleDiscoveryResult> DiscoverPeopleAsync(string? query, int limit = 25, CancellationToken cancellationToken = default);
    Task<HobbiesConnectionResult> RequestAsync(Guid targetProfileId, CancellationToken cancellationToken = default);
    Task<HobbiesConnectionResult> TransitionAsync(Guid connectionId, HobbiesConnectionAction action, long expectedRevision, CancellationToken cancellationToken = default);
    Task<HobbiesConnectionResult> ListAsync(CancellationToken cancellationToken = default);
}
