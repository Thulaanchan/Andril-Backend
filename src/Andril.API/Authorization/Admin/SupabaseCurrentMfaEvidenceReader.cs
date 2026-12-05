using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Andril.API.Authentication;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Authentication;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Admin;

public enum SupabaseMfaFactorVerification
{
    Verified = 0,
    MissingOrUnverified = 1,
    Unauthorized = 2,
    Unavailable = 3
}

/// <summary>
/// Upstream verification boundary ensuring the authenticated Supabase user holds a verified
/// MFA factor matching the current session's AMR claim (`B04-T02`).
/// </summary>
public interface ISupabaseMfaFactorVerifier
{
    Task<SupabaseMfaFactorVerification> VerifyVerifiedMfaFactorAsync(
        Guid subject,
        string accessToken,
        IReadOnlyCollection<string> claimedAmrMethods,
        CancellationToken cancellationToken);
}

/// <summary>
/// Public current-session validity boundary bridged to the internal provider session projection
/// (`IProviderCurrentSessionReader`) when provisioned (`B04-T02`).
/// </summary>
public interface IAdminProviderSessionValidator
{
    Task<bool> IsCurrentSessionActiveAsync(Guid subject, Guid sessionId, CancellationToken cancellationToken);
}

internal sealed class BridgeAdminProviderSessionValidator(
    TimeProvider clock,
    IProviderCurrentSessionReader? sessionReader = null,
    Func<Guid, Guid, CancellationToken, Task<bool>>? ownerSessionActive = null) : IAdminProviderSessionValidator
{
    public async Task<bool> IsCurrentSessionActiveAsync(
        Guid subject,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (sessionReader is null || ownerSessionActive is null)
            return false;

        try
        {
            var session = await sessionReader.ReadAsync(subject, sessionId, cancellationToken);
            var now = clock.GetUtcNow();
            return session.Valid &&
                session.Subject == subject &&
                session.Session == sessionId &&
                !string.IsNullOrWhiteSpace(session.Checkpoint) &&
                (session.ValidUntil is not { } until || until > now) &&
                await ownerSessionActive(subject, sessionId, cancellationToken);
        }
        catch (FinancialContractException)
        {
            return false;
        }
    }
}

