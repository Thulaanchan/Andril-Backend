using System.Net;
using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Common.Interfaces;
using Andril.Economy.VirtualGifts;
using Andril.Economy.Wallet;
using Andril.Persistence.Accounts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.ProfilePhotoProcessor;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Extensions;

internal sealed class LiveAccountOwnerLifecycleAuthority(
    ICurrentUser user,
    IOnboardingIdentity confirmed,
    IHttpContextAccessor accessor,
    IProviderCurrentSessionReader? provider = null) : IAccountOwnerLifecycleAuthority
{
    public async Task<AccountOwnerAuthority> ReadAsync(Guid subject, Guid account, AccountOwnerOperation operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (subject == Guid.Empty || account == Guid.Empty || !user.IsAuthenticated
            || user.UserId != subject || !confirmed.IsConfirmedFor(subject))
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        var context = accessor.HttpContext;
        var sessionIdClaim = context?.User.FindFirst("session_id")?.Value;
        Guid session = Guid.TryParse(sessionIdClaim, out var s) ? s : Guid.Empty;

        if (session != Guid.Empty && provider is not null)
        {
            var upstream = await provider.ReadAsync(subject, session, ct);
            if (!upstream.Valid || upstream.Subject != subject || upstream.Session != session)
                return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);
        }

        var version = session != Guid.Empty ? session : Guid.NewGuid();
        return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Satisfied, version, version, true);
    }
}

internal static class ControlledQaCombinedHostExtensions
{
    internal static bool IsCombinedHostEnabled(IConfiguration configuration, bool isDevelopment) =>
        isDevelopment && bool.TryParse(configuration["ControlledQa:CombinedHost"], out var enabled) && enabled;

    internal static IServiceCollection AddControlledQaCombinedHost(
        this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        if (!IsCombinedHostEnabled(configuration, isDevelopment)) return services;

        services.AddHttpContextAccessor();

        // 1. Virtual gifts & catalogue
        services.AddSingleton<IVirtualGiftCatalog, ConfiguredVirtualGiftCatalog>();

        // 2. Photo processor with approved inspection under P48
        services.AddSingleton<IProfileImageInspector>(_ => new ProfileImageNormalizer(isApproved: true));

        // 3. Live Account Owner Lifecycle Authority & Store
        services.AddScoped<LiveAccountOwnerLifecycleAuthority>();
        services.AddAccountOwnerLifecycle(sp => sp.GetRequiredService<LiveAccountOwnerLifecycleAuthority>());

        // 4. Full Phase 4 Financial API dependencies
        if (MainApplicationWalletReadExtensions.HasLocalWalletDatabaseConfiguration(configuration)
            && PostgresProviderCurrentSessionReader.IsConfigured(configuration, isDevelopment))
        {
            services.AddScoped<IProviderCurrentSessionReader, PostgresProviderCurrentSessionReader>();
            services.AddScoped<IWalletAccountResolver, ReadonlyFinancialAccountResolver>();
            services.AddScoped<IApprovedFinancialCatalogue, ApprovedFinancialCatalogue>();
            services.AddScoped<IApprovedUpgradeBilling, ApprovedImmediateUpgradeBilling>();
            services.AddScoped<IApprovedRenewalEvidence, ApprovedRenewalEvidence>();
            services.AddScoped<IPhase04PaymentAdapter>(_ => new DevelopmentMockPaymentAdapter(isDevelopment));
            services.AddScoped<LiveFinancialAuthority>();

            services.AddPhase04Finance(
                sp => sp.GetRequiredService<LiveFinancialAuthority>(),
                sp => sp.GetRequiredService<IApprovedFinancialCatalogue>(),
                sp => sp.GetRequiredService<IPhase04PaymentAdapter>());
        }

        return services;
    }

