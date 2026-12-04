using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Andril.Economy.Payments;
using Andril.Persistence.Repositories.Economy;
using Microsoft.Extensions.Options;

namespace Andril.API.Integrations.Payments;

/// <summary>
/// Stripe HMAC-SHA256 webhook-signature verification adapter implementing <see cref="IPhase04NamedPaymentAdapter"/>.
/// Active ONLY when <see cref="StripeProviderOptions.IsConfigured"/> is true; otherwise strictly fails closed
/// (<see cref="FinancialContractException"/> <c>psp_provider_contract</c>). Supports both internal verified
/// payloads and native Stripe webhook <c>Event</c> envelopes (<c>B04-T17</c> / <c>B05-T09</c>).
/// </summary>
internal sealed class StripeHmacPaymentAdapter : IPhase04NamedPaymentAdapter, IPhase04PaymentAdapter
{
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly IConfiguration _configuration;
    private readonly IWebhookReplayGuard _replayGuard;
    private readonly TimeProvider _clock;
    private readonly bool _skipReplayReservation;

    public StripeHmacPaymentAdapter(
        IConfiguration configuration,
        IWebhookReplayGuard replayGuard,
        TimeProvider clock)
        : this(configuration, replayGuard, clock, skipReplayReservation: false)
    {
    }

    private StripeHmacPaymentAdapter(
        IConfiguration configuration,
        IWebhookReplayGuard replayGuard,
        TimeProvider clock,
        bool skipReplayReservation)
    {
        _configuration = configuration;
        _replayGuard = replayGuard;
        _clock = clock;
        _skipReplayReservation = skipReplayReservation;
    }

    internal static StripeHmacPaymentAdapter ForPreReservedWebhook(
        IConfiguration configuration,
        IWebhookReplayGuard replayGuard,
        TimeProvider clock) =>
        new(configuration, replayGuard, clock, skipReplayReservation: true);

    public string Provider => "stripe";

    public Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var options = new PaymentProviderOptions();
        _configuration.GetSection(PaymentProviderOptions.SectionName).Bind(options);
        if (!options.Stripe.IsConfigured())
            throw new FinancialContractException("psp_provider_contract");

        if (string.IsNullOrWhiteSpace(opaqueEvidence))
            throw new FinancialContractException("unverified_event");

        StripeSignedEvidenceEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<StripeSignedEvidenceEnvelope>(opaqueEvidence, StrictJson);
        }
        catch (JsonException)
        {
            throw new FinancialContractException("unverified_event");
        }

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.SignatureHeader) || string.IsNullOrWhiteSpace(envelope.Payload))
            throw new FinancialContractException("unverified_event");

        var rawBody = Encoding.UTF8.GetBytes(envelope.Payload);
        var nowUtc = _clock.GetUtcNow();
        var verified = HmacSha256WebhookVerifier.VerifyTimestampedPayload(
            options.Stripe.WebhookSigningSecret,
            envelope.SignatureHeader,
            rawBody,
            nowUtc);

        if (!verified.IsVerified)
            throw new FinancialContractException("unverified_event");

        if (!TryNormalizePayload(rawBody, out var payload) || payload is null
            || !Enum.TryParse<PaymentOutcome>(payload.Outcome, ignoreCase: true, out var outcome))
        {
            throw new FinancialContractException("unverified_event");
        }

        if (!_skipReplayReservation)
        {
            var intentHash = Convert.ToHexStringLower(SHA256.HashData(rawBody));
            if (!_replayGuard.TryReserve(Provider, payload.EventId.Trim(), intentHash, nowUtc, out var rejectionReason)
                && rejectionReason == WebhookVerificationDecision.PayloadMismatch)
            {
                throw new FinancialContractException("event_replay_conflict");
            }
        }

        return Task.FromResult(new VerifiedPaymentEvent(
            Provider: Provider,
            EventId: payload.EventId.Trim(),
            TransactionId: payload.TransactionId.Trim(),
            Purchase: payload.PurchaseId,
            Account: payload.AccountId,
            Product: payload.Product.Trim(),
            Currency: payload.Currency.Trim().ToUpperInvariant(),
            MinorUnits: payload.MinorUnits,
            Outcome: outcome,
            EffectiveAt: payload.EffectiveAt,
            ExpiresAt: payload.ExpiresAt));
    }

    internal static bool TryNormalizePayload(byte[] rawBody, out StripeVerifiedEventPayload? payload)
    {
        payload = null;
        if (rawBody is null || rawBody.Length == 0)
            return false;

        try
        {
            var direct = JsonSerializer.Deserialize<StripeVerifiedEventPayload>(rawBody, StrictJson);
            if (IsValidPayload(direct))
            {
                payload = direct;
                return true;
            }
        }
        catch (JsonException)
        {
            // Fall through to check native Stripe Event envelope format below.
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetString(root, "id", out var eventId)
                || !TryGetString(root, "type", out var eventType)
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("object", out var obj)
                || obj.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var mappedOutcome = eventType switch
            {
                "checkout.session.completed" or "payment_intent.succeeded" or "invoice.paid" => "Successful",
                "charge.refunded" => "Refunded",
                "charge.dispute.created" => "Chargeback",
                "payment_intent.payment_failed" => "Failed",
                _ => null
            };
            if (mappedOutcome is null)
                return false;

            if (!obj.TryGetProperty("metadata", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return false;

            if (!TryGetGuid(meta, "purchase_id", out var purchaseId)
                || !TryGetGuid(meta, "account_id", out var accountId)
                || !TryGetString(meta, "product", out var product))
            {
                return false;
            }

            if (!TryGetString(obj, "currency", out var currency))
                return false;

            var minorUnits = 0;
            if (obj.TryGetProperty("amount_total", out var atEl) && atEl.TryGetInt32(out var atVal))
                minorUnits = atVal;
            else if (obj.TryGetProperty("amount_received", out var arEl) && arEl.TryGetInt32(out var arVal))
                minorUnits = arVal;
            else if (obj.TryGetProperty("amount", out var amEl) && amEl.TryGetInt32(out var amVal))
                minorUnits = amVal;

            var txId = TryGetString(obj, "payment_intent", out var pi)
                ? pi
                : TryGetString(obj, "id", out var oid) ? oid : string.Empty;

            var candidate = new StripeVerifiedEventPayload(
                EventId: eventId,
                TransactionId: txId,
                PurchaseId: purchaseId,
                AccountId: accountId,
                Product: product,
                Currency: currency,
                MinorUnits: minorUnits,
                Outcome: mappedOutcome);

            if (!IsValidPayload(candidate))
                return false;

            payload = candidate;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidPayload(StripeVerifiedEventPayload? candidate) =>
        candidate is not null
        && !string.IsNullOrWhiteSpace(candidate.EventId)
        && !string.IsNullOrWhiteSpace(candidate.TransactionId)
        && candidate.PurchaseId != Guid.Empty
        && candidate.AccountId != Guid.Empty
        && !string.IsNullOrWhiteSpace(candidate.Product)
        && !string.IsNullOrWhiteSpace(candidate.Currency)
        && candidate.MinorUnits > 0
        && !string.IsNullOrWhiteSpace(candidate.Outcome)
        && Enum.TryParse<PaymentOutcome>(candidate.Outcome, ignoreCase: true, out _);

    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        var s = el.GetString();
        if (string.IsNullOrWhiteSpace(s))
            return false;
        value = s.Trim();
        return true;
    }

    private static bool TryGetGuid(JsonElement obj, string name, out Guid value)
    {
        value = Guid.Empty;
        return TryGetString(obj, name, out var raw) && Guid.TryParse(raw, out value) && value != Guid.Empty;
    }

    internal static string CreateSignedEnvelope(
        string signingSecret,
        long unixTimestampSeconds,
        StripeVerifiedEventPayload payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var signatureHeader = HmacSha256WebhookVerifier.ComputeTimestampedSignatureHeader(
            signingSecret,
            unixTimestampSeconds,
            Encoding.UTF8.GetBytes(json));
        return JsonSerializer.Serialize(new StripeSignedEvidenceEnvelope(signatureHeader, json));
    }

    internal sealed record StripeSignedEvidenceEnvelope(string SignatureHeader, string Payload);

    internal sealed record StripeVerifiedEventPayload(
        string EventId,
        string TransactionId,
        Guid PurchaseId,
        Guid AccountId,
        string Product,
        string Currency,
        int MinorUnits,
        string Outcome,
        DateTimeOffset? EffectiveAt = null,
        DateTimeOffset? ExpiresAt = null);
}

/// <summary>
/// Server-only Stripe Checkout Session configuration readiness check (<c>B05-T09</c>).
/// Fails closed when <c>Payments:Providers:Stripe:ApiKey</c> is absent or unapproved.
/// </summary>
public static class StripeCheckoutSessionBoundary
{
    public sealed record StripeCheckoutIntentRequest(Guid AccountId, Guid PurchaseId, string ProductId, string Currency, int MinorUnits);

    public static void EnsureCheckoutReady(IConfiguration configuration, StripeCheckoutIntentRequest request)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(request);

        var options = new PaymentProviderOptions();
        configuration.GetSection(PaymentProviderOptions.SectionName).Bind(options);
        if (!options.Stripe.IsConfigured()
            || options.Stripe.ApiKey.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
            || options.Stripe.ApiKey.Contains("replace", StringComparison.OrdinalIgnoreCase))
        {
            throw new FinancialContractException("psp_provider_contract");
        }

        if (request.AccountId == Guid.Empty
            || request.PurchaseId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.ProductId)
            || string.IsNullOrWhiteSpace(request.Currency)
            || request.MinorUnits <= 0)
        {
            throw new FinancialContractException("invalid_checkout_request");
        }
    }
}
