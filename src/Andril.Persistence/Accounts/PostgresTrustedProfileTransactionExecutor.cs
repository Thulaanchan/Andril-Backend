using System.Data;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Common.Validators;
using Andril.Persistence.DbContexts;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Persistence.Accounts;

internal sealed class PostgresTrustedProfileTransactionExecutor(
    AccountsDbContext db,
    ICurrentUser user,
    IOnboardingIdentity identity,
    IPolicyCatalogProvider catalog,
    TimeProvider clock) : ITrustedProfileTransactionExecutor
{
    private readonly AccountsDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly ICurrentUser _user = user ?? throw new ArgumentNullException(nameof(user));
    private readonly IOnboardingIdentity _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    private readonly IPolicyCatalogProvider _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    private readonly TimeProvider _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public async Task<T> ExecuteAsync<T>(
        string module,
        TrustedProfileOperation operation,
        ITrustedProfileOperationAuthority authority,
        Func<TrustedProfileContext, CancellationToken, Task<T>> access,
        Func<T, CancellationToken, Task>? release = null,
        CancellationToken cancellationToken = default,
        bool allowMissingProfileOnInspect = false,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(access);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ModuleNames.IsValid(module))
            throw new ProfileValidationException();
        if (!Enum.IsDefined(operation))
            throw new ProfileAccessDeniedException();

        var subject = RequireConfirmedSubject();
        if (_db.Database.CurrentTransaction is not null)
            throw new AccountStoreUnavailableException();

        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(isolationLevel, cancellationToken);
            await BindSubjectFenceAsync(subject, module, cancellationToken);

            var account = await _db.Accounts.FromSqlInterpolated($"""
                SELECT * FROM andril_identity.accounts
                WHERE supabase_user_id = {subject}
                FOR SHARE
                """).AsNoTracking().SingleOrDefaultAsync(cancellationToken)
                ?? throw new StarterModuleAccountMissingException();

            if (account.Id == Guid.Empty || account.SupabaseUserId != subject)
                throw new AccountStoreUnavailableException();

            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.account', {account.Id.ToString()}, true)",
                cancellationToken);

            var initialRevision = await ValidateCanonicalStandingAndPrerequisitesAsync(
                subject, account.Id, module, expectedRevision: null, cancellationToken);

            var isMutating = operation is TrustedProfileOperation.Create
                or TrustedProfileOperation.Edit
                or TrustedProfileOperation.WriteMedia
                or TrustedProfileOperation.FinalizeMedia;

            var profile = isMutating
                ? await _db.PrivateProfiles.FromSqlInterpolated($"""
                    SELECT * FROM andril_identity.private_module_profiles
                    WHERE account_id = {account.Id} AND module = {module}
                    FOR NO KEY UPDATE
                    """).AsNoTracking().SingleOrDefaultAsync(cancellationToken)
                : await _db.PrivateProfiles.FromSqlInterpolated($"""
                    SELECT * FROM andril_identity.private_module_profiles
                    WHERE account_id = {account.Id} AND module = {module}
                    FOR SHARE
                    """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);

            if (profile is null)
            {
                var allowMissing = operation == TrustedProfileOperation.Create
                    || (operation == TrustedProfileOperation.InspectCompletion && allowMissingProfileOnInspect);
                if (!allowMissing)
                    throw new ProfileMissingException();
            }
            else if (profile.Id == Guid.Empty || profile.AccountId != account.Id || profile.Module != module)
            {
                throw new ProfileAccessDeniedException();
            }

            var scope = new TrustedProfileScope(account.Id, module);
            await AuthorizeOperationAsync(authority, subject, scope, profile?.Id, operation, initialRevision, cancellationToken);

            var authorizedAt = await ReadDatabaseUtcNowAsync(cancellationToken);
            var context = new TrustedProfileContext(subject, scope, account.Id, profile, initialRevision, authorizedAt);
            var result = await access(context, cancellationToken);

            // Mandatory post-await revalidation under active database transaction lock before release/commit.
            cancellationToken.ThrowIfCancellationRequested();
            if (RequireConfirmedSubject() != subject)
                throw new ProfileAccessDeniedException();

            var freshRevision = await ValidateCanonicalStandingAndPrerequisitesAsync(
                subject, account.Id, module, expectedRevision: initialRevision, cancellationToken);

            var currentProfileId = await _db.PrivateProfiles
                .Where(row => row.AccountId == account.Id && row.Module == module)
                .Select(row => (Guid?)row.Id)
                .SingleOrDefaultAsync(cancellationToken);

            if (profile is not null && currentProfileId != profile.Id)
                throw new ProfileAccessDeniedException();

            await AuthorizeOperationAsync(authority, subject, scope, profile?.Id ?? currentProfileId, operation, freshRevision, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (release is not null)
                await release(result, cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
            && ex.ConstraintName is "uq_profiles_module_name" or "uq_profiles_owner_name")
        {
            throw new ProfileNameConflictException();
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            throw new AccountStoreUnavailableException();
        }
    }

    private Guid RequireConfirmedSubject()
    {
        if (!_user.IsAuthenticated || _user.UserId is not Guid subject || subject == Guid.Empty)
            throw new AccountAuthenticationRequiredException();

        if (!_identity.IsConfirmedFor(subject))
            throw new OnboardingDependencyException();

        return subject;
    }

    private async Task BindSubjectFenceAsync(Guid subject, string module, CancellationToken ct)
    {
        var subjectText = subject.ToString();
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT set_config('andril.subject', {subjectText}, true),
                   set_config('andril.module', {module}, true),
                   pg_advisory_xact_lock(hashtextextended({subjectText}, 0))
            """, ct);
    }

    private async Task<long> ValidateCanonicalStandingAndPrerequisitesAsync(
        Guid subject,
        Guid accountId,
        string module,
        long? expectedRevision,
        CancellationToken ct)
    {
        var ownerState = await _db.Database.SqlQuery<string>($"""
            SELECT state AS "Value"
            FROM andril_identity.account_owner_states
            WHERE account_id = {accountId}
            FOR SHARE
            """).SingleOrDefaultAsync(ct);

        if (!string.Equals(ownerState, "Active", StringComparison.Ordinal))
            throw new ProfileAccessDeniedException();

        var demographics = await _db.Demographics.FromSqlInterpolated($"""
            SELECT * FROM andril_identity.account_demographics
            WHERE account_id = {accountId}
            FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);

        var membership = await _db.StarterMemberships.FromSqlInterpolated($"""
            SELECT * FROM andril_identity.account_starter_memberships
            WHERE account_id = {accountId}
            FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);

        var policies = await _db.PolicyRecords.FromSqlInterpolated($"""
            SELECT * FROM andril_identity.account_policy_records
            WHERE account_id = {accountId}
            ORDER BY action, version
            FOR SHARE
            """).AsNoTracking().ToArrayAsync(ct);

        PrivateProfileService.ValidatePrerequisites(accountId, module, new(demographics, policies, membership), _catalog, _clock);

        var lifecycle = await _db.Set<ModuleLifecycleRow>().FromSqlInterpolated($"""
            SELECT * FROM andril_identity.account_module_lifecycles
            WHERE account_id = {accountId} AND module = {module}
            FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(ct);

        if (lifecycle is null
            || !string.Equals(lifecycle.State, "active", StringComparison.Ordinal)
            || lifecycle.Revision <= 0
            || (expectedRevision is { } expected && lifecycle.Revision != expected))
        {
            throw new ProfileAccessDeniedException();
        }

        if (RequireConfirmedSubject() != subject)
            throw new ProfileAccessDeniedException();

        return lifecycle.Revision;
    }

    private async Task AuthorizeOperationAsync(
        ITrustedProfileOperationAuthority authority,
        Guid subject,
        TrustedProfileScope scope,
        Guid? ownedProfileId,
        TrustedProfileOperation operation,
        long revision,
        CancellationToken ct)
    {
        var decision = await authority.AuthorizeAsync(subject, scope, ownedProfileId, operation, revision, ct);
        ct.ThrowIfCancellationRequested();

        if (decision.Outcome == TrustedProfileDecisionOutcome.Unavailable)
            throw new AccountStoreUnavailableException();

        var now = _clock.GetUtcNow();
        if (decision.Outcome != TrustedProfileDecisionOutcome.Satisfied
            || decision.ValidUntilUtc <= now
            || decision.ValidUntilUtc == DateTimeOffset.MaxValue)
        {
            throw new ProfileAccessDeniedException();
        }
    }

    private async Task<DateTimeOffset> ReadDatabaseUtcNowAsync(CancellationToken ct)
    {
        try
        {
            return await _db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        }
        catch (InvalidOperationException)
        {
            return _clock.GetUtcNow();
        }
    }
}

