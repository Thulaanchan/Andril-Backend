using System.Data;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.Repositories.Common;

public sealed class PrivateProfileRepository(AccountsDbContext db) : IPrivateProfileRepository
{
    public async Task<T> WithProfileSetupAsync<T>(Guid accountId, string module, ProfileEdit edit,
        Action<StarterModuleState> validate, TimeProvider clock, Func<PrivateModuleProfile, Task<T>> action,
        CancellationToken cancellationToken)
    {
        T result = default!;
        await Execute(accountId, module, validate, clock, cancellationToken, DisplayNames.Validate(edit),
            async profile => { result = await action(profile); }, setup: true);
        return result;
    }
    public async Task<T> WithSerializableLearningProfileAsync<T>(Guid accountId, Action<StarterModuleState> validate,
        Func<PrivateModuleProfile, Task<T>> action, CancellationToken cancellationToken)
    {
        T result = default!;
        await Execute(accountId, "learning", validate, null, cancellationToken,
            authorizedAction: async profile => { result = await action(profile); }, serializableLearning: true);
        return result;
    }
    public Task<PrivateModuleProfile?> ReadAsync(Guid accountId, string module, Action<StarterModuleState> validate,
        CancellationToken cancellationToken = default) => Execute(accountId, module, validate, null, cancellationToken);

    public async Task<PrivateModuleProfile> GetOrCreateAsync(Guid accountId, string module, Action<StarterModuleState> validate,
        TimeProvider clock, CancellationToken cancellationToken = default) =>
        await Execute(accountId, module, validate, clock, cancellationToken) ?? throw new AccountStoreUnavailableException();

    public async Task<PrivateModuleProfile> UpdateAsync(Guid accountId, string module, ProfileEdit edit,
        Action<StarterModuleState> validate, CancellationToken cancellationToken = default) =>
        await Execute(accountId, module, validate, TimeProvider.System, cancellationToken, DisplayNames.Validate(edit)) ?? throw new ProfileMissingException();

    public async Task<T> WithAuthorizedProfileAsync<T>(Guid accountId, string module, Action<StarterModuleState> validate,
        Func<PrivateModuleProfile, Task<T>> action, CancellationToken cancellationToken)
    {
        T result = default!;
        await Execute(accountId, module, validate, null, cancellationToken,
            authorizedAction: async profile => { result = await action(profile); });
        return result;
    }

