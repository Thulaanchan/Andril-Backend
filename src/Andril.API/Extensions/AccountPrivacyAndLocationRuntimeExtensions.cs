using System.Data;
using System.Text.Json;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.API.Extensions;

public static class AccountPrivacyAndLocationRuntimeExtensions
{
    private sealed record PrivacyRuntimeEnabled;

    public static IServiceCollection AddVerifiedAccountPrivacyAndLocations(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("AccountPrivacy:Enabled"))
        {
            return services;
        }

        services.AddSingleton(new PrivacyRuntimeEnabled());
        services.TryAddScoped<IUserPrivacySettingsRepository, UserPrivacySettingsRepository>();
        services.TryAddScoped<IUserPrivacySettingsService, UserPrivacySettingsService>();
        services.TryAddScoped<IProfileLocationRepository, ProfileLocationRepository>();

        return services;
    }

    public static WebApplication MapVerifiedAccountPrivacyAndLocations(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<PrivacyRuntimeEnabled>() is null)
        {
            return app;
        }

        var privacyGroup = app.MapGroup("/api/v1/account/privacy")
            .RequireAuthorization()
            .WithTags("Account Privacy");

        privacyGroup.MapGet("/", (
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            AccountsDbContext db,
            IAccountRepository accounts,
            IUserPrivacySettingsService privacy) =>
            ExecutePrivacyAsync(context, currentUser, identity, db, accounts, commit: true,
                ct => privacy.GetMyPrivacySettingsAsync(ct)))
            .WithName("AccountPrivacyGetV1")
            .Produces<UserPrivacySettingsDto>()
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        privacyGroup.MapPut("/", async (
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            AccountsDbContext db,
            IAccountRepository accounts,
            IUserPrivacySettingsService privacy) =>
        {
            UpdatePrivacySettingsRequest? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<UpdatePrivacySettingsRequest>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await ExecutePrivacyAsync(context, currentUser, identity, db, accounts, commit: true,
                ct => privacy.UpdateMyPrivacySettingsAsync(body, ct));
        })
            .WithName("AccountPrivacyPutV1")
            .Produces<UserPrivacySettingsDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        var locationGroup = app.MapGroup("/api/v1/account")
            .RequireAuthorization()
            .WithTags("Account Profile Locations");

        locationGroup.MapGet("/locations", () => Results.Ok(ApprovedLocationsCatalog.GetApprovedLocations()))
            .AllowAnonymous()
            .WithName("AccountApprovedLocationsV1")
            .Produces<IReadOnlyList<ApprovedLocationItem>>();

        locationGroup.MapGet("/profiles/{module}/location", (
            string module,
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            ITrustedProfileTransactionExecutor executor,
            IProfileLocationRepository locations,
            TimeProvider clock) =>
            ExecuteLocationAsync(context, module, TrustedProfileOperation.Read, currentUser, identity, executor, clock,
                async (scope, ct) =>
                {
                    var location = await locations.GetByProfileIdAsync(scope.Profile!.Id, ct);
                    if (location is null) return Results.NotFound();
                    if (location.ProfileId != scope.Profile.Id || location.AccountId != scope.AccountId || location.Module != scope.Profile.Module)
                        return Results.Forbid();
                    return Results.Ok(ToDto(location));
                }))
            .WithName("AccountProfileLocationGetV1")
            .Produces<ProfileLocationDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        locationGroup.MapPut("/profiles/{module}/location", async (
            string module,
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            ITrustedProfileTransactionExecutor executor,
            IProfileLocationRepository locations,
            TimeProvider clock) =>
        {
            UpdateProfileLocationRequest? body;
            try
            {
                body = await context.Request.ReadFromJsonAsync<UpdateProfileLocationRequest>(context.RequestAborted);
            }
            catch (JsonException)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            if (body is null || string.IsNullOrWhiteSpace(body.City) || !ApprovedLocationsCatalog.IsValidLocation(body.City))
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.BadRequest();
            }

            return await ExecuteLocationAsync(context, module, TrustedProfileOperation.Edit, currentUser, identity, executor, clock,
                async (scope, ct) =>
                {
                    var now = clock.GetUtcNow();
                    var existing = await locations.GetByProfileIdAsync(scope.Profile!.Id, ct);
                    if (existing is not null && (existing.ProfileId != scope.Profile.Id || existing.AccountId != scope.AccountId || existing.Module != scope.Profile.Module))
                        return Results.Forbid();

                    var record = existing ?? ProfileLocationRecord.Create(scope.Profile.Id, scope.AccountId, scope.Profile.Module, body.City, body.Region, now);
                    if (existing is not null) record.Update(body.City, body.Region, now);
                    var saved = await locations.UpsertAsync(record, ct);
                    return Results.Ok(ToDto(saved));
                });
        })
            .WithName("AccountProfileLocationPutV1")
            .Produces<ProfileLocationDto>()
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        locationGroup.MapDelete("/profiles/{module}/location", (
            string module,
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            ITrustedProfileTransactionExecutor executor,
            IProfileLocationRepository locations,
            TimeProvider clock) =>
            ExecuteLocationAsync(context, module, TrustedProfileOperation.Edit, currentUser, identity, executor, clock,
                async (scope, ct) =>
                {
                    var existing = await locations.GetByProfileIdAsync(scope.Profile!.Id, ct);
                    if (existing is not null)
                    {
                        if (existing.ProfileId != scope.Profile.Id || existing.AccountId != scope.AccountId || existing.Module != scope.Profile.Module)
                            return Results.Forbid();
                        await locations.DeleteByProfileIdAsync(scope.Profile.Id, ct);
                    }

                    return Results.NoContent();
                }))
            .WithName("AccountProfileLocationDeleteV1")
            .Produces(204)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503);

        return app;
    }

    private static async Task<IResult> ExecutePrivacyAsync<T>(
        HttpContext context,
        ICurrentUser currentUser,
        IOnboardingIdentity identity,
        AccountsDbContext db,
        IAccountRepository accounts,
        bool commit,
        Func<CancellationToken, Task<T>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        var ct = context.RequestAborted;
        ct.ThrowIfCancellationRequested();

        if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty)
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
        if (!identity.IsConfirmedFor(subject))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden);

        if (db.Database.CurrentTransaction is not null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable);

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.subject', {subject.ToString()}, true)", ct);

            var account = await accounts.FindBySubjectAsync(subject, ct);
            if (account is null || account.Id == Guid.Empty || account.SupabaseUserId != subject)
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Account not initialized.");

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT set_config('andril.account', {account.Id.ToString()}, true)", ct);

            var ownerState = await db.Set<AccountOwnerStateRow>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.AccountId == account.Id, ct);
            if (ownerState is null || !string.Equals(ownerState.State, nameof(AccountLifecycleState.Active), StringComparison.Ordinal))
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Account standing restricts privacy operations.");

            var result = await operation(ct);
            if (commit)
                await tx.CommitAsync(ct);
            else
                await tx.RollbackAsync(ct);

            return Results.Ok(result);
        }
        catch (PrivacyValidationException)
        {
            return Results.BadRequest();
        }
        catch (PrivacyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (AccountAuthenticationRequiredException)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ExecuteLocationAsync(
        HttpContext context,
        string module,
        TrustedProfileOperation operation,
        ICurrentUser currentUser,
        IOnboardingIdentity identity,
        ITrustedProfileTransactionExecutor executor,
        TimeProvider clock,
        Func<TrustedProfileContext, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        var ct = context.RequestAborted;
        ct.ThrowIfCancellationRequested();

        var normModule = module.Trim().ToLowerInvariant();
        if (!ModuleNames.IsValid(normModule))
            return Results.BadRequest();

        try
        {
            var authority = new CanonicalOwnerProfileOperationAuthority(currentUser, identity, clock);
            return await executor.ExecuteAsync(
                normModule,
                operation,
                authority,
                action,
                release: null,
                cancellationToken: ct,
                allowMissingProfileOnInspect: false);
        }
        catch (ProfileValidationException)
        {
            return Results.BadRequest();
        }
        catch (AccountAuthenticationRequiredException)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized);
        }
        catch (Exception ex) when (ex is ProfileMissingException or StarterModuleAccountMissingException)
        {
            return Results.NotFound();
        }
        catch (ProfileAccessDeniedException)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static ProfileLocationDto ToDto(ProfileLocationRecord record) =>
        new(record.ProfileId, record.Module, record.City, record.Region, record.UpdatedAtUtc);
}
