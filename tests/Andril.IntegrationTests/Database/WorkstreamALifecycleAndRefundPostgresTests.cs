using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Economy.Premium;
using Andril.IntegrationTests.Lifecycle;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Database;

[Collection("ControlledLifecyclePostgreSQL")]
public sealed class WorkstreamALifecycleAndRefundPostgresTests
{
    [LocalPostgresFact]
    public async Task CrossModuleActivation_SupportsExplicitSocialOptInOnLearningStarter_AndConcurrentDeactivationRevocation()
    {
        await using var fixture = await ControlledLifecycleDatabase.CreateAsync(age: 25, consent: true);
        await using var db = fixture.Open();
        var now = DateTimeOffset.UtcNow;

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({fixture.AccountId}, 'Active', 1, {now});
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc)
                VALUES ({fixture.AccountId}, 'learning', {now});
                """);
            await tx.CommitAsync();
        }

        var actor = new TestActor(fixture.Subject);
        var authority = new ActiveOwnerAuthority(fixture.Subject);
        var store = new PostgresModuleLifecycleRuntimeStore(db, actor, fixture.Authority, authority);
        var lifecycle = new OfflineModuleLifecycleService(store);

        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<ICurrentUser>(actor);
        services.AddSingleton<IOnboardingIdentity>(actor);
        var sp = services.BuildServiceProvider();

        var standing = new PostgresModuleHomeStandingAndLifecycleReader(sp, actor, actor);
        var learningSetup = new PostgresLearningSetupCompletionReader(sp, actor, actor);
        var accounts = new AccountRepository(db);
        var starterRepo = new StarterModuleRepository(db);
        var profileRepo = new PrivateProfileRepository(db);
        var profileService = new PrivateProfileService(actor, actor, accounts, profileRepo, fixture.Authority, TimeProvider.System);
        var admission = new ModuleHomeAdmissionService(
            actor, actor, accounts, starterRepo, profileRepo, fixture.Authority, TimeProvider.System, standing, learningSetup);

        // Activating social without explicit socialOptIn fails closed.
        var deniedWithoutOptIn = await Assert.ThrowsAsync<ModuleLifecycleException>(() =>
            lifecycle.ExecuteAsync(
                fixture.Subject,
                new(ModuleNames.Social, Guid.NewGuid(), false, null, ModuleLifecycleOperation.Activate, new(fixture.AccountId, ModuleNames.Social)),
                Guid.NewGuid(),
                CancellationToken.None));
        Assert.Equal(ModuleLifecycleDenial.InvalidOptIn, deniedWithoutOptIn.Denial);

        // Learning starter explicitly opts into Social via module lifecycle.
        var socialActivated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Social, Guid.NewGuid(), true, null, ModuleLifecycleOperation.Activate, new(fixture.AccountId, ModuleNames.Social)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("active", socialActivated.State);
        Assert.Equal(1, socialActivated.Revision);

        await profileService.CreateAsync(ModuleNames.Social, CancellationToken.None);
        await profileService.UpdateAsync(ModuleNames.Social, new("Social OptIn", null, "private"), CancellationToken.None);

        var admitted = await admission.EvaluateAsync(ModuleNames.Social, CancellationToken.None);
        Assert.True(admitted.Admitted);
        Assert.NotNull(admitted.ProfileId);

        // Hobbies still remains denied because neither starter nor lifecycle activates Hobbies yet.
        await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => profileService.GetAsync(ModuleNames.Hobbies, CancellationToken.None));

        // Activating Hobbies from the same account works cleanly, too.
        var hobbiesActivated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Hobbies, Guid.NewGuid(), false, null, ModuleLifecycleOperation.Activate, new(fixture.AccountId, ModuleNames.Hobbies)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("active", hobbiesActivated.State);

        await profileService.CreateAsync(ModuleNames.Hobbies, CancellationToken.None);
        await profileService.UpdateAsync(ModuleNames.Hobbies, new("Hobbies Side", "Field studies", "private"), CancellationToken.None);
        var hobbiesAdmitted = await admission.EvaluateAsync(ModuleNames.Hobbies, CancellationToken.None);
        Assert.True(hobbiesAdmitted.Admitted);

        // Deactivating Social immediately revokes Social profile access and Social Home admission.
        var deactivated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Social, Guid.NewGuid(), false, 1, ModuleLifecycleOperation.Deactivate, new(fixture.AccountId, ModuleNames.Social)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("inactive", deactivated.State);
        Assert.Equal(2, deactivated.Revision);

        await Assert.ThrowsAsync<ProfileAccessDeniedException>(() => profileService.GetAsync(ModuleNames.Social, CancellationToken.None));
        var deniedAfterDeactivate = await admission.EvaluateAsync(ModuleNames.Social, CancellationToken.None);
        Assert.False(deniedAfterDeactivate.Admitted);
        Assert.Equal("reactivate_module", deniedAfterDeactivate.NextStep);
    }

    [LocalPostgresFact]
    public async Task PremiumSubscriptionRefundAndChargeback_RevokeCoverageAndRecordReconciliationWithoutInventedCoinClawback()
    {
        await using var f = await Phase04FinancialPostgresTests.Fixture.Create();

        // Fulfill premium coverage purchase
        var premium = await f.Buy("learning-monthly");
        f.Adapter.Event = f.Event(premium);
        await f.With(s => s.AcceptProviderEventAsync("fixture-ok", f.Adapter));
        await f.With(s => s.FulfillAsync(f.A, premium.Id));

        var activeCoverage = await f.With(s => s.ReadCoverageAsync(f.A));
        Assert.Single(activeCoverage);

        // Verified refund on fulfilled subscription revokes coverage + cancellation flag and records ReconciliationRequired.
        f.Adapter.Event = f.Event(premium) with
        {
            EventId = "refund-premium-" + premium.Id,
            Outcome = PaymentOutcome.Refunded
        };
        var refundedPremium = await f.With(s => s.AcceptProviderEventAsync("fixture-refund", f.Adapter));
        Assert.Equal("Refunded", refundedPremium.Verification);
        Assert.Equal("ReconciliationRequired", refundedPremium.Fulfillment);
        Assert.Empty(await f.With(s => s.ReadCoverageAsync(f.A)));

        // Coin chargeback still preserves balance without invented clawback policy while recording reconciliation.
        var coins = await f.Buy("fixture-coins");
        f.Adapter.Event = f.Event(coins);
        await f.With(s => s.AcceptProviderEventAsync("fixture-ok-coins", f.Adapter));
        await f.With(s => s.FulfillAsync(f.A, coins.Id));
        Assert.Equal(100, await f.Balance(f.A));

        f.Adapter.Event = f.Event(coins) with
        {
            EventId = "chargeback-coins-" + coins.Id,
            Outcome = PaymentOutcome.Chargeback
        };
        var chargedBackCoins = await f.With(s => s.AcceptProviderEventAsync("fixture-cb", f.Adapter));
        Assert.Equal("Chargeback", chargedBackCoins.Verification);
        Assert.Equal("ReconciliationRequired", chargedBackCoins.Fulfillment);
        Assert.Equal(100, await f.Balance(f.A));

        var recon = await f.With(s => s.ReadReconciliationAsync(f.A));
        Assert.Equal(2, recon.Count);
        Assert.Contains(recon, r => r.ReferenceId == premium.Id && r.Reason == "verified_refunded");
        Assert.Contains(recon, r => r.ReferenceId == coins.Id && r.Reason == "verified_chargeback");
    }

    private sealed class TestActor(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public Guid? UserId => subject;
        public bool IsAuthenticated => true;
        public bool IsConfirmedFor(Guid value) => value == subject;
    }

    private sealed class ActiveOwnerAuthority(Guid subject) : IAccountOwnerLifecycleAuthority
    {
        private readonly Guid _version = Guid.NewGuid();

        public Task<AccountOwnerAuthority> ReadAsync(
            Guid callerSubject,
            Guid accountId,
            AccountOwnerOperation operation,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(callerSubject == subject
                ? new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Satisfied, _version, _version, true)
                : new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false));
        }
    }
}