internal sealed class CanonicalLearningProfileAdmissionAuthority(
    ITrustedProfileTransactionExecutor executor,
    ICurrentUser user,
    IOnboardingIdentity identity,
    TimeProvider clock) : ILearningProfileAdmissionAuthority
{
    private readonly ITrustedProfileTransactionExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    private readonly ICurrentUser _user = user ?? throw new ArgumentNullException(nameof(user));
    private readonly IOnboardingIdentity _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    private readonly CanonicalOwnerProfileOperationAuthority _authority = new(user, identity, clock);

    public async Task<LearningProfileAdmissionResult> EvaluateAdmissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _executor.ExecuteAsync(
                ModuleNames.Learning,
                TrustedProfileOperation.InspectCompletion,
                _authority,
                (context, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (context.Profile is null)
                    {
                        return Task.FromResult(new LearningProfileAdmissionResult(
                            false, context.AccountId, Guid.Empty, "private_profile_missing"));
                    }

                    if (!HasValidLearningProfile(context.Profile, out var blocker))
                    {
                        return Task.FromResult(new LearningProfileAdmissionResult(
                            false, context.AccountId, context.Profile.Id, blocker));
                    }

                    return Task.FromResult(new LearningProfileAdmissionResult(true, context.AccountId, context.Profile.Id));
                },
                release: null,
                cancellationToken,
                allowMissingProfileOnInspect: true);
        }
        catch (ProfileMissingException)
        {
            return new LearningProfileAdmissionResult(false, Guid.Empty, Guid.Empty, "private_profile_missing");
        }
        catch (Exception ex) when (ex is ProfileAccessDeniedException or StarterModuleAccountMissingException or OnboardingDependencyException or AccountAuthenticationRequiredException)
        {
            return new LearningProfileAdmissionResult(false, Guid.Empty, Guid.Empty, "learning_admission_denied");
        }
    }

    public async Task<T?> WithAdmittedOwnerAsync<T>(
        Func<Guid, Guid, CancellationToken, Task<T?>> access,
        CancellationToken cancellationToken = default,
        Guid? expectedAccountId = null,
        Func<T?, CancellationToken, Task>? release = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(access);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_user.IsAuthenticated || _user.UserId is not Guid subject || subject == Guid.Empty)
            return null;
        if (!_identity.IsConfirmedFor(subject))
            return null;

        try
        {
            return await _executor.ExecuteAsync<T?>(
                ModuleNames.Learning,
                TrustedProfileOperation.Read,
                _authority,
                async (context, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (expectedAccountId is { } expected && context.AccountId != expected)
                        return null;

                    if (context.Profile is null || !HasValidLearningProfile(context.Profile, out _))
                        return null;

                    return await access(context.AccountId, context.Profile.Id, ct);
                },
                release,
                cancellationToken,
                allowMissingProfileOnInspect: false,
                isolationLevel: IsolationLevel.Serializable);
        }
        catch (Exception ex) when (ex is ProfileAccessDeniedException
            or ProfileMissingException
            or StarterModuleAccountMissingException
            or OnboardingDependencyException
            or AccountAuthenticationRequiredException)
        {
            return null;
        }
    }

    private static bool HasValidLearningProfile(PrivateModuleProfile profile, out string? blocker)
    {
        if (profile.Id == Guid.Empty || profile.AccountId == Guid.Empty || profile.Module != ModuleNames.Learning)
            throw new ProfileAccessDeniedException();

        if (!string.Equals(profile.Visibility, "private", StringComparison.Ordinal))
        {
            blocker = "learning_profile_visibility";
            return false;
        }

        if (!PrivateProfileFieldValidator.TryNormalizeDisplayName(profile.DisplayName, out var normalized)
            || !string.Equals(normalized, profile.DisplayName, StringComparison.Ordinal))
        {
            blocker = "learning_display_name";
            return false;
        }

        if (!PrivateProfileFieldValidator.IsValidBio(profile.Bio))
        {
            blocker = "learning_profile_bio";
            return false;
        }

        blocker = null;
        return true;
    }
}
