using Andril.API.Authorization.Hobbies;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Eligibility;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.IntegrationTests.Database;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Lifecycle;

[Collection("ControlledLifecyclePostgreSQL")]
public sealed class TrustedProfileTransactionExecutorPostgresTests
{
    [LocalPostgresFact]
    public async Task CanonicalExecutor_HobbiesCompletionAndLearningAdmission_EnforceStandingLifecycleAndPostAwaitRevalidation()
    {
        await using var fixture = await ControlledLifecycleDatabase.CreateAsync();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        var caller = new MutableCaller(fixture.Subject);
        await using var db = fixture.Open();

        var now = clock.GetUtcNow();
        await using (var setupTx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true), set_config('andril.account', {fixture.AccountId.ToString()}, true)");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({fixture.AccountId}, 'Active', 1, {now})
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc)
                VALUES ({fixture.AccountId}, 'hobbies', {now})
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({fixture.AccountId}, 'hobbies', 'active', 1, {now}, {now})
                """);
            await setupTx.CommitAsync();
        }

        var executor = new PostgresTrustedProfileTransactionExecutor(db, caller, caller, fixture.Authority, clock);
        var hobbiesCompletion = new HobbiesC04ProfileCompletionAuthority(executor, caller, caller, clock);
        var hobbiesReader = new AccountBackedHobbiesProfileAccessReader(
            caller, caller, new AccountRepository(db), executor, hobbiesCompletion, clock);
        var learningAdmission = new CanonicalLearningProfileAdmissionAuthority(executor, caller, caller, clock);

        // 1. Missing Hobbies profile reports private_profile_missing without auto-creating a row.
        var missing = await hobbiesCompletion.ReadCompletionAsync();
        Assert.False(missing.IsComplete);
        Assert.Equal("private_profile_missing", missing.BlockingDependency);
        Assert.Equal(0, await db.PrivateProfiles.CountAsync(p => p.AccountId == fixture.AccountId));

        // 2. Draft Hobbies profile without display name fails C04 completion & gallery profile resolution.
        var hobbiesProfile = PrivateModuleProfile.Create(fixture.AccountId, ModuleNames.Hobbies, now);
        db.PrivateProfiles.Add(hobbiesProfile);
        await db.SaveChangesAsync();

        var incomplete = await hobbiesCompletion.ReadCompletionAsync();
        Assert.False(incomplete.IsComplete);
        Assert.Equal("hobbies_display_name", incomplete.BlockingDependency);
        Assert.Null(await hobbiesReader.FindActiveOwnedHobbiesProfileIdAsync(fixture.AccountId));

        // 3. Completed C04 Hobbies profile satisfies completion & owned profile resolution.
        hobbiesProfile.SetDraftFields(new("Sierra Hiker", "Coastal trails", "private"));
        await db.SaveChangesAsync();

        var complete = await hobbiesCompletion.ReadCompletionAsync();
        Assert.True(complete.IsComplete);
        Assert.Null(complete.BlockingDependency);
        Assert.Equal(hobbiesProfile.Id, await hobbiesReader.FindActiveOwnedHobbiesProfileIdAsync(fixture.AccountId));

        // 4. Owner suspension denies Hobbies C04 completion & profile access immediately.
        await using (var suspendTx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT pg_advisory_xact_lock(hashtextextended({fixture.Subject.ToString()}, 0)),
                       set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_owner_states
                SET state = 'Suspended', revision = 2, changed_at_utc = {now.AddSeconds(1)}
                WHERE account_id = {fixture.AccountId}
                """);
            await suspendTx.CommitAsync();
        }
        await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => hobbiesCompletion.ReadCompletionAsync());
        Assert.Null(await hobbiesReader.FindActiveOwnedHobbiesProfileIdAsync(fixture.AccountId));

        // Restore Active standing and switch to Learning with an inactive lifecycle: must deny without activating.
        await using (var switchTx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_owner_states
                SET state = 'Active', revision = 3, changed_at_utc = {now.AddSeconds(2)}
                WHERE account_id = {fixture.AccountId}
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_starter_memberships
                SET module = 'learning'
                WHERE account_id = {fixture.AccountId}
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({fixture.AccountId}, 'learning', 'inactive', 1, {now}, {now.AddSeconds(2)})
                """);
            await switchTx.CommitAsync();
        }

        var inactiveLearning = await learningAdmission.EvaluateAdmissionAsync();
        Assert.False(inactiveLearning.Admitted);
        Assert.Equal("learning_admission_denied", inactiveLearning.BlockingReason);

        // Activate Learning lifecycle and seed completed Learning profile: admission succeeds.
        await using (var activateTx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_module_lifecycles
                SET state = 'active', revision = 2, state_changed_at_utc = {now.AddSeconds(3)}
                WHERE account_id = {fixture.AccountId} AND module = 'learning'
                """);
            await activateTx.CommitAsync();
        }
        var learningProfile = PrivateModuleProfile.Create(fixture.AccountId, ModuleNames.Learning, now);
        learningProfile.SetDraftFields(new("Study Partner", "Backend & systems", "private"));
        db.PrivateProfiles.Add(learningProfile);
        await db.SaveChangesAsync();

        var admittedLearning = await learningAdmission.EvaluateAdmissionAsync();
        Assert.True(admittedLearning.Admitted);
        Assert.Equal(learningProfile.Id, admittedLearning.ProfileId);

        var released = false;
        var ownedResult = await learningAdmission.WithAdmittedOwnerAsync<string>(
            (acc, prof, _) => Task.FromResult<string?>($"{acc}:{prof}"),
            release: (value, _) =>
            {
                released = value is not null;
                return Task.CompletedTask;
            });
        Assert.Equal($"{fixture.AccountId}:{learningProfile.Id}", ownedResult);
        Assert.True(released);

        // 5. Caller revocation during access work withholds buffered release callback and aborts commit.
        released = false;
        var deniedDuringAwait = await learningAdmission.WithAdmittedOwnerAsync<string>(
            (acc, prof, _) =>
            {
                caller.UserId = Guid.NewGuid();
                return Task.FromResult<string?>($"{acc}:{prof}");
            },
            release: (_, _) =>
            {
                released = true;
                return Task.CompletedTask;
            });
        Assert.Null(deniedDuringAwait);
        Assert.False(released);
        caller.UserId = fixture.Subject;

        // 6. Transaction row lock fences concurrent lifecycle deactivation until commit, then next admission denies.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerTask = learningAdmission.WithAdmittedOwnerAsync<string>(async (acc, prof, ct) =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct);
            return $"{acc}:{prof}";
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using var concurrentDb = fixture.Open();
        await using var deactivateTx = await concurrentDb.Database.BeginTransactionAsync();
        await concurrentDb.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                   set_config('andril.account', {fixture.AccountId.ToString()}, true),
                   set_config('andril.module', 'learning', true)
            """);
        var deactivateTask = concurrentDb.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE andril_identity.account_module_lifecycles
            SET state = 'inactive', revision = 3, state_changed_at_utc = {now.AddSeconds(5)}
            WHERE account_id = {fixture.AccountId} AND module = 'learning'
            """);

        await Task.Delay(150);
        Assert.False(deactivateTask.IsCompleted);
        resume.TrySetResult();

        Assert.Equal($"{fixture.AccountId}:{learningProfile.Id}", await readerTask);
        Assert.Equal(1, await deactivateTask);
        await deactivateTx.CommitAsync();
        Assert.False((await learningAdmission.EvaluateAdmissionAsync()).Admitted);
    }

    private sealed class MutableCaller(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public Guid? UserId { get; set; } = subject;
        public bool IsAuthenticated => UserId is { } id && id != Guid.Empty;
        public bool IsConfirmedFor(Guid requestedSubject) => requestedSubject == subject && UserId == subject;
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
