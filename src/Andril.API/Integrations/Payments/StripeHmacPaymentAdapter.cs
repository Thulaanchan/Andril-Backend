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
/// (<see cref="FinancialContractException"/> <c>psp_provider_contract</c>). Never trusts unsigned caller evidence
/// or skips replay protection (<c>B04-T17</c>).
/// </summary>
internal sealed class StripeHmacPaymentAdapter(
    IConfiguration configuration,
    IWebhookReplayGuard replayGuard,
    TimeProvider clock) : IPhase04NamedPaymentAdapter, IPhase04PaymentAdapter
{
    private static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string Provider => "stripe";

    public Task<VerifiedPaymentEvent> VerifyAsync(string opaqueEvidence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var options = new PaymentProviderOptions();
        configuration.GetSection(PaymentProviderOptions.SectionName).Bind(options);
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
        var nowUtc = clock.GetUtcNow();
        var verified = HmacSha256WebhookVerifier.VerifyTimestampedPayload(
            options.Stripe.WebhookSigningSecret,
            envelope.SignatureHeader,
            rawBody,
            nowUtc);

        if (!verified.IsVerified)
            throw new FinancialContractException("unverified_event");

        StripeVerifiedEventPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<StripeVerifiedEventPayload>(rawBody, StrictJson);
        }
        catch (JsonException)
        {
            throw new FinancialContractException("unverified_event");
        }

        if (payload is null
            || string.IsNullOrWhiteSpace(payload.EventId)
            || string.IsNullOrWhiteSpace(payload.TransactionId)
            || payload.PurchaseId == Guid.Empty
            || payload.AccountId == Guid.Empty
            || string.IsNullOrWhiteSpace(payload.Product)
            || string.IsNullOrWhiteSpace(payload.Currency)
            || payload.MinorUnits <= 0
            || string.IsNullOrWhiteSpace(payload.Outcome)
            || !Enum.TryParse<PaymentOutcome>(payload.Outcome, ignoreCase: true, out var outcome))
        {
            throw new FinancialContractException("unverified_event");
        }

        var intentHash = Convert.ToHexStringLower(SHA256.HashData(rawBody));
        if (!replayGuard.TryReserve(Provider, payload.EventId.Trim(), intentHash, nowUtc, out var rejectionReason)
            && rejectionReason == WebhookVerificationDecision.PayloadMismatch)
        {
            throw new FinancialContractException("event_replay_conflict");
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
