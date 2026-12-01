using System.Collections.Concurrent;
using System.Globalization;
using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Economy.VirtualGifts;
using Andril.Economy.Wallet;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Extensions;

internal sealed class LiveAccountOwnerLifecycleAuthority(
    ICurrentUser user,
    IOnboardingIdentity confirmed,
    IHttpContextAccessor accessor,
    IProviderCurrentSessionReader? provider = null,
    TimeProvider? clock = null) : IAccountOwnerLifecycleAuthority
{
    public async Task<AccountOwnerAuthority> ReadAsync(Guid subject, Guid account, AccountOwnerOperation operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (subject == Guid.Empty || account == Guid.Empty || !user.IsAuthenticated
            || user.UserId != subject || !confirmed.IsConfirmedFor(subject))
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        // Mandatory current-session authority fails closed if IProviderCurrentSessionReader is unavailable.
        if (provider is null)
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        var context = accessor.HttpContext;
        if (context is null)
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        var sessions = context.User.FindAll("session_id").ToArray();
        if (sessions.Length != 1 || !Guid.TryParse(sessions[0].Value, out var session) || session == Guid.Empty)
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var expirations = context.User.FindAll("exp").ToArray();
        if (expirations.Length > 1)
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);
        if (expirations.Length == 1)
        {
            if (!long.TryParse(expirations[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

            DateTimeOffset tokenExpiry;
            try { tokenExpiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
            catch (ArgumentOutOfRangeException)
            {
                return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);
            }

            if (tokenExpiry <= now)
                return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);
        }

        var upstream = await provider.ReadAsync(subject, session, ct);
        if (!upstream.Valid || upstream.Subject != subject || upstream.Session != session
            || (upstream.ValidUntil is { } until && until <= now)
            || string.IsNullOrWhiteSpace(upstream.Checkpoint))
            return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false);

        return new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Satisfied, session, session, true);
    }
}

internal sealed class ControlledQaSlotPhotoBuffer
{
    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

    public void Store(string objectKey, byte[] bytes) => _objects[objectKey] = bytes;

    public bool TryGet(string objectKey, out byte[] bytes) => _objects.TryGetValue(objectKey, out bytes!);

    public void Remove(string objectKey) => _objects.TryRemove(objectKey, out _);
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

        // 1. Virtual gifts catalogue & QA slot byte store
        services.TryAddSingleton<IVirtualGiftCatalog, ConfiguredVirtualGiftCatalog>();
        services.TryAddSingleton<ControlledQaSlotPhotoBuffer>();

        // 2. Default photo inspector fails closed when no approved processor/license is supplied
        services.TryAddSingleton<IProfileImageInspector, UnavailableProfilePhotos>();

        // 3. Live Account Owner Lifecycle Authority & Store
        services.AddScoped<LiveAccountOwnerLifecycleAuthority>();
        services.AddAccountOwnerLifecycle(sp => sp.GetRequiredService<LiveAccountOwnerLifecycleAuthority>());