    private async Task<PrivateModuleProfile?> Execute(Guid accountId, string module, Action<StarterModuleState> validate,
        TimeProvider? clock, CancellationToken ct, ProfileEdit? edit = null, Func<PrivateModuleProfile, Task>? authorizedAction = null,
        bool serializableLearning = false, bool setup = false)
    {
        if (accountId == Guid.Empty || !StarterModules.IsValid(module)) throw new ProfileValidationException();
        try
        {
            bool lockAccount = clock is not null || authorizedAction is not null;
            await using var tx = await db.Database.BeginTransactionAsync(
                serializableLearning ? IsolationLevel.Serializable : lockAccount ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead, ct);
            // The request's module is selected before any profile read. A separate
            // issuer binds this selector to the verified subject on the backend.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.module',{module},true)", ct);
            // Lock and read account row when executing authorized callbacks or profile creation/updates.
            Account? lockedAccount = null;
            if (lockAccount)
            {
                // Serialize account writers while allowing canonical entitlement foreign-key checks.
                lockedAccount = await db.Accounts.FromSqlInterpolated($"SELECT * FROM andril_identity.accounts WHERE id = {accountId} FOR NO KEY UPDATE")
                    .AsNoTracking().SingleOrDefaultAsync(ct);
                if (lockedAccount is null) throw new StarterModuleAccountMissingException();
            }
            var demographics = !lockAccount
                ? await db.Demographics.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId, ct)
                : await db.Demographics.FromSqlInterpolated($"SELECT * FROM andril_identity.account_demographics WHERE account_id = {accountId} FOR UPDATE")
                    .AsNoTracking().SingleOrDefaultAsync(ct);
            // Preserve the existing photo runtime's SELECT-only prerequisite grants.
            // Starter selection shares the account writer fence; policy receipts are append-only.
            // The explicitly serializable Learning contract alone requires these extra row locks.
            var membership = serializableLearning
                ? await db.StarterMemberships.FromSqlInterpolated($"SELECT * FROM andril_identity.account_starter_memberships WHERE account_id={accountId} FOR SHARE").AsNoTracking().SingleOrDefaultAsync(ct)
                : await db.StarterMemberships.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId, ct);
            if (authorizedAction is not null)
            {
                var rlsSubject = lockedAccount?.SupabaseUserId
                    ?? await db.Accounts.AsNoTracking().Where(row => row.Id == accountId).Select(row => (Guid?)row.SupabaseUserId).SingleOrDefaultAsync(ct);
                if (rlsSubject is Guid s && s != Guid.Empty)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT set_config('andril.subject',{s.ToString()},true),set_config('andril.account',{accountId.ToString()},true),set_config('andril.module',{module},true)",
                        ct);
                }
            }
            var hasStarterModule = membership?.Module == module;
            var hasActiveLifecycle = false;
            if (!hasStarterModule)
            {
                var subjectForRls = await db.Accounts.AsNoTracking()
                    .Where(row => row.Id == accountId)
                    .Select(row => (Guid?)row.SupabaseUserId)
                    .SingleOrDefaultAsync(ct);
                if (subjectForRls is not Guid resolvedSubject || resolvedSubject == Guid.Empty)
                    throw new ProfileAccessDeniedException();

                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT set_config('andril.subject',{resolvedSubject.ToString()},true),set_config('andril.account',{accountId.ToString()},true),set_config('andril.module',{module},true)",
                    ct);
                var lifecycleState = lockAccount || serializableLearning
                    ? await db.Database.SqlQuery<string>($"SELECT state AS \"Value\" FROM andril_identity.account_module_lifecycles WHERE account_id={accountId} AND module={module} FOR SHARE").SingleOrDefaultAsync(ct)
                    : await db.Database.SqlQuery<string>($"SELECT state AS \"Value\" FROM andril_identity.account_module_lifecycles WHERE account_id={accountId} AND module={module}").SingleOrDefaultAsync(ct);
                hasActiveLifecycle = string.Equals(lifecycleState, "active", StringComparison.Ordinal);
            }
            if (!hasStarterModule && !hasActiveLifecycle) throw new ProfileAccessDeniedException();
            var policies = serializableLearning
                ? await db.PolicyRecords.FromSqlInterpolated($"SELECT * FROM andril_identity.account_policy_records WHERE account_id={accountId} ORDER BY action,version FOR SHARE").AsNoTracking().ToArrayAsync(ct)
                : await db.PolicyRecords.AsNoTracking().Where(x => x.AccountId == accountId).ToArrayAsync(ct);
            validate(new(demographics, policies, membership) { ActiveModuleLifecycleAuthorized = hasActiveLifecycle });
            if (serializableLearning)
            {
                var subject = await db.Accounts.Where(row => row.Id == accountId).Select(row => row.SupabaseUserId).SingleAsync(ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject',{subject.ToString()},true),set_config('andril.account',{accountId.ToString()},true),set_config('andril.module','learning',true)", ct);
                var active = await db.Database.SqlQuery<string>($"SELECT state AS \"Value\" FROM andril_identity.account_module_lifecycles WHERE account_id={accountId} AND module='learning' FOR SHARE").SingleOrDefaultAsync(ct);
                if (active != "active") throw new ProfileAccessDeniedException();
            }
            // Keep profile edits serialized while allowing foreign-key checks from a second profile's transaction.
            var profile = authorizedAction is null
                ? await db.PrivateProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == accountId && x.Module == module, ct)
                : await db.PrivateProfiles.FromSqlInterpolated($"""
                    SELECT * FROM andril_identity.private_module_profiles
                    WHERE account_id = {accountId} AND module = {module} FOR NO KEY UPDATE
                    """).AsNoTracking().SingleOrDefaultAsync(ct);
            if (profile is null && setup)
            {
                var candidate = PrivateModuleProfile.Create(accountId, module, clock!.GetUtcNow());
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO andril_identity.private_module_profiles (id, account_id, module, created_at_utc)
                    VALUES ({candidate.Id}, {accountId}, {module}, {candidate.CreatedAtUtc})
                    ON CONFLICT (account_id, module) DO NOTHING
                    """, ct);
                profile = await db.PrivateProfiles.AsNoTracking().SingleAsync(x => x.AccountId == accountId && x.Module == module, ct);
            }
            if (authorizedAction is not null && !setup)
                await authorizedAction(profile ?? throw new ProfileMissingException());
            if (edit is not null)
            {
                if (profile is null) throw new ProfileMissingException();
                var canonical = DisplayNames.Canonical(edit.DisplayName);
                if (await db.PrivateProfiles.AnyAsync(x => x.Id != profile.Id && x.CanonicalDisplayName == canonical
                    && (x.AccountId == accountId || x.Module == module), ct)) throw new ProfileNameConflictException();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_identity.private_module_profiles SET display_name = {edit.DisplayName}, bio = {edit.Bio}, visibility = {edit.Visibility}
                    WHERE id = {profile.Id} AND account_id = {accountId} AND module = {module}
                    """, ct);
                profile = await db.PrivateProfiles.AsNoTracking().SingleAsync(x => x.Id == profile.Id, ct);
            }
            if (profile is null && clock is not null && edit is null)
            {
                var candidate = PrivateModuleProfile.Create(accountId, module, clock.GetUtcNow());
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO andril_identity.private_module_profiles (id, account_id, module, created_at_utc)
                    VALUES ({candidate.Id}, {accountId}, {module}, {candidate.CreatedAtUtc})
                    ON CONFLICT (account_id, module) DO NOTHING
                    """, ct);
                profile = await db.PrivateProfiles.AsNoTracking().SingleAsync(x => x.AccountId == accountId && x.Module == module, ct);
            }
            if (setup) await authorizedAction!(profile ?? throw new ProfileMissingException());
            await tx.CommitAsync(ct);
            return profile;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
            && ex.ConstraintName is "uq_profiles_module_name" or "uq_profiles_owner_name") { throw new ProfileNameConflictException(); }
        catch (Exception ex) when (ex is DbException or TimeoutException) { throw new AccountStoreUnavailableException(); }
    }
}