internal sealed class HttpSupabaseMfaFactorVerifier(
    HttpClient http,
    IConfiguration configuration,
    TimeProvider clock,
    IWebHostEnvironment? environment = null,
    bool isDevelopment = false) : ISupabaseMfaFactorVerifier
{
    public async Task<SupabaseMfaFactorVerification> VerifyVerifiedMfaFactorAsync(
        Guid subject,
        string accessToken,
        IReadOnlyCollection<string> claimedAmrMethods,
        CancellationToken cancellationToken)
    {
        if (subject == Guid.Empty || string.IsNullOrWhiteSpace(accessToken) || claimedAmrMethods.Count == 0)
            return SupabaseMfaFactorVerification.Unauthorized;

        var settings = configuration.GetSection("SupabaseAuth").Get<SupabaseAuthOptions>() ?? new();
        var publicKey = configuration["SupabaseIdentity:PublishableKey"];
        var dev = isDevelopment || environment?.IsDevelopment() == true;
        var loopbackQa = dev && settings.AllowLoopbackQaIssuer;
        if (!settings.TryGetIssuer(out var issuer, dev) ||
            publicKey is null ||
            !publicKey.StartsWith("sb_publishable_", StringComparison.Ordinal) ||
            publicKey.Length <= 15 ||
            publicKey.Any(char.IsWhiteSpace) ||
            publicKey.Any(char.IsControl))
        {
            return SupabaseMfaFactorVerification.Unavailable;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                SupabaseAuthOptions.AuthEndpoint(issuer, "/user", loopbackQa));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Add("apikey", publicKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                return SupabaseMfaFactorVerification.Unauthorized;

            if (response.StatusCode != HttpStatusCode.OK)
                return SupabaseMfaFactorVerification.Unavailable;

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
            var user = document.RootElement;
            if (user.ValueKind != JsonValueKind.Object ||
                !user.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String ||
                !id.TryGetGuid(out var actualSubject) ||
                actualSubject != subject ||
                !user.TryGetProperty("is_anonymous", out var anonymous) ||
                anonymous.ValueKind != JsonValueKind.False ||
                !user.TryGetProperty("role", out var role) ||
                role.ValueKind != JsonValueKind.String ||
                role.GetString() != "authenticated" ||
                !user.TryGetProperty("aud", out var audience) ||
                audience.ValueKind != JsonValueKind.String ||
                audience.GetString() != "authenticated")
            {
                return SupabaseMfaFactorVerification.Unauthorized;
            }

            var hasEmail = user.TryGetProperty("email", out var email) &&
                email.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(email.GetString());
            DateTimeOffset? confirmedAt = null;
            if (user.TryGetProperty("email_confirmed_at", out var ts) && ts.ValueKind != JsonValueKind.Null)
            {
                if (ts.ValueKind != JsonValueKind.String || !ts.TryGetDateTimeOffset(out var parsed))
                    return SupabaseMfaFactorVerification.Unavailable;
                confirmedAt = parsed;
            }

            if (!new ConfirmedUserEvidence(actualSubject, false, hasEmail, confirmedAt).IsConfirmedFor(subject, clock.GetUtcNow()))
                return SupabaseMfaFactorVerification.MissingOrUnverified;

            if (!user.TryGetProperty("factors", out var factors) || factors.ValueKind != JsonValueKind.Array)
                return SupabaseMfaFactorVerification.MissingOrUnverified;

            foreach (var factor in factors.EnumerateArray())
            {
                if (factor.ValueKind != JsonValueKind.Object)
                    continue;

                var hasId = factor.TryGetProperty("id", out var factorId) &&
                    factorId.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(factorId.GetString());
                var status = factor.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String
                    ? statusEl.GetString()
                    : null;
                var factorType = factor.TryGetProperty("factor_type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                    ? typeEl.GetString()
                    : null;

                if (hasId &&
                    string.Equals(status, "verified", StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(factorType) &&
                    SupabaseCurrentMfaEvidenceReader.FactorMatchesAmr(factorType, claimedAmrMethods))
                {
                    return SupabaseMfaFactorVerification.Verified;
                }
            }

            return SupabaseMfaFactorVerification.MissingOrUnverified;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SupabaseMfaFactorVerification.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return SupabaseMfaFactorVerification.Unavailable;
        }
    }
}

/// <summary>
/// Canonical current-session MFA evidence reader bound to the active verified Supabase JWT,
/// upstream verified factor record, session freshness/expiry, and optional provider session revocation projection (`B04-T02`).
/// Never trusts client-supplied MFA headers, boolean claims, or cached roles.
/// </summary>
public sealed class SupabaseCurrentMfaEvidenceReader(
    ICurrentUser currentUser,
    IOnboardingIdentity confirmedIdentity,
    IHttpContextAccessor httpContextAccessor,
    ISupabaseMfaFactorVerifier factorVerifier,
    IConfiguration configuration,
    TimeProvider clock,
    IAdminProviderSessionValidator? sessionValidator = null) : IAdminCurrentMfaEvidenceReader
{
    public const int DefaultMaxAgeSeconds = 900;
    public const int MinAllowedMaxAgeSeconds = 60;
    public const int MaxAllowedMaxAgeSeconds = 3600;

    public async Task<bool> HasCurrentMfaAsync(Guid verifiedSubject, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (verifiedSubject == Guid.Empty)
            return false;

        var context = httpContextAccessor.HttpContext;
        if (context is null ||
            VerifiedUserSubject.GetId(context.User) != verifiedSubject ||
            !currentUser.IsAuthenticated ||
            currentUser.UserId != verifiedSubject ||
            !confirmedIdentity.IsConfirmedFor(verifiedSubject))
        {
            return false;
        }

        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter))
        {
            return false;
        }

        if (!TryGetConfiguredMaxAge(out var maxAge))
            return false;

        var now = clock.GetUtcNow();
        if (!TryValidateJwtSessionAndExpiry(context, now, out var sessionId) ||
            !TryExtractFreshAal2AmrMethods(context, now, maxAge, out var methods))
        {
            return false;
        }

        if (sessionValidator is null ||
            !await sessionValidator.IsCurrentSessionActiveAsync(verifiedSubject, sessionId, cancellationToken))
        {
            return false;
        }

        var upstream = await factorVerifier.VerifyVerifiedMfaFactorAsync(
            verifiedSubject,
            header.Parameter,
            methods,
            cancellationToken);
        if (upstream != SupabaseMfaFactorVerification.Verified)
            return false;

        if (!await sessionValidator.IsCurrentSessionActiveAsync(verifiedSubject, sessionId, cancellationToken))
            return false;

        // Revalidate identity, token expiry, MFA freshness, and session binding after upstream I/O.
        var postIoNow = clock.GetUtcNow();
        return VerifiedUserSubject.GetId(httpContextAccessor.HttpContext?.User) == verifiedSubject &&
            currentUser.IsAuthenticated &&
            currentUser.UserId == verifiedSubject &&
            confirmedIdentity.IsConfirmedFor(verifiedSubject) &&
            TryValidateJwtSessionAndExpiry(context, postIoNow, out var currentSessionId) &&
            currentSessionId == sessionId &&
            TryExtractFreshAal2AmrMethods(context, postIoNow, maxAge, out _);
    }

    private bool TryGetConfiguredMaxAge(out TimeSpan maxAge)
    {
        maxAge = TimeSpan.FromSeconds(DefaultMaxAgeSeconds);
        var raw = configuration["Admin:Mfa:MaxAgeSeconds"];
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ||
            seconds < MinAllowedMaxAgeSeconds ||
            seconds > MaxAllowedMaxAgeSeconds)
        {
            return false;
        }

        maxAge = TimeSpan.FromSeconds(seconds);
        return true;
    }

    private static bool TryValidateJwtSessionAndExpiry(HttpContext context, DateTimeOffset now, out Guid sessionId)
    {
        sessionId = Guid.Empty;
        var expirations = context.User.FindAll("exp").ToArray();
        if (expirations.Length != 1 ||
            !long.TryParse(expirations[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var expSeconds))
        {
            return false;
        }

        try
        {
            if (DateTimeOffset.FromUnixTimeSeconds(expSeconds) <= now)
                return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        var sessions = context.User.FindAll("session_id").ToArray();
        return sessions.Length == 1 &&
            Guid.TryParse(sessions[0].Value, out sessionId) &&
            sessionId != Guid.Empty;
    }

    private static bool TryExtractFreshAal2AmrMethods(
        HttpContext context,
        DateTimeOffset now,
        TimeSpan maxAge,
        out IReadOnlyCollection<string> methods)
    {
        methods = [];
        var aalClaims = context.User.FindAll("aal").ToArray();
        if (aalClaims.Length != 1 || !string.Equals(aalClaims[0].Value, "aal2", StringComparison.Ordinal))
            return false;

        var amrClaims = context.User.FindAll("amr").ToArray();
        if (amrClaims.Length == 0)
            return false;

        var validMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in amrClaims)
        {
            if (string.IsNullOrWhiteSpace(claim.Value))
                continue;

            var trimmed = claim.Value.Trim();
            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 8 });
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                            CollectAmrElement(el, now, maxAge, validMethods);
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        CollectAmrElement(doc.RootElement, now, maxAge, validMethods);
                    }
                }
                catch (JsonException)
                {
                    return false;
                }
            }
        }

        if (validMethods.Count == 0)
            return false;

        methods = validMethods.ToArray();
        return true;
    }

    private static void CollectAmrElement(
        JsonElement el,
        DateTimeOffset now,
        TimeSpan maxAge,
        HashSet<string> destination)
    {
        if (el.ValueKind != JsonValueKind.Object ||
            !el.TryGetProperty("method", out var methodEl) ||
            methodEl.ValueKind != JsonValueKind.String ||
            !el.TryGetProperty("timestamp", out var tsEl) ||
            tsEl.ValueKind != JsonValueKind.Number ||
            !tsEl.TryGetInt64(out var unixSeconds))
        {
            return;
        }

        var method = NormalizeMethod(methodEl.GetString());
        if (method is null)
            return;

        DateTimeOffset authTime;
        try
        {
            authTime = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }

        if (authTime > now.AddSeconds(30) || now - authTime > maxAge)
            return;

        destination.Add(method);
    }

    private static string? NormalizeMethod(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "totp" or "mfa/totp" => "totp",
        "webauthn" or "mfa/webauthn" => "webauthn",
        "phone" or "mfa/phone" => "phone",
        _ => null
    };

    internal static bool FactorMatchesAmr(string factorType, IReadOnlyCollection<string> amrMethods)
    {
        var normalized = NormalizeMethod(factorType);
        return normalized is not null && amrMethods.Contains(normalized, StringComparer.OrdinalIgnoreCase);
    }
}
