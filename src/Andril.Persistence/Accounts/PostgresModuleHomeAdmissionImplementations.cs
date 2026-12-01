using System.Data;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.Persistence.Accounts;

internal sealed class PostgresModuleHomeStandingAndLifecycleReader(
    IServiceProvider services,
    ICurrentUser user,
    IOnboardingIdentity identity) : IModuleHomeStandingAndLifecycleReader
{
    public async Task<ModuleHomeStandingResult> ReadStandingAndLifecycleAsync(
        Guid accountId,
        string module,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (accountId == Guid.Empty || !ModuleNames.IsValid(module))
            return new(false, false, "module_prerequisites_denied", "profile_setup");

        if (!user.IsAuthenticated || user.UserId is not Guid subject || subject == Guid.Empty)
            throw new AccountAuthenticationRequiredException();
        if (!identity.IsConfirmedFor(subject))
            throw new OnboardingDependencyException();

        var db = services.GetRequiredService<AccountsDbContext>();
        if (db.Database.CurrentTransaction is not null)
            throw new AccountStoreUnavailableException();

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            var subjectText = subject.ToString();
            var accountText = accountId.ToString();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {subjectText}, true),
                       set_config('andril.account', {accountText}, true),
                       set_config('andril.module', {module}, true)
                """, cancellationToken);

            var ownerState = await db.Database.SqlQuery<string>($"""
                SELECT state AS "Value"
                FROM andril_identity.account_owner_states
                WHERE account_id = {accountId}
                FOR SHARE
                """).SingleOrDefaultAsync(cancellationToken);

            if (!string.Equals(ownerState, "Active", StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return new(false, false, "account_standing_restricted", "account_restricted");
            }

            var lifecycle = await db.Set<ModuleLifecycleRow>().FromSqlInterpolated($"""
                SELECT * FROM andril_identity.account_module_lifecycles
                WHERE account_id = {accountId} AND module = {module}
                FOR SHARE
                """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);

            await tx.RollbackAsync(cancellationToken);

            if (lifecycle is null)
                return new(true, false, "module_lifecycle_inactive", "activate_module", 0);

            if (!string.Equals(lifecycle.State, "active", StringComparison.Ordinal) || lifecycle.Revision <= 0)
                return new(true, false, "module_lifecycle_inactive", "reactivate_module", lifecycle.Revision);

            return new(true, true, null, null, lifecycle.Revision);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            throw new AccountStoreUnavailableException();
        }
    }
}

internal sealed class PostgresLearningSetupCompletionReader(
    IServiceProvider services,
    ICurrentUser user,
    IOnboardingIdentity identity) : ILearningSetupCompletionReader
{
    public async Task<ProfileCompletionStatus> EvaluateSetupAsync(
        Guid accountId,
        Guid profileId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (accountId == Guid.Empty || profileId == Guid.Empty)
            return new("learning_setup_incomplete");

        if (!user.IsAuthenticated || user.UserId is not Guid subject || subject == Guid.Empty)
            throw new AccountAuthenticationRequiredException();
        if (!identity.IsConfirmedFor(subject))
            throw new OnboardingDependencyException();

        var db = services.GetRequiredService<AccountsDbContext>();
        var ownTransaction = db.Database.CurrentTransaction is null;
        if (!ownTransaction && db.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            return new("learning_setup_unavailable");

        try
        {
            await using var tx = ownTransaction
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                : null;

            var subjectText = subject.ToString();
            var accountText = accountId.ToString();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {subjectText}, true),
                       set_config('andril.account', {accountText}, true),
                       set_config('andril.module', 'learning', true)
                """, cancellationToken);

            await using var learningDb = new LearningDbContext(
                new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
            var activeTx = tx ?? db.Database.CurrentTransaction!;
            await learningDb.Database.UseTransactionAsync(activeTx.GetDbTransaction(), cancellationToken);

            var read = await new IsolatedLearningPreferencesStore(learningDb)
                .ReadUnderTransactionAsync(new(accountId, profileId), cancellationToken);
            if (read.State != LearningSetupReadState.Available || read.Snapshot is null)
            {
                if (tx is not null) await tx.RollbackAsync(cancellationToken);
                return new("learning_setup_incomplete");
            }

            var snapshot = read.Snapshot;
            if (snapshot.Scope.AccountId != accountId || snapshot.Scope.LearningProfileId != profileId)
            {
                if (tx is not null) await tx.RollbackAsync(cancellationToken);
                return new("learning_setup_unavailable");
            }

            if (!snapshot.Selections.Any(x => x.Kind == LearningSkillSelectionKind.Learning) || snapshot.Goals.Count == 0)
            {
                if (tx is not null) await tx.RollbackAsync(cancellationToken);
                return new("learning_setup_incomplete");
            }

            var catalogue = await LearningCataloguePersistence.ReadForTransaction(learningDb, cancellationToken);
            if (catalogue.Outcome != LearningCatalogueOutcome.Available || catalogue.Publication is null)
            {
                if (tx is not null) await tx.RollbackAsync(cancellationToken);
                return new("learning_setup_unavailable");
            }

            var eligible = false;
            var facts = catalogue.Publication.Eligibility();
            foreach (var selection in snapshot.Selections.Where(x => x.Kind == LearningSkillSelectionKind.Learning))
            {
                try
                {
                    facts.ValidateNewSelections([], [selection.SkillId]);
                    eligible = true;
                    break;
                }
                catch (ArgumentException)
                {
                    // Historical retired skills do not grant Home admission.
                }
            }

            if (tx is not null) await tx.RollbackAsync(cancellationToken);
            return eligible && snapshot.Goals.Count > 0
                ? new(null, true)
                : new("learning_setup_incomplete");
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            return new("learning_setup_unavailable");
        }
    }
}
