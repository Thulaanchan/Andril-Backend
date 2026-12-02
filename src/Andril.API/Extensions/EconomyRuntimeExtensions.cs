using System.Data;
using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.API.Integrations.Payments;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

internal sealed class FailClosedPhase04PaymentAdapter : IPhase04PaymentAdapter
{
    public string Provider => "unconfigured";

    public Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        throw new FinancialContractException("psp_provider_contract");
    }
}

public static class EconomyRuntimeExtensions
{
    private sealed record EconomyRuntimeEnabled;

    public static IServiceCollection AddVerifiedEconomyRuntime(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Economy:Runtime:Enabled"))
        {
            return services;
        }

        services.AddSingleton(new EconomyRuntimeEnabled());
        services.AddHttpContextAccessor();

        if (!services.Any(d => d.ServiceType == typeof(EconomyDbContext)))
        {
            services.AddWalletReadPersistence(configuration);
        }

        if (PostgresProviderCurrentSessionReader.IsConfigured(configuration, isDevelopment))
        {
            services.TryAddScoped<IProviderCurrentSessionReader, PostgresProviderCurrentSessionReader>();
        }

        services.TryAddScoped<IWalletAccountResolver, ReadonlyFinancialAccountResolver>();
        services.TryAddScoped<LiveFinancialAuthority>();
        services.TryAddScoped<IPhase04FinancialAuthority>(sp => sp.GetRequiredService<LiveFinancialAuthority>());
        services.TryAddScoped<IApprovedFinancialCatalogue, ApprovedFinancialCatalogue>();
        services.TryAddScoped<IPhase04PaymentAdapter, ConfiguredPhase04PaymentRouter>();
        services.TryAddScoped<Phase04FinancialStore>();
        services.TryAddScoped<ICoinWalletRepository, PostgresCoinWalletRepository>();
        services.TryAddScoped<ICoinWalletService, CoinWalletService>();
        services.TryAddScoped<IEntitlementRepository, PostgresEntitlementRepository>();
        services.TryAddScoped<IEntitlementService>(sp => new EntitlementService(
            sp.GetRequiredService<ICurrentUser>(),
            sp.GetRequiredService<IEntitlementRepository>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IWalletAccountResolver>()));

        return services;
    }

    public static WebApplication MapVerifiedEconomyRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<EconomyRuntimeEnabled>() is null)
        {
            return app;
        }

        if (!ControlledQaCombinedHostExtensions.IsCombinedHostEnabled(
                app.Configuration,
                app.Environment.IsDevelopment()))
        {
            app.MapPhase04Finance();
        }

        app.MapGet("/api/v1/economy/entitlements/me", async (
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IWalletAccountResolver accountResolver,
            IEntitlementService entitlements,
            Phase04FinancialStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            var ct = context.RequestAborted;
            ct.ThrowIfCancellationRequested();

            if (!currentUser.IsAuthenticated || currentUser.UserId is not Guid subject || subject == Guid.Empty
                || !identity.IsConfirmedFor(subject))
            {
                return Results.Unauthorized();
            }

            try
            {
                var account = await accountResolver.ResolveAccountIdAsync(ct);
                if (account == Guid.Empty)
                    return Results.Forbid();

                var coverages = await store.ReadCoverageAsync(account, ct);
                var entitlement = await entitlements.GetMyEntitlementAsync(ct);

                var activeCoverages = coverages
                    .Where(c => !c.Revoked)
                    .Select(c => new
                    {
                        coverage = c.Coverage,
                        effectiveAtUtc = c.EffectiveAt,
                        expiresAtUtc = c.ExpiresAt,
                        renewalCancelled = c.RenewalCancelled
                    })
                    .ToArray();

                var tier = entitlement.Tier;
                var isPremium = entitlement.IsPremium || activeCoverages.Length > 0;
                if (!entitlement.IsActive && activeCoverages.Length > 0)
                {
                    tier = activeCoverages.Any(c => c.coverage == "full")
                        ? SubscriptionTier.PremiumAnnual
                        : SubscriptionTier.PremiumMonthly;
                }

                return Results.Ok(new
                {
                    tier = tier.ToString(),
                    isPremium,
                    isActive = entitlement.IsActive || activeCoverages.Length > 0,
                    expiresAtUtc = entitlement.ExpiresAtUtc ?? activeCoverages.MaxBy(c => c.expiresAtUtc)?.expiresAtUtc,
                    provider = entitlement.Provider,
                    activeCoverages
                });
            }
            catch (FinancialContractException e)
            {
                var status = e.Code.EndsWith("contract", StringComparison.Ordinal)
                    ? StatusCodes.Status503ServiceUnavailable
                    : StatusCodes.Status403Forbidden;
                return Results.Problem(statusCode: status, title: "Entitlement read unavailable or denied.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Entitlement service unavailable.");
            }
        })
            .RequireAuthorization()
            .WithTags("Economy Entitlements")
            .WithName("EconomyEntitlementsMeV1")
            .Produces(200)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        return app;
    }
}