        // 4. Full Phase 4 Financial API dependencies
        if (MainApplicationWalletReadExtensions.HasLocalWalletDatabaseConfiguration(configuration)
            && PostgresProviderCurrentSessionReader.IsConfigured(configuration, isDevelopment))
        {
            if (!services.Any(s => s.ServiceType == typeof(EconomyDbContext)))
            {
                services.AddWalletReadPersistence(configuration);
            }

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

        // 3. Map Newly Integrated Dormant Operations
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

        // Profile Setup (2 operations + compatibility aliases)
        accountGroup.MapGet("/profiles/{module}/setup-status", async (string module, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.GetSetupStatusAsync(module, ct)))
            .Produces<ProfileSetupStatusDto>().ProducesProblem(401)
            .WithTags("M2 Setup QA");

        accountGroup.MapGet("/profiles/{module}/setup", async (string module, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.GetSetupStatusAsync(module, ct)))
            .Produces<ProfileSetupStatusDto>().ProducesProblem(401)
            .WithTags("M2 Setup QA");

        accountGroup.MapPost("/profiles/{module}/submit", async (string module, ProfileSetupSubmissionRequest request, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.SubmitProfileAsync(module, request, ct)))
            .Produces<ProfileSetupSubmissionResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .WithTags("M2 Setup QA");

        accountGroup.MapPost("/profiles/{module}/setup", async (string module, ProfileSetupSubmissionRequest request, IProfileSetupService setup, CancellationToken ct) =>
            Results.Ok(await setup.SubmitProfileAsync(module, request, ct)))
            .Produces<ProfileSetupSubmissionResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(409)
            .WithTags("M2 Setup QA");

        // Additional Profile Photos (5 operations: R30-30 to R30-34)
        accountGroup.MapGet("/profiles/{module}/photos/additional", async (
            string module,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository photosRepo,
            CancellationToken ct) =>
        {
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var existing = await photosRepo.GetByProfileIdAsync(profile.ProfileId, ct);
                foreach (var record in existing)
                {
                    CheckSlotScope(record, profile.ProfileId, account.AccountId, normModule);
                }

                var slots = new List<AdditionalPhotoSlotDto>();
                for (int i = 1; i <= 3; i++)
                {
                    var record = existing.FirstOrDefault(x => x.SlotIndex == i);
                    slots.Add(record is not null
                        ? new AdditionalPhotoSlotDto(i, record.Id, true, record.ObjectKey, record.UpdatedAtUtc)
                        : new AdditionalPhotoSlotDto(i, null, false, null, null));
                }
                return Results.Ok(new AdditionalPhotosListDto(normModule, 3, slots));
            }, ct);
        }).Produces<AdditionalPhotosListDto>().ProducesProblem(400).ProducesProblem(401)
          .WithTags("M2 Additional Photos QA");

        accountGroup.MapGet("/profiles/{module}/photos/additional/{slotIndex:int}", async (
            string module,
            int slotIndex,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository photosRepo,
            CancellationToken ct) =>
        {
            if (slotIndex is < 1 or > 3) throw new InvalidPhotoSlotException("Slot index must be between 1 and 3.");
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var record = await photosRepo.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (record is not null) CheckSlotScope(record, profile.ProfileId, account.AccountId, normModule);
                return Results.Ok(record is not null
                    ? new AdditionalPhotoSlotDto(slotIndex, record.Id, true, record.ObjectKey, record.UpdatedAtUtc)
                    : new AdditionalPhotoSlotDto(slotIndex, null, false, null, null));
            }, ct);
        }).Produces<AdditionalPhotoSlotDto>().ProducesProblem(400).ProducesProblem(401)
          .WithTags("M2 Additional Photos QA");

        accountGroup.MapGet("/profiles/{module}/photos/additional/{slotIndex:int}/content", async (
            string module,
            int slotIndex,
            HttpContext httpContext,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository photosRepo,
            ControlledQaSlotPhotoBuffer slotBuffer,
            CancellationToken ct,
            [FromServices] IProfileImageInspector? inspector = null) =>
        {
            if (slotIndex is < 1 or > 3) throw new InvalidPhotoSlotException("Slot index must be between 1 and 3.");
            if (inspector is null || !inspector.IsApprovedAndConfigured)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Private photo validation unavailable");
            }

            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var record = await photosRepo.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (record is null) return Results.NotFound();
                CheckSlotScope(record, profile.ProfileId, account.AccountId, normModule);
                if (!string.Equals(record.MediaType, "image/jpeg", StringComparison.Ordinal)
                    || !slotBuffer.TryGet(record.ObjectKey, out var bytes) || bytes.Length == 0)
                {
                    httpContext.Response.Headers.CacheControl = "no-store";
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Private photo content unavailable");
                }

                httpContext.Response.Headers.CacheControl = "private, no-store";
                httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return Results.File(bytes, "image/jpeg");
            }, ct);
        }).Produces(200, contentType: "image/jpeg").ProducesProblem(400).ProducesProblem(401).ProducesProblem(404).ProducesProblem(503)
          .WithTags("M2 Additional Photos QA");

        accountGroup.MapPost("/profiles/{module}/photos/additional/{slotIndex:int}", async (
            string module,
            int slotIndex,
            HttpContext httpContext,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository photosRepo,
            ControlledQaSlotPhotoBuffer slotBuffer,
            TimeProvider clock,
            CancellationToken ct,
            [FromServices] IProfileImageInspector? inspector = null) =>
        {
            if (slotIndex is < 1 or > 3) throw new InvalidPhotoSlotException("Slot index must be between 1 and 3.");
            if (inspector is null || !inspector.IsApprovedAndConfigured)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Private photo validation unavailable");
            }

            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);

            byte[] rawBytes;
            try
            {
                rawBytes = await ReadBoundedUploadAsync(httpContext.Request.Body, ProfilePhotoLimits.UploadBytes, ct);
            }
            catch (PhotoUploadTooLargeException)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Private photo upload too large");
            }
            catch (PhotoUploadInvalidException)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid private photo upload");
            }

            SafeProfileImage safe;
            try
            {
                safe = await inspector.InspectAsync(rawBytes, ct);
                if (!string.Equals(safe.MediaType, "image/jpeg", StringComparison.Ordinal)
                    || safe.Bytes.Length < 1 || safe.Bytes.Length > ProfilePhotoLimits.UploadBytes
                    || safe.Width is < 1 or > ProfilePhotoLimits.OutputDimension
                    || safe.Height is < 1 or > ProfilePhotoLimits.OutputDimension)
                {
                    throw new PhotoUploadInvalidException();
                }
            }
            catch (PhotoUploadInvalidException)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest(new { error = "Invalid photo format or dimensions (minimum 300x300 required)" });
            }
            catch (PhotoUploadTooLargeException)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Private photo upload too large");
            }
            catch (PhotoDependencyException)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Private photo validation unavailable");
            }

            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var existing = await photosRepo.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (existing is not null) CheckSlotScope(existing, profile.ProfileId, account.AccountId, normModule);

                var now = clock.GetUtcNow();
                var objectKey = $"slots/{profile.ProfileId:D}/slot-{slotIndex}-{Guid.NewGuid():N}.jpg";
                var record = AdditionalProfilePhotoRecord.Create(
                    profile.ProfileId, account.AccountId, normModule, slotIndex,
                    objectKey, null, safe.MediaType, safe.Bytes.Length, now);
                var saved = await photosRepo.UpsertSlotPhotoAsync(record, ct);
                CheckSlotScope(saved, profile.ProfileId, account.AccountId, normModule);
                if (existing is not null) slotBuffer.Remove(existing.ObjectKey);
                slotBuffer.Store(saved.ObjectKey, safe.Bytes);
                return Results.Ok(new AdditionalPhotoSlotDto(slotIndex, saved.Id, true, saved.ObjectKey, saved.UpdatedAtUtc));
            }, ct);
        }).Produces<AdditionalPhotoSlotDto>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403).ProducesProblem(413).ProducesProblem(503)
          .WithTags("M2 Additional Photos QA");

        accountGroup.MapDelete("/profiles/{module}/photos/additional/{slotIndex:int}", async (
            string module,
            int slotIndex,
            IAccountService accounts,
            IPrivateProfileService profiles,
            IAdditionalProfilePhotoRepository photosRepo,
            ControlledQaSlotPhotoBuffer slotBuffer,
            CancellationToken ct) =>
        {
            if (slotIndex is < 1 or > 3) throw new InvalidPhotoSlotException("Slot index must be between 1 and 3.");
            var account = await accounts.GetMeAsync(ct) ?? throw new StarterModuleAccountMissingException();
            var normModule = ValidateModule(module);
            return await profiles.WithAuthorizedProfileAsync<IResult>(normModule, async profile =>
            {
                var existing = await photosRepo.GetByProfileAndSlotAsync(profile.ProfileId, slotIndex, ct);
                if (existing is not null)
                {
                    CheckSlotScope(existing, profile.ProfileId, account.AccountId, normModule);
                    await photosRepo.DeleteSlotPhotoAsync(profile.ProfileId, slotIndex, ct);
                    slotBuffer.Remove(existing.ObjectKey);
                }
                return Results.NoContent();
            }, ct);
        }).Produces(204).ProducesProblem(400).ProducesProblem(401)
          .WithTags("M2 Additional Photos QA");

        // Virtual Gift Catalogue (1 operation, legacy send excluded)
        app.MapGet("/api/v1/economy/gifts/catalog", (IVirtualGiftCatalog catalog) =>
            Results.Ok(catalog.GetAllActiveGifts()))
            .AllowAnonymous()
            .Produces<IReadOnlyList<VirtualGift>>()
            .WithTags("M2 Economy QA")
            .WithSummary("Virtual gift item catalogue with server-authoritative coin costs");
    }

    private static async Task<byte[]> ReadBoundedUploadAsync(Stream input, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            int count = await input.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, limit - buffer.Length + 1)), ct);
            if (count == 0) break;
            if (buffer.Length + count > limit) throw new PhotoUploadTooLargeException();
            buffer.Write(chunk, 0, count);
        }

        if (buffer.Length == 0) throw new PhotoUploadInvalidException();
        return buffer.ToArray();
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

    private static void CheckSlotScope(AdditionalProfilePhotoRecord record, Guid profileId, Guid accountId, string module)
    {
        if (record.ProfileId != profileId || record.AccountId != accountId || record.Module != module)
            throw new ProfileAccessDeniedException();
    }
}
