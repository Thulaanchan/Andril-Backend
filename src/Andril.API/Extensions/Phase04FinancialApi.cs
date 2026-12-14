using System.Text.Json.Serialization;
using System.Data.Common;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Economy.Wallet;
using Andril.Economy.Premium;
using Andril.Persistence.Repositories.Economy;
using Andril.Shared.Authentication;

namespace Andril.API.Extensions;

// Proposed compatible HTTP surface; explicit composition is mandatory. Shared Program
// does not call this extension. No default authority/provider/catalogue is provided.
internal static class Phase04FinancialApi
{
    internal static IServiceCollection AddPhase04Finance(this IServiceCollection services,
        Func<IServiceProvider, IPhase04FinancialAuthority> authority,
        Func<IServiceProvider, IApprovedFinancialCatalogue> catalogue,
        Func<IServiceProvider, IPhase04PaymentAdapter> payment)
    {
        ArgumentNullException.ThrowIfNull(authority); ArgumentNullException.ThrowIfNull(catalogue); ArgumentNullException.ThrowIfNull(payment);
        services.AddScoped(authority); services.AddScoped(catalogue); services.AddScoped(payment);
        services.AddScoped<Phase04FinancialStore>(); return services;
    }
    internal static void MapPhase04Finance(this IEndpointRouteBuilder routes)
    {
        var group = CreateFinancialGroup(routes);
        MapWalletBalance(group);
        MapRemainingFinance(group);
    }

    // Main startup can compose the existing balance handler without activating
    // payment, settlement, coverage, billing or renewal operations.
    internal static RouteHandlerBuilder MapPhase04WalletBalance(this IEndpointRouteBuilder routes) =>
        MapWalletBalance(CreateFinancialGroup(routes));

    private static RouteGroupBuilder CreateFinancialGroup(IEndpointRouteBuilder routes) =>
        routes.MapGroup("/api/v1/economy").RequireAuthorization().WithTags("M2 finance opt-in")
            .ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(409).ProducesProblem(503);

    private static RouteHandlerBuilder MapWalletBalance(RouteGroupBuilder group) =>
        group.MapGet("/wallet", (Func<HttpContext, Task<IResult>>)((HttpContext h) => Run(h, async (account, subject, store) =>
        {
            return await store.ReadWalletAsync(account, h.RequestAborted);
        }))).Produces<FinancialBalance>();

