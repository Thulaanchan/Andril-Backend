using System.Data;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Andril.Persistence.Accounts;

internal sealed class PostgresModuleLifecycleRuntimeStore(
    AccountsDbContext db,
    IOnboardingIdentity identity,
    IPolicyCatalogProvider policies,
    IAccountOwnerLifecycleAuthority authority)
    : IOfflineModuleDeactivationStore, ISocialOptInAwareModuleLifecycleStore, IModuleNavigationReader
{
    private readonly AccountsDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly IOnboardingIdentity _identity = identity ?? throw new ArgumentNullException(nameof(identity));
    private readonly IPolicyCatalogProvider _policies = policies ?? throw new ArgumentNullException(nameof(policies));
    private readonly IAccountOwnerLifecycleAuthority _authority = authority ?? throw new ArgumentNullException(nameof(authority));

    public Task<ModuleLifecycleResult> WriteAsync(
        Guid subject,
        string module,
        Guid requestKey,
        Func<ModuleLifecycleSnapshot, ModuleLifecycleDecision> decide,
        CancellationToken cancellationToken) =>
        WriteAsync(subject, module, requestKey, module == "social", decide, cancellationToken);

    public async Task<ModuleLifecycleResult> WriteAsync(
        Guid subject,
        string module,
        Guid requestKey,
        bool socialOptIn,
        Func<ModuleLifecycleSnapshot, ModuleLifecycleDecision> decide,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(decide);
        if (subject == Guid.Empty || !_identity.IsConfirmedFor(subject))
            throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        if (_db.Database.CurrentTransaction is not null)
            throw new ModuleLifecycleException(ModuleLifecycleDenial.EvidenceUnavailable);

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await BindSubjectAndLockAsync(subject, module, cancellationToken);
        var snapshot = await BuildSnapshotAsync(subject, module, requestKey, socialOptIn, cancellationToken);
        var decision = decide(snapshot);

        if (decision.Write is { } write)
        {
            await ApplyWriteAsync(snapshot, write, module, requestKey, cancellationToken);
        }

        // Revalidate caller identity and current standing before releasing commit.
        if (!_identity.IsConfirmedFor(subject))
            throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        var finalStanding = await _authority.ReadAsync(
            subject,
            snapshot.Evidence.Scope.AccountId,
            AccountOwnerOperation.Reactivate,
            cancellationToken);
        if (finalStanding.Outcome != AccountOwnerAuthorityOutcome.Satisfied
            || finalStanding.CurrentVersion == Guid.Empty
            || finalStanding.ObservedVersion != finalStanding.CurrentVersion)
        {
            throw new ModuleLifecycleException(ModuleLifecycleDenial.AuthorityDenied);
        }

        try
        {
            await tx.CommitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException or OperationCanceledException)
        {
            throw new ModuleLifecycleCommitUnknownException();
        }

        return decision.Result;
    }

    public async Task<ModuleLifecycleSnapshot> ReadAsync(
        Guid subject,
        string module,
        Guid requestKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (subject == Guid.Empty || !_identity.IsConfirmedFor(subject))
            throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        if (_db.Database.CurrentTransaction is not null)
            throw new ModuleLifecycleException(ModuleLifecycleDenial.EvidenceUnavailable);

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await BindSubjectAndLockAsync(subject, module, cancellationToken);
        var snapshot = await BuildSnapshotAsync(subject, module, requestKey, null, cancellationToken);
        await tx.RollbackAsync(cancellationToken);
        return snapshot;
    }

    public async Task<ModuleNavigationSnapshot> ReadNavigationAsync(
        Guid subject,
        string module,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (subject == Guid.Empty || !_identity.IsConfirmedFor(subject))
            throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        if (_db.Database.CurrentTransaction is not null)
            throw new ModuleLifecycleException(ModuleLifecycleDenial.EvidenceUnavailable);

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await BindSubjectAsync(subject, module, cancellationToken);
        await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        var (evidence, membership) = await ReadMembershipAsync(subject, module, null, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new(evidence, membership?.Membership);
    }

    public async Task<IReadOnlyDictionary<string, ModuleNavigationSnapshot>> ReadAllNavigationAsync(
        Guid subject,
        IReadOnlyList<string> modules,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (subject == Guid.Empty || !_identity.IsConfirmedFor(subject))
            throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        if (_db.Database.CurrentTransaction is not null)
            throw new ModuleLifecycleException(ModuleLifecycleDenial.EvidenceUnavailable);
        if (modules.Count == 0)
            return new Dictionary<string, ModuleNavigationSnapshot>(StringComparer.Ordinal);

        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await BindSubjectAsync(subject, modules[0], cancellationToken);
        var (firstEvidence, firstMembership) = await ReadMembershipAsync(subject, modules[0], null, cancellationToken);

        var results = new Dictionary<string, ModuleNavigationSnapshot>(modules.Count, StringComparer.Ordinal)
        {
            [modules[0]] = new(firstEvidence, firstMembership?.Membership)
        };

        for (var i = 1; i < modules.Count; i++)
        {
            var module = modules[i];
            await BindSubjectAsync(subject, module, cancellationToken);
            var row = await _db.Set<ModuleLifecycleRow>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.AccountId == firstEvidence.Scope.AccountId && x.Module == module, cancellationToken);

            var scope = new ModuleMembershipScope(firstEvidence.Scope.AccountId, module);
            bool? socialOptIn = string.Equals(module, "social", StringComparison.Ordinal)
                ? firstEvidence.SocialOptIn == true || row is not null
                : false;
            var evidence = firstEvidence with { Scope = scope, SocialOptIn = socialOptIn };
            var membership = row is null
                ? null
                : (ModuleMembership)(row.State == "active"
                    ? ActiveModuleMembership.Restore(scope, row.Revision)
                    : new InactiveModuleMembership(scope, row.Revision));
            results[module] = new(evidence, membership);
        }

        await tx.CommitAsync(cancellationToken);
        return results;
    }

    private Task BindSubjectAsync(Guid subject, string module, CancellationToken ct) =>
        _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('andril.subject', {subject.ToString()}, true), set_config('andril.module', {module}, true)", ct);

    private Task BindSubjectAndLockAsync(Guid subject, string module, CancellationToken ct) =>
        _db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({subject.ToString()}, 0)), set_config('andril.subject', {subject.ToString()}, true), set_config('andril.module', {module}, true)", ct);

    private async Task<ModuleLifecycleSnapshot> BuildSnapshotAsync(Guid subject, string module, Guid requestKey, bool? commandSocialOptIn, CancellationToken ct)
    {
        var (evidence, current) = await ReadMembershipAsync(subject, module, commandSocialOptIn, ct);
        var scope = evidence.Scope;
        var stored = await _db.Set<ModuleLifecycleReceiptRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.AccountId == scope.AccountId && x.Module == module && x.RequestKey == requestKey, ct);

        ModuleLifecycleReceipt? receipt = stored is null
            ? null
            : new(
                scope,
                requestKey,
                ParseOperation(stored.Operation),
                stored.ExpectedRevision,
                stored.IntentHash,
                ReceiptResult(module, ParseOperation(stored.Operation), stored.ExpectedRevision, stored.Revision, stored.StateChangedAtUtc),
                stored.RecordedAtUtc);

        var deactivation = new ModuleDeactivationEvidence(
            scope,
            evidence.ConfirmedSubject ?? Guid.Empty,
            evidence.SourceOutcome,
            evidence.ObservedEvidenceVersion,
            evidence.CurrentEvidenceVersion,
            evidence.EvaluatedAtUtc);

        return new(evidence, current, receipt, deactivation);
    }

    private async Task<(ModuleActivationEvidence Evidence, StoredModuleMembership? Current)> ReadMembershipAsync(
        Guid subject, string module, bool? commandSocialOptIn, CancellationToken ct)
    {
        var account = await _db.Accounts.AsNoTracking().SingleOrDefaultAsync(x => x.SupabaseUserId == subject, ct)
            ?? throw new ModuleLifecycleException(ModuleLifecycleDenial.UnconfirmedAccount);
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.account', {account.Id.ToString()}, true)", ct);

        var now = await _db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var ownerAuthority = await _authority.ReadAsync(subject, account.Id, AccountOwnerOperation.Reactivate, ct);
        var ownerState = await _db.Set<AccountOwnerStateRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.AccountId == account.Id, ct);
        var ownerActive = ownerState is not null && string.Equals(ownerState.State, nameof(AccountLifecycleState.Active), StringComparison.Ordinal);

        var outcome = ownerAuthority.Outcome switch
        {
            AccountOwnerAuthorityOutcome.Satisfied when ownerActive => ModuleAuthorizationOutcome.Satisfied,
            AccountOwnerAuthorityOutcome.Satisfied => ModuleAuthorizationOutcome.Denied,
            AccountOwnerAuthorityOutcome.Denied => ModuleAuthorizationOutcome.Denied,
            _ => ModuleAuthorizationOutcome.Unavailable
        };

        var demographics = await _db.Demographics.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == account.Id, ct);
        var receipts = await _db.PolicyRecords.AsNoTracking().Where(x => x.AccountId == account.Id).ToListAsync(ct);
        var starter = await _db.StarterMemberships.AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == account.Id, ct);
        var row = await _db.Set<ModuleLifecycleRow>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.AccountId == account.Id && x.Module == module, ct);

        // Starter Social opt-in applies only to the Social starter. A non-Social starter may explicitly
        // opt into Social during Social activation/reactivation; conversely, Social opt-in never enables
        // or invalidates Learning/Hobbies activations.
        bool? socialOptIn = string.Equals(module, "social", StringComparison.Ordinal)
            ? (starter?.Module == "social" && starter.SocialOptInAtUtc.HasValue)
              || (commandSocialOptIn ?? (row is not null))
            : false;

        PolicyCatalog? catalog;
        try { catalog = _policies.GetCurrent(); }
        catch (PolicyConfigurationException) { catalog = null; }

        var scope = new ModuleMembershipScope(account.Id, module);
        var evidence = new ModuleActivationEvidence(
            scope,
            outcome,
            account,
            _identity.IsConfirmedFor(subject) ? subject : null,
            demographics,
            catalog,
            receipts,
            ownerActive,
            socialOptIn,
            ownerAuthority.ObservedVersion,
            ownerAuthority.CurrentVersion,
            now);

        StoredModuleMembership? current = row is null
            ? null
            : new(row.State == "active"
                ? ActiveModuleMembership.Restore(scope, row.Revision)
                : new InactiveModuleMembership(scope, row.Revision),
                row.StateChangedAtUtc,
                row.FirstActivatedAtUtc);

        return (evidence, current);
    }

    private async Task ApplyWriteAsync(
        ModuleLifecycleSnapshot snapshot,
        ModuleLifecycleWrite write,
        string module,
        Guid requestKey,
        CancellationToken ct)
    {
        var scope = snapshot.Evidence.Scope;
        var r = write.Receipt;
        var operation = OperationName(r.Operation);
        var resultState = ReceiptResult(module, r.Operation, r.ExpectedRevision, r.Result.Revision, r.Result.StateChangedAtUtc);
        if (write.Receipt.Scope != scope || write.Receipt.RequestKey != requestKey
            || (write.Audit is { } a && a.Scope != scope)
            || (write.ChangedMembership is { } m && m.Membership.Scope != scope)
            || r.Result.Module != module || r.Result != resultState)
        {
            throw new ModuleLifecycleException(ModuleLifecycleDenial.ConflictingTransition);
        }

        if (write.ChangedMembership is { } changed)
        {
            var revision = changed.Membership.Revision;
            var now = changed.StateChangedAtUtc;
            int rows;
            if (snapshot.Current is null)
            {
                if (r.Operation != ModuleLifecycleOperation.Activate || revision != 1)
                    throw new ModuleLifecycleException(ModuleLifecycleDenial.ConflictingTransition);
                rows = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO andril_identity.account_module_lifecycles
                    (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                    VALUES ({scope.AccountId}, {module}, 'active', {revision}, {now}, {now})
                    ON CONFLICT (account_id, module) DO NOTHING
                    """, ct);
            }
            else
            {
                var oldRevision = snapshot.Current.Membership.Revision;
                var oldState = r.Operation == ModuleLifecycleOperation.Deactivate ? "active" : "inactive";
                rows = await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_identity.account_module_lifecycles
                    SET state = {resultState.State}, revision = {revision}, state_changed_at_utc = {now}
                    WHERE account_id = {scope.AccountId} AND module = {module} AND state = {oldState} AND revision = {oldRevision}
                    """, ct);
            }

            if (rows != 1)
                throw new ModuleLifecycleException(ModuleLifecycleDenial.ConflictingTransition);
        }

        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_identity.account_module_lifecycle_receipts
            (account_id, module, request_key, operation, expected_revision, intent_hash, revision, state_changed_at_utc, recorded_at_utc)
            VALUES ({scope.AccountId}, {module}, {requestKey}, {operation}, {r.ExpectedRevision}, {r.IntentHash}, {r.Result.Revision}, {r.Result.StateChangedAtUtc}, {r.RecordedAtUtc})
            """, ct);

        if (write.Audit is { } audit)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_module_lifecycle_audit
                (account_id, module, request_key, revision, operation, previous_state, correlation_id, recorded_at_utc)
                VALUES ({scope.AccountId}, {module}, {requestKey}, {audit.Result.Revision}, {operation}, {audit.PreviousState}, {audit.CorrelationId}, {r.RecordedAtUtc})
                """, ct);
        }
    }

    private static string OperationName(ModuleLifecycleOperation operation) => operation switch
    {
        ModuleLifecycleOperation.Activate => "activate",
        ModuleLifecycleOperation.Reactivate => "reactivate",
        ModuleLifecycleOperation.Deactivate => "deactivate",
        _ => throw new ModuleLifecycleException(ModuleLifecycleDenial.ConflictingTransition)
    };

    private static ModuleLifecycleOperation ParseOperation(string operation) => operation switch
    {
        "activate" => ModuleLifecycleOperation.Activate,
        "reactivate" => ModuleLifecycleOperation.Reactivate,
        "deactivate" => ModuleLifecycleOperation.Deactivate,
        _ => throw new ModuleLifecycleException(ModuleLifecycleDenial.ConflictingTransition)
    };

    private static ModuleLifecycleResult ReceiptResult(
        string module, ModuleLifecycleOperation operation, long? expected, long revision, DateTimeOffset changed) =>
        operation switch
        {
            ModuleLifecycleOperation.Deactivate when revision == 0 =>
                new(module, 0, changed) { State = "neverActivated", NoTransitionOutcome = "neverActivated" },
            ModuleLifecycleOperation.Deactivate when expected.HasValue && revision == expected.Value =>
                new(module, revision, changed) { State = "inactive", NoTransitionOutcome = "alreadyInactive" },
            ModuleLifecycleOperation.Deactivate =>
                new(module, revision, changed) { State = "inactive" },
            _ => new(module, revision, changed) { State = "active" }
        };
}
