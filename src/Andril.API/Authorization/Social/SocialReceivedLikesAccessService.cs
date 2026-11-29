using System.Buffers.Binary;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Profiles;
using Andril.Shared.Authentication;
using Andril.Social.Interfaces;
using Andril.Social.Matching;
using Microsoft.AspNetCore.WebUtilities;

namespace Andril.API.Authorization.Social;

/// <summary>Owned Social transaction boundary for explicitly acknowledged disclosure.
/// No entitlement gate: eligible Free and Premium callers follow the same path.</summary>
public sealed class SocialReceivedLikesAccessService(IPrivateProfileService profiles,
    ISocialReceivedLikesRepository repository, ICurrentUser user)
{
    private const byte CursorKind = 3;
    private const int CursorSize = 25;

    public Task<SocialInterestDisclosureAcknowledgement> AcknowledgeAsync(string version, bool acknowledged,
        CancellationToken token = default)
    {
        var subject = Subject(token);
        if (!acknowledged || version != SocialReceivedLikesPolicy.Version)
            throw new ArgumentException("Explicit acknowledgement of the current policy is required.");
        return profiles.WithAuthorizedProfileAsync("social", async profile =>
        {
            ValidateProfile(profile);
            var evidence = await repository.AcknowledgeAsync(profile.ProfileId, version, acknowledged, token);
            Current(subject, token);
            if (evidence is null || evidence.Id == Guid.Empty || evidence.Revision == Guid.Empty
                || evidence.PolicyVersion != version || !ValidTime(evidence.AcknowledgedAtUtc))
                throw new AccountStoreUnavailableException();
            return evidence;
        }, token);
    }

    public Task<SocialRelationshipOperationResult> RecordPositiveAsync(Guid targetProfileId, Guid acknowledgementId,
        string version, CancellationToken token = default)
    {
        var subject = Subject(token);
        if (targetProfileId == Guid.Empty || acknowledgementId == Guid.Empty || version != SocialReceivedLikesPolicy.Version)
            throw new ArgumentException("A target and current acknowledgement are required.");
        return profiles.WithAuthorizedProfileAsync("social", async profile =>
        {
            ValidateProfile(profile);
            var pair = new SocialProfilePairKey(profile.ProfileId, targetProfileId);
            var result = await repository.RecordDisclosablePositiveInterestAsync(pair, profile.ProfileId, acknowledgementId, version, token);
            Current(subject, token);
            if (result is null || result.MatchCreated && result.Match is null
                || result.Match is { } match && !pair.Equals(match.PairKey))
                throw new AccountStoreUnavailableException();
            if (!result.Success) return SocialRelationshipOperationResult.Failed();
            if (result.Match is { } active)
                return result.MatchCreated ? SocialRelationshipOperationResult.MatchEstablished(active.MatchId)
                    : SocialRelationshipOperationResult.ExistingMatch(active.MatchId);
            if (result.ResultingState != SocialRelationshipState.PendingUnilateral)
                throw new AccountStoreUnavailableException();
            return SocialRelationshipOperationResult.InterestRecorded(SocialRelationshipState.PendingUnilateral);
        }, token);
    }

    public Task<SocialReceivedLikesPage> ListAsync(int pageSize, string? cursor, CancellationToken token = default)
    {
        var subject = Subject(token);
        if (pageSize is < 1 or > ISocialRelationshipListRepository.MaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        var before = cursor is null ? (SocialRelationshipListAnchor?)null : Decode(cursor);
        return profiles.WithAuthorizedProfileAsync("social", async profile =>
        {
            ValidateProfile(profile);
            var rows = await repository.ListReceivedLikesAsync(profile.ProfileId, before, pageSize, token);
            Current(subject, token);
            if (rows is null || rows.Count > pageSize + 1 || rows.Select(r => r.PeerProfileId).Distinct().Count() != rows.Count
                || rows.Any(r => r.PeerProfileId == Guid.Empty || r.PeerProfileId == profile.ProfileId || r.MatchId is not null
                    || !ValidTime(r.RecordedAtUtc) || string.IsNullOrWhiteSpace(r.DisplayName)))
                throw new AccountStoreUnavailableException();
            var items = rows.Take(pageSize).ToArray();
            return new SocialReceivedLikesPage(items, rows.Count > pageSize ? Encode(items[^1]) : null);
        }, token);
    }

    private Guid Subject(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return user.IsAuthenticated && user.UserId is Guid id && id != Guid.Empty
            ? id : throw new ProfileAccessDeniedException();
    }
    private void Current(Guid expected, CancellationToken token)
    {
        if (Subject(token) != expected) throw new ProfileAccessDeniedException();
    }
    private static void ValidateProfile(PrivateProfileDto profile)
    {
        if (profile is null || profile.ProfileId == Guid.Empty || profile.Module != "social")
            throw new ProfileAccessDeniedException();
    }
    private static bool ValidTime(DateTime value) => value.Kind == DateTimeKind.Utc
        && value.Ticks > DateTime.MinValue.Ticks && value.Ticks < DateTime.MaxValue.Ticks;

    private static SocialRelationshipListAnchor Decode(string cursor)
    {
        if (cursor.Length != 34) throw new ArgumentException("Invalid Received Likes cursor.");
        byte[] bytes;
        try { bytes = WebEncoders.Base64UrlDecode(cursor); }
        catch (FormatException) { throw new ArgumentException("Invalid Received Likes cursor."); }
        if (bytes.Length != CursorSize || bytes[0] != CursorKind || WebEncoders.Base64UrlEncode(bytes) != cursor)
            throw new ArgumentException("Invalid Received Likes cursor.");
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1, 8));
        var peer = new Guid(bytes.AsSpan(9));
        if (ticks <= 0 || ticks >= DateTime.MaxValue.Ticks || peer == Guid.Empty)
            throw new ArgumentException("Invalid Received Likes cursor.");
        return new(new DateTime(ticks, DateTimeKind.Utc), peer);
    }
    private static string Encode(SocialRelationshipListEntry entry)
    {
        var bytes = new byte[CursorSize]; bytes[0] = CursorKind;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(1, 8), entry.RecordedAtUtc.Ticks);
        entry.PeerProfileId.TryWriteBytes(bytes.AsSpan(9));
        return WebEncoders.Base64UrlEncode(bytes);
    }
}

public sealed record SocialReceivedLikesPage(IReadOnlyList<SocialRelationshipListEntry> Items, string? NextCursor);