    internal static void MapControlledQaCombinedHost(this WebApplication app)
    {
        if (!IsCombinedHostEnabled(app.Configuration, app.Environment.IsDevelopment())) return;

        // 1. Map Lifecycle (4 operations)
        app.MapAccountOwnerLifecycle();

        // 2. Map Full Finance (14 operations)
        app.MapPhase04Finance();

        // 3. Map Newly Integrated Dormant Operations (12 operations)
        var accountGroup = app.MapGroup("/api/v1/account").RequireAuthorization();

        // Location endpoints (4 operations)
        accountGroup.MapGet("/locations", () => Results.Ok(ApprovedLocationsCatalog.GetApprovedLocations()))
            .AllowAnonymous()
            .Produces<IReadOnlyList<ApprovedLocationItem>>()
            .WithTags("M2 Location QA")
            .WithSummary("Approved global and module location catalogue");

        accountGroup.MapGet("/profiles/{module}/location", async (
            string module,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IProfileLocationRepository locationRepo,
            CancellationToken ct) =>
        {
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var loc = await locationRepo.GetByProfileIdAsync(profile.ProfileId, ct);
                if (loc is null) return Results.NotFound();
                CheckScope(loc, profile.ProfileId, account.AccountId, normModule);
                return Results.Ok(new ProfileLocationDto(loc.ProfileId, loc.Module, loc.City, loc.Region, loc.UpdatedAtUtc));
            }, ct);
        }).Produces<ProfileLocationDto>().ProducesProblem(401).ProducesProblem(404)
          .WithTags("M2 Location QA");

        accountGroup.MapPut("/profiles/{module}/location", async (
            string module,
            UpdateProfileLocationRequest request,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IProfileLocationRepository locationRepo,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            if (string.IsNullOrWhiteSpace(request?.City) || !ApprovedLocationsCatalog.IsValidLocation(request.City))
                throw new ProfileValidationException();

            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var existing = await locationRepo.GetByProfileIdAsync(profile.ProfileId, ct);
                if (existing is not null) CheckScope(existing, profile.ProfileId, account.AccountId, normModule);
                var now = clock.GetUtcNow();
                var record = existing ?? ProfileLocationRecord.Create(profile.ProfileId, account.AccountId, normModule, request.City, request.Region, now);
                if (existing is not null) record.Update(request.City, request.Region, now);
                var saved = await locationRepo.UpsertAsync(record, ct);
                CheckScope(saved, profile.ProfileId, account.AccountId, normModule);
                return Results.Ok(new ProfileLocationDto(saved.ProfileId, saved.Module, saved.City, saved.Region, saved.UpdatedAtUtc));
            }, ct);
        }).Produces<ProfileLocationDto>().ProducesProblem(400).ProducesProblem(401)
          .WithTags("M2 Location QA");

        accountGroup.MapDelete("/profiles/{module}/location", async (
            string module,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IProfileLocationRepository locationRepo,
            CancellationToken ct) =>
        {
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var existing = await locationRepo.GetByProfileIdAsync(profile.ProfileId, ct);
                if (existing is not null)
                {
                    CheckScope(existing, profile.ProfileId, account.AccountId, normModule);
                    await locationRepo.DeleteByProfileIdAsync(profile.ProfileId, ct);
                }
                return Results.NoContent();
            }, ct);
        }).Produces(204).ProducesProblem(401)
          .WithTags("M2 Location QA");

        // Privacy endpoints (2 operations)
        accountGroup.MapGet("/privacy", async (IUserPrivacySettingsService privacy, CancellationToken ct) =>
            Results.Ok(await privacy.GetMyPrivacySettingsAsync(ct)))
            .Produces<UserPrivacySettingsDto>().ProducesProblem(401).ProducesProblem(404)
            .WithTags("M2 Privacy QA");

        accountGroup.MapPut("/privacy", async (UpdatePrivacySettingsRequest request, IUserPrivacySettingsService privacy, CancellationToken ct) =>
            Results.Ok(await privacy.UpdateMyPrivacySettingsAsync(request, ct)))
            .Produces<UserPrivacySettingsDto>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(404)
            .WithTags("M2 Privacy QA");

        // Display Name Availability (1 operation)
        accountGroup.MapGet("/profiles/{module}/display-name/availability", async (
            string module, string? name, IDisplayNameAvailabilityService availability, CancellationToken ct) =>
            Results.Ok(await availability.CheckAvailabilityAsync(module, name, ct)))
            .Produces<DisplayNameAvailabilityResponse>().ProducesProblem(400).ProducesProblem(401)
            .WithTags("M2 Profile QA");

        // Module Welcome (2 operations)
        accountGroup.MapGet("/welcome/{module}", async (string module, IModuleWelcomeService welcome, CancellationToken ct) =>
            Results.Ok(await welcome.GetWelcomeStatusAsync(module, ct)))
            .Produces<ModuleWelcomeStatusDto>().ProducesProblem(400).ProducesProblem(401)
            .WithTags("M2 Welcome QA");

        accountGroup.MapPost("/welcome/{module}/get-started", async (
            string module, ModuleWelcomeGetStartedRequest? request, IModuleWelcomeService welcome, CancellationToken ct) =>
            Results.Ok(await welcome.GetStartedAsync(module, request, ct)))
            .Produces<ModuleWelcomeGetStartedResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .WithTags("M2 Welcome QA");

        // Profile Setup (2 operations)
        accountGroup.MapGet("/profiles/{module}/setup-status", async (string module, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.GetSetupStatusAsync(module, ct)))
            .Produces<ProfileSetupStatusDto>().ProducesProblem(401)
            .WithTags("M2 Setup QA");

        accountGroup.MapPost("/profiles/{module}/submit", async (string module, ProfileSetupSubmissionRequest request, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.SubmitProfileAsync(module, request, ct)))
            .Produces<ProfileSetupSubmissionResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .WithTags("M2 Setup QA");

        // Virtual Gift Catalogue (1 operation, legacy send excluded)
        app.MapGet("/api/v1/economy/gifts/catalog", (IVirtualGiftCatalog catalog) =>
            Results.Ok(catalog.GetAllActiveGifts()))
            .AllowAnonymous()
            .Produces<IReadOnlyList<VirtualGift>>()
            .WithTags("M2 Economy QA")
            .WithSummary("Virtual gift item catalogue with server-authoritative coin costs");
    }

    private static string ValidateModule(string module)
    {
        if (!ModuleNames.IsValid(module)) throw new ProfileValidationException();
        return module.Trim().ToLowerInvariant();
    }

    private static void CheckScope(ProfileLocationRecord record, Guid profileId, Guid accountId, string module)
    {
        if (record.ProfileId != profileId || record.AccountId != accountId || record.Module != module)
            throw new ProfileAccessDeniedException();
    }
}