    private static void MapRemainingFinance(RouteGroupBuilder group)
    {
        group.MapGet("/wallet/history", (HttpContext h, int? limit, int? offset) => Run(h, async (account, subject, store) =>
            await store.ReadFinancialHistoryAsync(account, limit ?? 20, offset ?? 0, h.RequestAborted))).Produces<IReadOnlyList<CoinTransactionReceipt>>();
        foreach (var kind in Enum.GetValues<SettlementKind>())
        {
            group.MapPost("/modules/{module}/" + (kind == SettlementKind.Gift ? "gifts" : "transfers"),
                (HttpContext h, string module, Phase04SettlementRequest request) => Run(h, async (account, subject, store) =>
                {
                    var receipt = await store.SettleAsync(new(subject, request.RecipientProfile, module, kind, request.Product ?? "", request.Amount, request.RequestKey), h.RequestAborted);
                    return FinancialSettlementResponse.FromReceipt(receipt);
                })).Produces<FinancialSettlementResponse>();
        }
        group.MapGet("/modules/{module}/transactions", (HttpContext h, string module, int? limit, int? offset) => Run(h, async (account, subject, store) =>
            await store.ReadModuleHistoryAsync(account, module, limit ?? 20, offset ?? 0, h.RequestAborted))).Produces<IReadOnlyList<ModuleFinancialHistory>>();
        group.MapGet("/purchases", (HttpContext h, string? filter, int? limit, int? offset) => Run(h, async (account, subject, store) =>
            await store.ReadPurchaseHistoryAsync(account, filter ?? "all", limit ?? 20, offset ?? 0, h.RequestAborted))).Produces<IReadOnlyList<PurchaseReceipt>>();
        group.MapGet("/purchases/{id:guid}", (HttpContext h, Guid id) => Run(h, async (account, subject, store) =>
            await store.ReadPurchaseAsync(account, id, h.RequestAborted))).Produces<PurchaseReceipt>();
        group.MapPost("/purchases", (HttpContext h, Phase04PurchaseRequest request) => Run(h, async (account, subject, store) =>
            await store.CreatePurchaseAsync(account, request.RequestKey, request.Product, h.RequestServices.GetRequiredService<IApprovedFinancialCatalogue>(), h.RequestServices.GetRequiredService<IPhase04PaymentAdapter>(), request.UpgradeQuote, h.RequestAborted))).Produces<PurchaseReceipt>();
        group.MapPost("/purchases/{id:guid}/verify", (HttpContext h, Guid id, Phase04EvidenceRequest request) => Run(h, async (account, subject, store) =>
            await store.AcceptProviderEventAsync(request.Evidence, h.RequestServices.GetRequiredService<IPhase04PaymentAdapter>(), h.RequestAborted, account, id))).Produces<PurchaseReceipt>();
        group.MapPost("/purchases/{id:guid}/recover", (HttpContext h, Guid id) => Run(h, async (account, subject, store) =>
            await store.FulfillAsync(account, id, h.RequestServices.GetService<IApprovedUpgradeBilling>(), h.RequestAborted))).Produces<PurchaseReceipt>();
        group.MapGet("/premium/catalogue", (Func<HttpContext, Task<IResult>>)((HttpContext h) => Run(h, async (account, subject, store) =>
            await store.ReadPremiumReferenceCatalogueAsync(account, h.RequestAborted))))
            .Produces<IReadOnlyList<PremiumReferencePlan>>()
            .WithDescription("M2 reference prices only. Not a provider quote, purchase entitlement or Premium benefit grant. Explicit financial composition and current authority remain required.");
        group.MapGet("/premium", (Func<HttpContext, Task<IResult>>)((HttpContext h) => Run(h, async (account, subject, store) =>
            await store.ReadCoverageAsync(account, h.RequestAborted)))).Produces<IReadOnlyList<PremiumCoverage>>();
        group.MapPost("/premium/upgrade-quotes", (HttpContext h, Phase04UpgradeRequest request) => Run(h, async (account, subject, store) =>
        {
            var billing = h.RequestServices.GetService<IApprovedUpgradeBilling>() ?? throw new FinancialContractException("billing_contract");
            return await store.CreateUpgradeQuoteAsync(account, request.FullPlan, billing, h.RequestAborted);
        })).Produces<ApprovedUpgradeQuote>();
        group.MapPost("/premium/{purchase:guid}/cancel-renewal", (HttpContext h, Guid purchase) => Run(h, async (account, subject, store) =>
        {
            var provider = h.RequestServices.GetService<IApprovedRenewalEvidence>() ?? throw new FinancialContractException("renewal_contract");
            await store.RecordRenewalCancellationAsync(account, purchase, provider, h.RequestAborted); return new FinancialRenewalResponse(true);
        })).Produces<FinancialRenewalResponse>();
    }
    private static async Task<IResult> Run<T>(HttpContext h, Func<Guid, Guid, Phase04FinancialStore, Task<T>> operation)
    {
        h.Response.Headers.CacheControl = "no-store";
        try
        {
            h.RequestAborted.ThrowIfCancellationRequested();
            var caller = h.RequestServices.GetRequiredService<ICurrentUser>();
            if (!caller.IsAuthenticated || caller.UserId is not Guid subject || subject == Guid.Empty
                || !h.RequestServices.GetRequiredService<IOnboardingIdentity>().IsConfirmedFor(subject)) return Results.Unauthorized();
            var account = await h.RequestServices.GetRequiredService<IWalletAccountResolver>().ResolveAccountIdAsync(h.RequestAborted);
            h.RequestAborted.ThrowIfCancellationRequested();
            if (!caller.IsAuthenticated || caller.UserId != subject
                || !h.RequestServices.GetRequiredService<IOnboardingIdentity>().IsConfirmedFor(subject)) return Results.Unauthorized();
            if (account == Guid.Empty) return Results.Forbid();
            var value = await operation(account, subject, h.RequestServices.GetRequiredService<Phase04FinancialStore>());
            h.RequestAborted.ThrowIfCancellationRequested();
            if (!caller.IsAuthenticated || caller.UserId != subject
                || !h.RequestServices.GetRequiredService<IOnboardingIdentity>().IsConfirmedFor(subject)) return Results.Unauthorized();
            return Results.Ok(value);
        }
        catch (FinancialContractException e)
        {
            var status = e.Code is "idempotency_conflict" or "coverage_overlap" or "purchase_overlap" or "quote_consumed" ? 409 :
                e.Code.EndsWith("contract", StringComparison.Ordinal) ? 503 : 403;
            return Results.Problem(statusCode: status, title: "Financial request unavailable or denied");
        }
        catch (AccountAuthenticationRequiredException) { return Results.Unauthorized(); }
        catch (InvalidCoinOperationException) { return Results.Problem(statusCode: 400, title: "Invalid financial request"); }
        catch (InsufficientCoinBalanceException) { return Results.Problem(statusCode: 409, title: "Insufficient coin balance"); }
        catch (Exception e) when (e is AccountStoreUnavailableException or DbException or TimeoutException) { return Results.Problem(statusCode: 503, title: "Financial service unavailable"); }
        catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "Invalid financial request"); }
    }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Phase04SettlementRequest(Guid RecipientProfile, Guid RequestKey, string? Product = null, long Amount = 0);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Phase04PurchaseRequest(Guid RequestKey, string Product, Guid? UpgradeQuote = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Phase04EvidenceRequest(string Evidence);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record Phase04UpgradeRequest(string FullPlan);

// Named projections preserve the existing JSON shape and make the opt-in contract describable.
internal sealed record FinancialSettlementResponse(Guid Id, string Module, string Kind, long Coins,
    DateTimeOffset AcceptedAt, string? DeliveryState = null)
{
    internal static FinancialSettlementResponse FromReceipt(SettlementReceipt receipt) =>
        new(receipt.Id, receipt.Module, receipt.Kind.ToString(), receipt.Coins, receipt.AcceptedAt,
            receipt.DeliveryState switch
            {
                null => null,
                GiftDeliveryState.Pending => "pending",
                GiftDeliveryState.Delivering => "delivering",
                GiftDeliveryState.Delivered => "delivered",
                GiftDeliveryState.RetryableFailure => "retryable_failure",
                GiftDeliveryState.ReconciliationRequired => "reconciliation_required",
                _ => throw new ArgumentOutOfRangeException(nameof(receipt))
            });
}
internal sealed record FinancialRenewalResponse(bool RenewalCancelled);
