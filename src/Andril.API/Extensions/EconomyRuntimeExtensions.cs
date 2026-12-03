using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.API.Integrations.Payments;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Payments;
using Andril.Economy.Premium;
using Andril.Economy.VirtualGifts;
using Andril.Economy.Wallet;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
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

internal sealed class FailClosedProviderCurrentSessionReader : IProviderCurrentSessionReader
{
    public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderCurrentSession(subject, session, false, null, "unconfigured"));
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
        services.TryAddScoped<ICurrentUser, HttpCurrentUser>();
        services.TryAddScoped<IOnboardingIdentity, OnboardingIdentity>();

        if (!services.Any(d => d.ServiceType == typeof(EconomyDbContext)))
        {
            services.AddWalletReadPersistence(configuration);
        }

        if (PostgresProviderCurrentSessionReader.IsConfigured(configuration, isDevelopment))
        {
            services.TryAddScoped<IProviderCurrentSessionReader, PostgresProviderCurrentSessionReader>();
        }
        else
        {
            services.TryAddScoped<IProviderCurrentSessionReader, FailClosedProviderCurrentSessionReader>();
        }

        services.TryAddScoped<IWalletAccountResolver, ReadonlyFinancialAccountResolver>();
        services.TryAddScoped<LiveFinancialAuthority>();
        services.TryAddScoped<IPhase04FinancialAuthority>(sp => sp.GetRequiredService<LiveFinancialAuthority>());
        services.TryAddScoped<IApprovedFinancialCatalogue, ApprovedFinancialCatalogue>();
        services.TryAddScoped<PostgresWebhookReplayGuard>();
        services.TryAddScoped<IWebhookReplayGuard>(sp => sp.GetRequiredService<PostgresWebhookReplayGuard>());
        var providerOptions = new PaymentProviderOptions();
        configuration.GetSection(PaymentProviderOptions.SectionName).Bind(providerOptions);
        if (providerOptions.Stripe.IsConfigured())
        {
            services.AddScoped<IPhase04NamedPaymentAdapter, StripeHmacPaymentAdapter>();
        }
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
        services.TryAddSingleton<IVirtualGiftCatalog, ConfiguredVirtualGiftCatalog>();

        if (configuration.GetValue<bool>("Economy:Billing:EnableApprovedCatalogueContracts"))
        {
            services.TryAddScoped<IApprovedUpgradeBilling, ApprovedImmediateUpgradeBilling>();
            services.TryAddScoped<IApprovedRenewalEvidence, ApprovedRenewalEvidence>();
        }

        services.TryAddScoped<ISubscriptionExpiryReconciler, PostgresSubscriptionExpiryReconciler>();
        if (configuration.GetValue<bool>("Economy:Runtime:EnableExpiryWorker"))
        {
            services.AddHostedService<SubscriptionExpiryHostedService>();
        }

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

        app.MapGet("/api/v1/economy/reconciliation", async (
            int? limit,
            int? offset,
            HttpContext context,
            ICurrentUser currentUser,
            IOnboardingIdentity identity,
            IWalletAccountResolver accountResolver,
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

                var items = await store.ReadReconciliationAsync(account, limit ?? 20, offset ?? 0, ct);
                return Results.Ok(items);
            }
            catch (FinancialContractException e)
            {
                var status = e.Code.EndsWith("contract", StringComparison.Ordinal)
                    ? StatusCodes.Status503ServiceUnavailable
                    : e.Code == "history"
                        ? StatusCodes.Status400BadRequest
                        : StatusCodes.Status403Forbidden;
                return Results.Problem(statusCode: status, title: "Reconciliation read unavailable or denied.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Financial reconciliation unavailable.");
            }
        })
            .RequireAuthorization()
            .WithTags("Economy Reconciliation")
            .WithName("EconomyReconciliationV1")
            .Produces<IReadOnlyList<FinancialReconciliationEntry>>(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(503);

        app.MapPost("/api/v1/economy/webhooks/stripe", async (
            HttpContext context,
            IConfiguration configuration,
            EconomyDbContext db,
            PostgresWebhookReplayGuard replayGuard,
            TimeProvider clock) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var ct = context.RequestAborted;
            ct.ThrowIfCancellationRequested();

            var providerOptions = new PaymentProviderOptions();
            configuration.GetSection(PaymentProviderOptions.SectionName).Bind(providerOptions);
            if (!providerOptions.Stripe.IsConfigured())
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Stripe webhook verification unconfigured.");
            }

            const int MaxWebhookBytes = 65_536;
            byte[] rawBody;
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[8192];
                while (true)
                {
                    var read = await context.Request.Body.ReadAsync(
                        chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxWebhookBytes - buffer.Length + 1)), ct);
                    if (read == 0) break;
                    if (buffer.Length + read > MaxWebhookBytes)
                        return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Webhook payload exceeds limit.");
                    buffer.Write(chunk, 0, read);
                }
                if (buffer.Length == 0)
                    return Results.BadRequest(new { error = "empty_webhook_payload" });
                rawBody = buffer.ToArray();
            }

            var signatureHeader = context.Request.Headers["Stripe-Signature"].ToString();
            var nowUtc = clock.GetUtcNow();
            var verification = HmacSha256WebhookVerifier.VerifyTimestampedPayload(
                providerOptions.Stripe.WebhookSigningSecret,
                signatureHeader,
                rawBody,
                nowUtc);
            if (!verification.IsVerified)
            {
                return Results.Unauthorized();
            }

            if (!StripeHmacPaymentAdapter.TryNormalizePayload(rawBody, out var payload)
                || payload is null
                || !Enum.TryParse<PaymentOutcome>(payload.Outcome, ignoreCase: true, out _))
            {
                return Results.BadRequest(new { error = "invalid_webhook_payload" });
            }

            var intentHash = Convert.ToHexStringLower(SHA256.HashData(rawBody));
            var (reserved, decision) = await replayGuard.TryReserveAsync(
                "stripe",
                payload.EventId.Trim(),
                intentHash,
                nowUtc,
                ct);
            if (!reserved)
            {
                if (decision == WebhookVerificationDecision.PayloadMismatch)
                    return Results.Conflict(new { error = "webhook_payload_mismatch" });
                if (decision == WebhookVerificationDecision.DuplicateReplay)
                    return Results.Ok(new { status = "duplicate_ignored", eventId = payload.EventId.Trim() });
                return Results.BadRequest(new { error = "invalid_webhook_event" });
            }

            try
            {
                var adapter = StripeHmacPaymentAdapter.ForPreReservedWebhook(configuration, replayGuard, clock);
                var envelope = JsonSerializer.Serialize(new StripeHmacPaymentAdapter.StripeSignedEvidenceEnvelope(
                    signatureHeader,
                    Encoding.UTF8.GetString(rawBody)));
                var store = new Phase04FinancialStore(db, new StripeWebhookFinancialAuthority(payload.AccountId), clock);
                var receipt = await store.AcceptProviderEventAsync(envelope, adapter, ct, payload.AccountId, payload.PurchaseId);
                if (receipt.Verification == "Successful" && receipt.Fulfillment == "Pending")
                {
                    var upgradeBilling = context.RequestServices.GetService<IApprovedUpgradeBilling>();
                    receipt = await store.FulfillAsync(payload.AccountId, payload.PurchaseId, upgradeBilling, ct);
                }

                return Results.Ok(receipt);
            }
            catch (FinancialContractException e)
            {
                var status = e.Code is "idempotency_conflict" or "event_replay_conflict" or "coverage_overlap" or "purchase_overlap" or "quote_consumed"
                    ? StatusCodes.Status409Conflict
                    : e.Code.EndsWith("contract", StringComparison.Ordinal)
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status403Forbidden;
                return Results.Problem(statusCode: status, title: "Webhook event rejected.");
            }
        })
            .AllowAnonymous()
            .WithTags("Economy Webhooks")
            .WithName("StripeWebhookIngestV1")
            .Produces<PurchaseReceipt>(200)
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(409)
            .ProducesProblem(413)
            .ProducesProblem(503);

        app.MapGet("/api/v1/economy/gifts/catalog", (HttpContext context, IVirtualGiftCatalog catalog) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(catalog.GetAllActiveGifts());
        })
            .RequireAuthorization()
            .WithTags("Economy Gifts")
            .WithName("EconomyGiftsCatalogV1")
            .Produces<IReadOnlyList<VirtualGift>>(200)
            .ProducesProblem(401);

        return app;
    }

    internal interface ISubscriptionExpiryReconciler
    {
        Task<int> ExpireOverdueEntitlementsAsync(CancellationToken cancellationToken);
    }

    private sealed class PostgresSubscriptionExpiryReconciler(EconomyDbContext db, TimeProvider clock) : ISubscriptionExpiryReconciler
    {
        public async Task<int> ExpireOverdueEntitlementsAsync(CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow().ToUniversalTime();
            var expiredRows = await db.PremiumEntitlements
                .Where(e => e.IsActive && e.ExpiresAtUtc != null && e.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(e => e.IsActive, false)
                    .SetProperty(e => e.Tier, SubscriptionTier.Free)
                    .SetProperty(e => e.ExpiresAtUtc, (DateTimeOffset?)null)
                    .SetProperty(e => e.UpdatedAtUtc, now), cancellationToken);
            return expiredRows;
        }
    }

    private sealed class SubscriptionExpiryHostedService(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock,
        ILogger<SubscriptionExpiryHostedService> logger) : BackgroundService
    {
        private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(15);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var reconciler = scope.ServiceProvider.GetService<ISubscriptionExpiryReconciler>();
                    if (reconciler is not null)
                        await reconciler.ExpireOverdueEntitlementsAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    logger.LogWarning(ex.GetType().Name + " during scheduled subscription expiry sweep.");
                }

                await Task.Delay(SweepInterval, clock, stoppingToken);
            }
        }
    }

    private sealed class StripeWebhookFinancialAuthority(Guid verifiedEventAccountId) : IPhase04FinancialAuthority
    {
        private bool _bound;
        private DbTransaction? _tx;

        public Task<SettlementPermission> BindSettlementAsync(
            ModuleSettlementRequest request, DbConnection connection, DbTransaction transaction, CancellationToken token) =>
            throw new FinancialContractException("webhook_settlement_denied");

        public async Task RequirePurchaseAsync(
            Guid account, bool userInitiated, DbConnection connection, DbTransaction transaction, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (userInitiated || account == Guid.Empty || account != verifiedEventAccountId)
                throw new FinancialContractException("webhook_account_denied");

            await using var scopeCmd = connection.CreateCommand();
            scopeCmd.Transaction = transaction;
            scopeCmd.CommandText = "SELECT set_config('andril.finance_accounts', @accounts, true)";
            var ap = scopeCmd.CreateParameter();
            ap.ParameterName = "accounts";
            ap.Value = $"{{{account:D}}}";
            scopeCmd.Parameters.Add(ap);
            await scopeCmd.ExecuteScalarAsync(token);

            _bound = true;
            _tx = transaction;
        }

        public Task RequireCurrentAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!_bound || !ReferenceEquals(_tx, transaction))
                throw new FinancialContractException("webhook_transaction_mismatch");
            return Task.CompletedTask;
        }
    }
}
