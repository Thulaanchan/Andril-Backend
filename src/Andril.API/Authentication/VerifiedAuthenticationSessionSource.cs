using System.Data;
using System.Globalization;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Accounts;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Authentication;

// Uses the successful canonical JWT + live confirmed-identity authentication
// pipeline and fresh owner-authoritative provider projection, not raw JWT parsing.
// No token/credential is accepted as a method argument or stored by this service.
internal sealed class VerifiedAuthenticationSessionSource(ICurrentUser currentUser,
    IOnboardingIdentity confirmed, IHttpContextAccessor http, IAccountRepository accounts,
    AccountsDbContext db, IProviderCurrentSessionReader provider, IConfiguration configuration,
    TimeProvider clock) : ITrustedProviderSessionSource
{
    public async Task<VerifiedProviderSession?> ReadAsync(CancellationToken ct)
    {
        var context = http.HttpContext;
        var principal = context?.User;
        var subject = VerifiedUserSubject.GetId(principal);
        if (subject is not Guid id || !currentUser.IsAuthenticated || currentUser.UserId != id
            || principal?.Identity?.IsAuthenticated != true || !confirmed.IsConfirmedFor(id)
            || context!.Features.Get<ConfirmedIdentityFeature>()?.Subject != id) return null;
        var sessions = principal.FindAll("session_id").ToArray();
        var expirations = principal.FindAll("exp").ToArray();
        var issuers = principal.FindAll("iss").ToArray();
        var audiences = principal.FindAll("aud").ToArray();
        var options = configuration.GetSection("SupabaseAuth").Get<SupabaseAuthOptions>() ?? new();
        if (!options.TryGetIssuer(out var issuer) || issuers.Length != 1 || issuers[0].Value != issuer
            || audiences.Length != 1 || audiences[0].Value != options.Audience
            || sessions.Length != 1 || !Guid.TryParse(sessions[0].Value, out var session) || session == Guid.Empty
            || expirations.Length != 1 || !long.TryParse(expirations[0].Value,
                NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return null;
        DateTimeOffset expiry;
        try { expiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return null; }
        if (expiry <= clock.GetUtcNow()) return null;

        // Account is resolved from verified subject under the canonical Accounts
        // operation-grant interceptor. No account root or owner state is created.
        if (db.Database.CurrentTransaction is not null) return null;
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.subject', {id.ToString()}, true)", ct);
            var account = await accounts.FindBySubjectAsync(id, ct);
            if (account is null || account.Id == Guid.Empty || account.SupabaseUserId != id) return null;
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('andril.account', {account.Id.ToString()}, true)", ct);
            var owner = await db.Set<AccountOwnerStateRow>().AsNoTracking().SingleOrDefaultAsync(x => x.AccountId == account.Id, ct);
            if (owner?.State != "Active") return null;
            var observation = await provider.ReadAsync(id, session, ct);
            if (!observation.Valid || observation.Subject != id || observation.Session != session
                || string.IsNullOrWhiteSpace(observation.Checkpoint)) return null;
            if (observation.ValidUntil is { } horizon && horizon < expiry) expiry = horizon;
            // JWT exp is a signed provider-derived upper bound, including when
            // provider policy has no finite additional horizon. No local TTL.
            if (expiry <= clock.GetUtcNow() || http.HttpContext != context || context.User != principal
                || currentUser.UserId != id || !currentUser.IsAuthenticated || !confirmed.IsConfirmedFor(id)
                || VerifiedUserSubject.GetId(context.User) != id) return null;
            await tx.RollbackAsync(ct);
            return new(id, account.Id, session, expiry, observation.Checkpoint);
        }
    }
}
