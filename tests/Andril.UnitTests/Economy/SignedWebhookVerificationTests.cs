using System.Text;
using Andril.Economy.Payments;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class SignedWebhookVerificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void HmacSha256WebhookVerifier_AcceptsValidSignatureWithinWindow_AndRejectsTamperedOrStalePayloads()
    {
        const string secret = "whsec_test_signing_key_must_stay_private";
        var body = Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"type\":\"checkout.session.completed\"}");
        var header = HmacSha256WebhookVerifier.ComputeTimestampedSignatureHeader(secret, Now.ToUnixTimeSeconds(), body);

        var ok = HmacSha256WebhookVerifier.VerifyTimestampedPayload(secret, header, body, Now.AddMinutes(1));
        Assert.True(ok.IsVerified);
        Assert.Equal(WebhookVerificationDecision.Verified, ok.Decision);

        var tampered = HmacSha256WebhookVerifier.VerifyTimestampedPayload(
            secret, header, Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"type\":\"refunded\"}"), Now.AddMinutes(1));
        Assert.False(tampered.IsVerified);
        Assert.Equal(WebhookVerificationDecision.InvalidSignature, tampered.Decision);

        var expired = HmacSha256WebhookVerifier.VerifyTimestampedPayload(secret, header, body, Now.AddMinutes(10));
        Assert.False(expired.IsVerified);
        Assert.Equal(WebhookVerificationDecision.TimestampOutsideWindow, expired.Decision);

        var future = HmacSha256WebhookVerifier.VerifyTimestampedPayload(secret, header, body, Now.AddMinutes(-10));
        Assert.False(future.IsVerified);
        Assert.Equal(WebhookVerificationDecision.TimestampOutsideWindow, future.Decision);

        var missingSecret = HmacSha256WebhookVerifier.VerifyTimestampedPayload(" ", header, body, Now);
        Assert.False(missingSecret.IsVerified);
        Assert.Equal(WebhookVerificationDecision.UnconfiguredSecret, missingSecret.Decision);
    }

    [Fact]
    public void WebhookReplayGuard_DetectsDuplicateAndConflictingEventReplays()
    {
        var guard = new InMemoryWebhookReplayGuard();

        Assert.True(guard.TryReserve("stripe", "evt_100", "HASH_A", Now, out var first));
        Assert.Equal(WebhookVerificationDecision.Verified, first);

        Assert.False(guard.TryReserve("stripe", "evt_100", "HASH_A", Now.AddSeconds(5), out var duplicate));
        Assert.Equal(WebhookVerificationDecision.DuplicateReplay, duplicate);

        Assert.False(guard.TryReserve("stripe", "evt_100", "HASH_B", Now.AddSeconds(5), out var conflict));
        Assert.Equal(WebhookVerificationDecision.PayloadMismatch, conflict);

        // Distinct provider namespace with identical event ID succeeds independently.
        Assert.True(guard.TryReserve("apple_app_store", "evt_100", "HASH_A", Now, out _));
    }
}
