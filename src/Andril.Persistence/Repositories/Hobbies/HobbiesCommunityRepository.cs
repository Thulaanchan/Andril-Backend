using System.Data;
using System.Text.Json;
using Andril.Hobbies.Connections;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Preferences;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.Repositories.Hobbies;

/// <summary>
/// PostgreSQL FORCE RLS repository for Hobbies Preferences and People Discovery/Connections.
/// Strictly requires active C04 Hobbies actor identity and excludes Event state.
/// </summary>
public sealed class HobbiesCommunityRepository(
    IDbContextFactory<HobbiesCommunityDbContext> contexts,
    IGalleryActorContext actors,
    TimeProvider? clock = null)
    : IHobbiesPreferencesRepository, IHobbiesDiscoveryAndConnectionRepository
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<HobbiesPreferencesResult> ReadAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(commitTransaction: false, async (db, actorProfileId, ct) =>
        {
            var pref = await db.HobbyPreferences.AsNoTracking()
                .SingleOrDefaultAsync(x => x.OwnerProfileId == actorProfileId, ct);
            if (pref is null)
                return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Available,
                    new HobbiesPreferencesDto([], null, false, 0, DateTimeOffset.MinValue));

            return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Available, Project(pref));
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, dto) => new HobbiesPreferencesResult(o, dto?.Preferences), cancellationToken);

    public Task<HobbiesPreferencesResult> UpsertAsync(
        IReadOnlyList<string> interests,
        string? activityStyle,
        bool isDiscoverableForConnections,
        long? expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(interests);
        return ExecuteAsync(commitTransaction: true, async (db, actorProfileId, ct) =>
        {
            var now = _clock.GetUtcNow();
            var existing = await db.HobbyPreferences
                .SingleOrDefaultAsync(x => x.OwnerProfileId == actorProfileId, ct);

            if (existing is null)
            {
                if (expectedRevision is > 0)
                    return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Conflict);
                HobbiesPreferences created;
                try
                {
                    created = new HobbiesPreferences(actorProfileId, interests, activityStyle, isDiscoverableForConnections, now);
                }
                catch (ArgumentException)
                {
                    return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Invalid);
                }

                db.HobbyPreferences.Add(created);
                await db.SaveChangesAsync(ct);
                return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Saved, Project(created));
            }

            var expected = expectedRevision ?? existing.Revision;
            try
            {
                existing.Update(interests, activityStyle, isDiscoverableForConnections, expected, now);
            }
            catch (InvalidOperationException)
            {
                return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Conflict);
            }
            catch (ArgumentException)
            {
                return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Invalid);
            }

            await db.SaveChangesAsync(ct);
            return new HobbiesPreferencesResult(HobbiesCommunityOutcome.Saved, Project(existing));
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, dto) => new HobbiesPreferencesResult(o, dto?.Preferences), cancellationToken);
    }

    public Task<HobbiesPeopleDiscoveryResult> DiscoverPeopleAsync(
        string? query,
        int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 50 || (query is not null && query.Any(char.IsControl)))
            return Task.FromResult(new HobbiesPeopleDiscoveryResult(HobbiesCommunityOutcome.Invalid));

        return ExecuteAsync(commitTransaction: false, async (db, actorProfileId, ct) =>
        {
            var rows = await db.Database.SqlQuery<DiscoverySqlRow>($"""
                SELECT profile_id AS "ProfileId",
                       display_name AS "DisplayName",
                       activity_style AS "ActivityStyle",
                       interests_json::text AS "InterestsJson"
                FROM andril_hobbies.discover_hobby_people({actorProfileId}, {query}, {limit})
                """).ToListAsync(ct);

            var cards = rows.Select(r => new HobbiesDiscoveryCardDto(
                r.ProfileId,
                r.DisplayName,
                r.ActivityStyle,
                JsonSerializer.Deserialize<string[]>(r.InterestsJson) ?? [])).ToArray();
            return new HobbiesPeopleDiscoveryResult(HobbiesCommunityOutcome.Available, cards);
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, r) => new HobbiesPeopleDiscoveryResult(o, r?.People), cancellationToken);
    }

    public Task<HobbiesConnectionResult> RequestAsync(
        Guid targetProfileId,
        CancellationToken cancellationToken = default)
    {
        if (targetProfileId == Guid.Empty)
            return Task.FromResult(new HobbiesConnectionResult(HobbiesCommunityOutcome.Invalid));

        return ExecuteAsync(commitTransaction: true, async (db, actorProfileId, ct) =>
        {
            if (targetProfileId == actorProfileId)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Invalid);

            // Verify target is discoverable, active, C04-complete, and not blocked/restricted via SQL SECURITY DEFINER projection.
            var eligibleTarget = await db.Database.SqlQuery<Guid?>($"""
                SELECT profile_id AS "Value"
                FROM andril_hobbies.discover_hobby_people({actorProfileId}, {null}, 50)
                WHERE profile_id = {targetProfileId}
                """).SingleOrDefaultAsync(ct);
            if (eligibleTarget is null || eligibleTarget == Guid.Empty)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Denied);

            var (low, high) = HobbiesConnection.OrderPair(actorProfileId, targetProfileId);
            var existing = await db.HobbyConnections.AsNoTracking()
                .AnyAsync(x => x.PairLow == low && x.PairHigh == high
                    && (x.Status == HobbiesConnectionStatus.Pending || x.Status == HobbiesConnectionStatus.Accepted), ct);
            if (existing)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Conflict);

            var connection = HobbiesConnection.Request(actorProfileId, targetProfileId, _clock.GetUtcNow());
            db.HobbyConnections.Add(connection);
            await db.SaveChangesAsync(ct);
            return new HobbiesConnectionResult(HobbiesCommunityOutcome.Saved, Project(connection, actorProfileId));
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, r) => new HobbiesConnectionResult(o, r?.Connection, r?.Connections), cancellationToken);
    }

    public Task<HobbiesConnectionResult> TransitionAsync(
        Guid connectionId,
        HobbiesConnectionAction action,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        if (connectionId == Guid.Empty || !Enum.IsDefined(action) || expectedRevision < 1)
            return Task.FromResult(new HobbiesConnectionResult(HobbiesCommunityOutcome.Invalid));

        return ExecuteAsync(commitTransaction: true, async (db, actorProfileId, ct) =>
        {
            var row = await db.HobbyConnections.SingleOrDefaultAsync(x => x.Id == connectionId, ct);
            if (row is null)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.NotFound);
            if (row.Revision != expectedRevision)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Conflict);

            var peerProfileId = row.RequesterProfileId == actorProfileId ? row.RecipientProfileId : row.RequesterProfileId;
            var peerBlocked = await db.Database.SqlQuery<bool>($"""
                SELECT to_regprocedure('andril_groups.pair_is_blocked(uuid,uuid,text)') IS NOT NULL
                    AND andril_groups.pair_is_blocked({actorProfileId}, {peerProfileId}, 'hobbies') AS "Value"
                """).SingleAsync(ct);
            if (peerBlocked)
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Denied);

            try
            {
                row.Apply(actorProfileId, action, expectedRevision, _clock.GetUtcNow());
            }
            catch (UnauthorizedAccessException)
            {
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Denied);
            }
            catch (InvalidOperationException)
            {
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Conflict);
            }
            catch (ArgumentException)
            {
                return new HobbiesConnectionResult(HobbiesCommunityOutcome.Invalid);
            }

            await db.SaveChangesAsync(ct);
            return new HobbiesConnectionResult(HobbiesCommunityOutcome.Saved, Project(row, actorProfileId));
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, r) => new HobbiesConnectionResult(o, r?.Connection, r?.Connections), cancellationToken);
    }

    public Task<HobbiesConnectionResult> ListAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(commitTransaction: false, async (db, actorProfileId, ct) =>
        {
            var rows = await db.HobbyConnections.AsNoTracking()
                .OrderByDescending(x => x.UpdatedAtUtc)
                .ThenBy(x => x.Id)
                .Take(100)
                .ToListAsync(ct);
            var projected = rows.Select(r => Project(r, actorProfileId)).ToArray();
            return new HobbiesConnectionResult(HobbiesCommunityOutcome.Available, Connections: projected);
        }, HobbiesCommunityOutcome.Unavailable, HobbiesCommunityOutcome.Denied,
            (o, r) => new HobbiesConnectionResult(o, r?.Connection, r?.Connections), cancellationToken);

    private async Task<T> ExecuteAsync<T>(
        bool commitTransaction,
        Func<HobbiesCommunityDbContext, Guid, CancellationToken, Task<T>> action,
        HobbiesCommunityOutcome unavailable,
        HobbiesCommunityOutcome denied,
        Func<HobbiesCommunityOutcome, T?, T> mapOutcome,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var actor = actors.Current;
        if (actor is not { IsActive: true, Module: "Hobbies" } || actor.ModuleProfileId == Guid.Empty)
            return mapOutcome(denied, default);

        try
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var result = await action(db, actor.ModuleProfileId, ct);
            ct.ThrowIfCancellationRequested();

            if (actors.Current is not { IsActive: true, Module: "Hobbies" } current || current.ModuleProfileId != actor.ModuleProfileId)
                return mapOutcome(denied, default);

            if (commitTransaction)
                await tx.CommitAsync(ct);
            else
                await tx.RollbackAsync(ct);

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DbUpdateConcurrencyException)
        {
            return mapOutcome(HobbiesCommunityOutcome.Conflict, default);
        }
        catch (PostgresException ex) when (ex.SqlState is "23505" or "40001")
        {
            return mapOutcome(HobbiesCommunityOutcome.Conflict, default);
        }
        catch (Exception)
        {
            return mapOutcome(unavailable, default);
        }
    }

    private static HobbiesPreferencesDto Project(HobbiesPreferences p) =>
        new(p.GetInterests(), p.ActivityStyle, p.IsDiscoverableForConnections, p.Revision, p.UpdatedAtUtc);

    private static HobbiesConnectionDto Project(HobbiesConnection c, Guid actorProfileId) =>
        new(
            c.Id,
            c.RequesterProfileId == actorProfileId ? c.RecipientProfileId : c.RequesterProfileId,
            c.RequesterProfileId == actorProfileId,
            c.Status,
            c.Revision,
            c.UpdatedAtUtc);

    private sealed record DiscoverySqlRow(Guid ProfileId, string DisplayName, string? ActivityStyle, string InterestsJson);
}
