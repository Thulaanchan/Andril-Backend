using System.Data;
using System.Text.Json;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Activities;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Owner = Andril.Persistence.Repositories.Learning.IsolatedLearningDocumentBoundary.Owner;

namespace Andril.Persistence.Repositories.Learning;

/// <summary>
/// Authoritative Shared-Groups-backed Learning Circle activity repository.
/// Binds Learning Circles strictly to active Learning Shared Groups (module = 'learning', kind = 1)
/// and enforces FORCE RLS, active group membership, blocking, and M2 Learning eligibility.
/// </summary>
public static class LearningCircleActivityPersistence
{
    public static ILearningActivitiesRepository Create(
        AccountsDbContext accounts,
        ICurrentUser user,
        IPrivateProfileService profiles,
        IPolicyCatalogProvider policies,
        string role)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(policies);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);

        var boundary = LearningPeerActivityPersistence.WithAuthorityFence(
            accounts,
            new LearningOwnerDocumentTransaction(accounts, user, profiles, role, LearningPrivateDocument.CircleActivities));
        return new CircleActivitiesRepository(boundary, accounts, user, policies);
    }

    private sealed class CircleActivitiesRepository(
        ILearningDocumentBoundary boundary,
        AccountsDbContext accounts,
        ICurrentUser user,
        IPolicyCatalogProvider policies) : ILearningActivitiesRepository
    {
        public Task<LearningActivityResult> CreateAsync(
            LearningActivityKind kind,
            CreateLearningActivityRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (kind != LearningActivityKind.Circle)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Unavailable));
            if (request.CircleId is not { } circleId || circleId == Guid.Empty)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Invalid));

            return RunCircle(write: true, circleId, async (db, actor, participants, ct) =>
            {
                if (await db.Set<LearningActivityRow>().AsNoTracking().AnyAsync(x => x.Id == circleId, ct))
                    return new LearningActivityResult(LearningActivityOutcome.Conflict);

                LearningActivityState state;
                LearningActivityView view;
                try
                {
                    state = LearningActivityState.Create(LearningActivityKind.Circle, actor, participants.ToArray(), request);
                    view = state.Project(new(Guid.NewGuid(), 1));
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException)
                {
                    return new LearningActivityResult(LearningActivityOutcome.Invalid);
                }

                db.Add(new LearningActivityRow
                {
                    Id = state.Id,
                    Kind = LearningActivityKind.Circle,
                    Generation = view.Revision.Generation,
                    Version = 1,
                    Status = view.Status,
                    PairLow = null,
                    PairHigh = null,
                    Members = JsonSerializer.Serialize(state.Members),
                    Content = JsonSerializer.Serialize(state)
                });
                await db.SaveChangesAsync(ct);
                return new LearningActivityResult(LearningActivityOutcome.Saved, view);
            }, cancellationToken);
        }

        public Task<LearningActivityResult> ReadAsync(
            LearningActivityKind kind,
            Guid id,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind != LearningActivityKind.Circle)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Unavailable));
            if (id == Guid.Empty)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Invalid));

            return RunCircle(write: false, id, async (db, actor, participants, ct) =>
            {
                var row = await db.Set<LearningActivityRow>().AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == id && x.Kind == LearningActivityKind.Circle, ct);
                if (row is null)
                    return new LearningActivityResult(LearningActivityOutcome.NotFound);

                var state = JsonSerializer.Deserialize<LearningActivityState>(row.Content)
                    ?? throw new InvalidOperationException("Circle state corrupted.");
                if (!participants.Contains(actor))
                    return new LearningActivityResult(LearningActivityOutcome.Denied);

                return new LearningActivityResult(LearningActivityOutcome.Available,
                    state.Project(new(row.Generation, row.Version)));
            }, cancellationToken);
        }

        public Task<LearningActivityResult> ListAsync(
            LearningActivityKind kind,
            Guid? after = null,
            int limit = 50,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind != LearningActivityKind.Circle)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Unavailable));
            if (limit is < 1 or > 100 || after == Guid.Empty)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Invalid));

            return RunCircle(write: false, circleId: null, async (db, actor, _, ct) =>
            {
                var query = db.Set<LearningActivityRow>().AsNoTracking()
                    .Where(x => x.Kind == LearningActivityKind.Circle);
                if (after is { } cursor)
                    query = query.Where(x => x.Id.CompareTo(cursor) > 0);
                var rows = await query.OrderBy(x => x.Id).Take(limit).ToListAsync(ct);

                var views = new List<LearningActivityView>(rows.Count);
                foreach (var row in rows)
                {
                    var state = JsonSerializer.Deserialize<LearningActivityState>(row.Content)
                        ?? throw new InvalidOperationException("Circle state corrupted.");
                    views.Add(state.Project(new(row.Generation, row.Version)));
                }

                return new LearningActivityResult(LearningActivityOutcome.Available, Activities: views.AsReadOnly());
            }, cancellationToken);
        }

        public Task<LearningActivityResult> ChangeAsync(
            LearningActivityKind kind,
            Guid id,
            ChangeLearningActivityRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (kind != LearningActivityKind.Circle)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Unavailable));
            if (id == Guid.Empty || request.Expected is null || request.Expected.Generation == Guid.Empty || request.Expected.Version <= 0)
                return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Invalid));

            return RunCircle(write: true, id, async (db, actor, participants, ct) =>
            {
                var row = await db.Set<LearningActivityRow>()
                    .SingleOrDefaultAsync(x => x.Id == id && x.Kind == LearningActivityKind.Circle, ct);
                if (row is null)
                    return new LearningActivityResult(LearningActivityOutcome.NotFound);
                if (row.Generation != request.Expected.Generation || row.Version != request.Expected.Version)
                    return new LearningActivityResult(LearningActivityOutcome.Conflict);

                var state = JsonSerializer.Deserialize<LearningActivityState>(row.Content)
                    ?? throw new InvalidOperationException("Circle state corrupted.");
                // Synchronize active Shared Group members before applying the Circle transition.
                state.Members = participants.ToArray();
                if (row.Version == long.MaxValue)
                    return new LearningActivityResult(LearningActivityOutcome.Conflict);

                LearningActivityView view;
                try
                {
                    state.Apply(actor, request);
                    row.Version++;
                    view = state.Project(new(row.Generation, row.Version));
                }
                catch (UnauthorizedAccessException)
                {
                    return new LearningActivityResult(LearningActivityOutcome.Denied);
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    return new LearningActivityResult(LearningActivityOutcome.Invalid);
                }

                row.Status = view.Status;
                row.Members = JsonSerializer.Serialize(state.Members);
                row.Content = JsonSerializer.Serialize(state);
                await db.SaveChangesAsync(ct);
                return new LearningActivityResult(LearningActivityOutcome.Saved, view);
            }, cancellationToken);
        }

        private Task<LearningActivityResult> RunCircle(
            bool write,
            Guid? circleId,
            Func<LearningCirclesDbContext, LearningActivityMember, IReadOnlyList<LearningActivityMember>, CancellationToken, Task<LearningActivityResult>> action,
            CancellationToken cancellationToken)
        {
            return boundary.Run(async (sharedDb, owner, ct) =>
            {
                if (!user.IsAuthenticated || user.UserId != owner.Subject || accounts.Database.CurrentTransaction is not { } tx
                    || tx.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
                    return new LearningActivityResult(LearningActivityOutcome.Denied);

                var accountText = await sharedDb.Database.SqlQueryRaw<string>(
                    "SELECT current_setting('andril.account',true) AS \"Value\"").SingleAsync(ct);
                if (!Guid.TryParse(accountText, out var accountId) || accountId == Guid.Empty)
                    return new LearningActivityResult(LearningActivityOutcome.Denied);

                var actor = new LearningActivityMember(accountId, owner.Profile);
                var current = policies.GetCurrent();
                await sharedDb.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT set_config('andril.peer_terms',{current.Terms.Version},true), set_config('andril.peer_privacy',{current.Privacy.Version},true)",
                    ct);

                var safe = await sharedDb.Database.SqlQueryRaw<bool>("""
                    SELECT to_regclass('andril_groups.groups') IS NOT NULL
                        AND to_regclass('andril_groups.memberships') IS NOT NULL
                        AND to_regprocedure('andril_learning.circle_shared_group_members(uuid,uuid,text,text)') IS NOT NULL
                        AND to_regprocedure('andril_learning.circle_row_visible(uuid,jsonb,jsonb)') IS NOT NULL
                        AND NOT EXISTS (
                            SELECT FROM pg_proc p
                            JOIN pg_roles r ON r.oid = p.proowner
                            WHERE p.oid IN (
                                'andril_learning.circle_shared_group_members(uuid,uuid,text,text)'::regprocedure,
                                'andril_learning.circle_row_visible(uuid,jsonb,jsonb)'::regprocedure
                            )
                            AND (r.rolsuper OR r.rolbypassrls)
                        ) AS "Value"
                    """).SingleAsync(ct);
                if (!safe)
                    return new LearningActivityResult(LearningActivityOutcome.Unavailable);

                IReadOnlyList<LearningActivityMember> participants = [actor];
                if (circleId is { } groupId)
                {
                    var json = await sharedDb.Database.SqlQuery<string?>(
                        $"SELECT andril_learning.circle_shared_group_members({actor.ProfileId},{groupId},{current.Terms.Version},{current.Privacy.Version})::text AS \"Value\"")
                        .SingleAsync(ct);
                    if (string.IsNullOrWhiteSpace(json))
                        return new LearningActivityResult(LearningActivityOutcome.Denied);

                    var resolved = JsonSerializer.Deserialize<LearningActivityMember[]>(json);
                    if (resolved is not { Length: >= 1 } || !resolved.Contains(actor))
                        return new LearningActivityResult(LearningActivityOutcome.Denied);
                    participants = resolved;
                }

                await using var db = new LearningCirclesDbContext(
                    new DbContextOptionsBuilder<LearningCirclesDbContext>()
                        .UseNpgsql(sharedDb.Database.GetDbConnection())
                        .Options);
                await db.Database.UseTransactionAsync(tx.GetDbTransaction(), ct);
                return await action(db, actor, participants, ct);
            },
            failure => new LearningActivityResult(failure switch
            {
                LearningDocumentFailure.Denied => LearningActivityOutcome.Denied,
                LearningDocumentFailure.Conflict => LearningActivityOutcome.Conflict,
                LearningDocumentFailure.CommitUnknown => LearningActivityOutcome.CommitUnknown,
                _ => LearningActivityOutcome.Unavailable
            }),
            cancellationToken,
            write: write,
            additionalConflict: ex => ex is PostgresException { SqlState: "23505" } or DbUpdateConcurrencyException);
        }
    }
}
