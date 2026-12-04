using System.Text.Json;
using Andril.API.Controllers.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.IntegrationTests.Lifecycle;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Database;

[Collection("ControlledLifecyclePostgreSQL")]
public sealed class ThreeModuleHomeAdmissionPostgresTests
{
    [LocalPostgresFact]
    public async Task LearningHomeAdmission_RequiresActiveStandingLifecycleCatalogueSkillAndGoal()
    {
        await using var basis = await LearningPrivateCvRuntimePostgresTests.Fixture.Create();
        var catOptions = new DbContextOptionsBuilder<LearningCatalogueDbContext>()
            .UseNpgsql(basis.Groups.Database.ConnectionString).Options;
        await using (var cat = new LearningCatalogueDbContext(catOptions))
            await cat.Database.MigrateAsync();

        var actor = await basis.Groups.SeedAsync("learning");
        await using var db = basis.Groups.Database.OpenAccounts();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {actor.Subject.ToString()}, true),
                       set_config('andril.account', {actor.Account.ToString()}, true),
                       set_config('andril.module', 'learning', true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({actor.Account}, 'Active', 1, CURRENT_TIMESTAMP);
                UPDATE andril_identity.private_module_profiles
                SET display_name = 'Learning Owner', bio = 'Distributed backend systems', visibility = 'private'
                WHERE id = {actor.Profile} AND account_id = {actor.Account} AND module = 'learning';
                """);
            await tx.CommitAsync();
        }

        var (onboarding, admission, controller) = Compose(db, actor, new LearningPrivateCvRuntimePostgresTests.Policies());

        // Missing setup + catalogue must stay denied.
        var initialStatus = await onboarding.GetAsync();
        Assert.False(initialStatus.OnboardingComplete);
        Assert.False(initialStatus.ModuleHomeAuthorized);
        Assert.Equal("learning_setup_incomplete", initialStatus.BlockingDependency);
        var initialDecision = await admission.EvaluateAsync(ModuleNames.Learning);
        Assert.False(initialDecision.Admitted);

        // Publish approved catalogue + seed active Learning skill selection and personal goal.
        var categoryId = Guid.NewGuid();
        var skillId = Guid.NewGuid();
        var pub = new LearningCataloguePublication(
            Guid.NewGuid(),
            "SYNTHETIC-APPROVAL",
            [new LearningCatalogueCategory(categoryId, "Architecture")],
            [new LearningCatalogueSkill(skillId, categoryId, "Systems Design", true, LearningSkillCatalogueStatus.Active)]);
        var publisher = LearningCataloguePersistence.CreatePublisher(catOptions, new PermitAllCurationAuthority());
        Assert.Equal(LearningCatalogueOutcome.Available, await publisher.PublishAsync(Guid.NewGuid(), null, pub));

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await LearningPrivateCvRuntimePostgresTests.Fixture.Bind(db, actor);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_learning.learning_skill_selections (id, learning_profile_id, module, skill_id, kind)
                VALUES ({Guid.NewGuid()}, {actor.Profile}, 'learning', {skillId}, 2);
                INSERT INTO andril_learning.learning_personal_goals (id, learning_profile_id, module, text)
                VALUES ({Guid.NewGuid()}, {actor.Profile}, 'learning', 'Ship verified backend');
                """);
            await tx.CommitAsync();
        }

        var readyStatus = await onboarding.GetAsync();
        Assert.True(readyStatus.Progress.PrivateProfileComplete);
        Assert.True(readyStatus.OnboardingComplete);
        Assert.True(readyStatus.ModuleHomeAuthorized);
        Assert.Null(readyStatus.BlockingDependency);

        var actionResult = await controller.GetModuleAdmission(ModuleNames.Learning, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var payload = Assert.IsType<ModuleHomeAdmissionResponse>(okResult.Value);
        Assert.True(payload.Admitted);
        Assert.True(payload.ModuleHomeAuthorized);
        Assert.True(payload.OnboardingComplete);
        Assert.Null(payload.BlockingDependency);
        var serialized = JsonSerializer.Serialize(payload);
        Assert.DoesNotContain(actor.Account.ToString(), serialized);
        Assert.DoesNotContain(actor.Profile.ToString(), serialized);

        // Cross-module denial (`hobbies` never activated).
        var crossModule = await admission.EvaluateAsync(ModuleNames.Hobbies);
        Assert.False(crossModule.Admitted);

        // Retiring the only active skill revokes admission.
        var retired = new LearningCataloguePublication(
            Guid.NewGuid(),
            "SYNTHETIC-RETIRE",
            [new LearningCatalogueCategory(categoryId, "Architecture")],
            [new LearningCatalogueSkill(skillId, categoryId, "Systems Design", true, LearningSkillCatalogueStatus.Retired)]);
        Assert.Equal(LearningCatalogueOutcome.Available, await publisher.PublishAsync(Guid.NewGuid(), pub.Revision, retired));

        var afterRetire = await admission.EvaluateAsync(ModuleNames.Learning);
        Assert.False(afterRetire.Admitted);
        Assert.Equal("learning_setup_incomplete", afterRetire.BlockingDependency);

        // Suspended owner standing fails closed.
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await LearningPrivateCvRuntimePostgresTests.Fixture.Bind(db, actor);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_owner_states
                SET state = 'Suspended', revision = 2, changed_at_utc = CURRENT_TIMESTAMP
                WHERE account_id = {actor.Account};
                """);
            await tx.CommitAsync();
        }
        var suspended = await admission.EvaluateAsync(ModuleNames.Learning);
        Assert.False(suspended.Admitted);
        Assert.Equal("account_standing_restricted", suspended.BlockingDependency);
    }

    [LocalPostgresFact]
    public async Task HobbiesC04HomeAdmission_RequiresStandingLifecycleAndProfileWithoutUnrelatedHobbiesActivity()
    {
        await using var fixture = await ControlledLifecycleDatabase.CreateAsync();
        await using var db = fixture.Open();
        var caller = new MutableActor(fixture.Subject);
        var now = DateTimeOffset.UtcNow;

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true),
                       set_config('andril.module', 'hobbies', true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({fixture.AccountId}, 'Active', 1, {now});
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc)
                VALUES ({fixture.AccountId}, 'hobbies', {now});
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({fixture.AccountId}, 'hobbies', 'active', 1, {now}, {now});
                """);
            await tx.CommitAsync();
        }

        var (onboarding, admission, _) = Compose(db, caller, fixture.Authority);

        var missing = await onboarding.GetAsync();
        Assert.False(missing.ModuleHomeAuthorized);
        Assert.Equal("private_profile_missing", missing.BlockingDependency);

        var profile = PrivateModuleProfile.Create(fixture.AccountId, ModuleNames.Hobbies, now);
        db.PrivateProfiles.Add(profile);
        await db.SaveChangesAsync();

        var draft = await onboarding.GetAsync();
        Assert.False(draft.ModuleHomeAuthorized);
        Assert.Equal("hobbies_display_name", draft.BlockingDependency);

        // Complete C04 fields without creating any Gallery, Map, Club, or Flight Points tables/rows.
        profile.SetDraftFields(new("Trail Explorer", "Coastal field notes", "private"));
        await db.SaveChangesAsync();

        var authorized = await onboarding.GetAsync();
        Assert.True(authorized.Progress.PrivateProfileComplete);
        Assert.True(authorized.OnboardingComplete);
        Assert.True(authorized.ModuleHomeAuthorized);
        Assert.Null(authorized.BlockingDependency);

        var decision = await admission.EvaluateAsync(ModuleNames.Hobbies);
        Assert.True(decision.Admitted);
        Assert.Equal(fixture.AccountId, decision.AccountId);
        Assert.Equal(profile.Id, decision.ProfileId);

        // Deactivate lifecycle -> denied immediately.
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true),
                       set_config('andril.module', 'hobbies', true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_module_lifecycles
                SET state = 'inactive', revision = 2, state_changed_at_utc = {now.AddSeconds(1)}
                WHERE account_id = {fixture.AccountId} AND module = 'hobbies';
                """);
            await tx.CommitAsync();
        }
        var inactive = await onboarding.GetAsync();
        Assert.False(inactive.ModuleHomeAuthorized);
        Assert.Equal("reactivate_module", inactive.NextStep);
        Assert.False((await admission.EvaluateAsync(ModuleNames.Hobbies)).Admitted);
    }

    [LocalPostgresFact]
    public async Task SocialHomeAdmission_RequiresAdultAgeOptInPoliciesStandingLifecycleWithoutQuestionnaire()
    {
        await using var adult = await ControlledLifecycleDatabase.CreateAsync(age: 25, consent: true);
        await using var adultDb = adult.Open();
        var adultCaller = new MutableActor(adult.Subject);
        var now = DateTimeOffset.UtcNow;

        await using (var tx = await adultDb.Database.BeginTransactionAsync())
        {
            await adultDb.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {adult.Subject.ToString()}, true),
                       set_config('andril.account', {adult.AccountId.ToString()}, true),
                       set_config('andril.module', 'social', true)
                """);
            await adultDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({adult.AccountId}, 'Active', 1, {now});
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc, social_opt_in_at_utc)
                VALUES ({adult.AccountId}, 'social', {now}, {now});
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({adult.AccountId}, 'social', 'active', 1, {now}, {now});
                """);
            await tx.CommitAsync();
        }

        var profile = PrivateModuleProfile.Create(adult.AccountId, ModuleNames.Social, now);
        profile.SetDraftFields(new("Social Owner", null, "private"));
        adultDb.PrivateProfiles.Add(profile);
        await adultDb.SaveChangesAsync();

        var (onboarding, admission, _) = Compose(adultDb, adultCaller, adult.Authority);
        var status = await onboarding.GetAsync();
        Assert.True(status.OnboardingComplete);
        Assert.True(status.ModuleHomeAuthorized);
        Assert.Null(status.BlockingDependency);

        var decision = await admission.EvaluateAsync(ModuleNames.Social);
        Assert.True(decision.Admitted);
        Assert.Equal(profile.Id, decision.ProfileId);

        // Unconfirmed subject fails closed.
        adultCaller.Confirmed = false;
        await Assert.ThrowsAsync<OnboardingDependencyException>(() => admission.EvaluateAsync(ModuleNames.Social));
        adultCaller.Confirmed = true;

        // Underage (<18) fails closed even if demographics exist.
        await using var minor = await ControlledLifecycleDatabase.CreateAsync(age: 17, consent: true);
        await using var minorDb = minor.Open();
        var minorCaller = new MutableActor(minor.Subject);
        await using (var tx = await minorDb.Database.BeginTransactionAsync())
        {
            await minorDb.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {minor.Subject.ToString()}, true),
                       set_config('andril.account', {minor.AccountId.ToString()}, true),
                       set_config('andril.module', 'social', true)
                """);
            await minorDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({minor.AccountId}, 'Active', 1, {now});
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc, social_opt_in_at_utc)
                VALUES ({minor.AccountId}, 'social', {now}, {now});
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({minor.AccountId}, 'social', 'active', 1, {now}, {now});
                """);
            await tx.CommitAsync();
        }
        var (minorOnboarding, minorAdmission, _) = Compose(minorDb, minorCaller, minor.Authority);
        var minorStatus = await minorOnboarding.GetAsync();
        Assert.False(minorStatus.ModuleHomeAuthorized);
        Assert.Equal("age_ineligible", minorStatus.NextStep);
        Assert.False((await minorAdmission.EvaluateAsync(ModuleNames.Social)).Admitted);
    }

    private static (OnboardingStatusService Onboarding, ModuleHomeAdmissionService Admission, OnboardingController Controller) Compose<TUser>(
        AccountsDbContext db,
        TUser user,
        IPolicyCatalogProvider catalog)
        where TUser : class, ICurrentUser, IOnboardingIdentity
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<ICurrentUser>(user);
        services.AddSingleton<IOnboardingIdentity>(user);
        var provider = services.BuildServiceProvider();

        var standing = new PostgresModuleHomeStandingAndLifecycleReader(provider, user, user);
        var learningSetup = new PostgresLearningSetupCompletionReader(provider, user, user);
        var accounts = new AccountRepository(db);
        var starterRepo = new StarterModuleRepository(db);
        var starter = new Andril.Common.Accounts.StarterModules.StarterModuleService(user, accounts, starterRepo, catalog, TimeProvider.System);
        var profileRepo = new PrivateProfileRepository(db);
        var profileService = new PrivateProfileService(user, user, accounts, profileRepo, catalog, TimeProvider.System);
        var completionReader = new PrivateProfileCompletionReader(profileService, learningSetup, accounts, user);
        var onboarding = new OnboardingStatusService(user, user, accounts, starter, completionReader, standing);

        var admission = new ModuleHomeAdmissionService(
            user, user, accounts, starterRepo, profileRepo, catalog, TimeProvider.System, standing, learningSetup);
        var controller = new OnboardingController(onboarding, admission)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (onboarding, admission, controller);
    }

    private sealed class MutableActor(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public bool Confirmed { get; set; } = true;
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
        public bool IsConfirmedFor(Guid value) => Confirmed && value == subject;
    }

    private sealed class PermitAllCurationAuthority : ILearningCatalogueCurationAuthority
    {
        public Task<LearningCatalogueOutcome> WithAuthorizedPublicationAsync(
            Guid operationId,
            LearningCataloguePublication publication,
            Func<CancellationToken, Task<LearningCatalogueOutcome>> action,
            CancellationToken cancellationToken = default) => action(cancellationToken);
    }
}
