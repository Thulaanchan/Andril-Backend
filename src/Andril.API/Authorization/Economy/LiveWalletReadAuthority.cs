using System.Data.Common;
using System.Globalization;
using System.Net.Http.Headers;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Economy;

// Read-only authority. It cannot authorize settlement, purchases or entitlement
// writes. Missing local records or a missing/unavailable current provider source
// always deny; no legacy bootstrap or eligibility write occurs during a read.
internal sealed class LiveWalletReadAuthority(ICurrentUser currentUser,IOnboardingIdentity confirmed,
    IHttpContextAccessor accessor,ISupabaseUserVerifier users,IProviderCurrentSessionReader provider) : IPhase04FinancialAuthority
{
    private WalletAuthorityRequest? bound;
    private DateTimeOffset expiry;
    private string? protectedToken;
    private DbTransaction? boundTransaction;
    private AccountAuthorityObservation? observedAccount;
    private SessionAuthorityObservation? observedSession;

    public Task<SettlementPermission> BindSettlementAsync(ModuleSettlementRequest request,DbConnection connection,
        DbTransaction transaction,CancellationToken token) => throw new FinancialContractException("permission");

    public async Task RequirePurchaseAsync(Guid account,bool userInitiated,DbConnection connection,
        DbTransaction transaction,CancellationToken token)
    {
        if (userInitiated) throw new FinancialContractException("permission");
        var request=ReadBinding(account);
        if (bound is not null && (bound!=request || !ReferenceEquals(boundTransaction,transaction)))
            throw new AccountAuthenticationRequiredException();
        bound=request; boundTransaction=transaction;
        await VerifyAsync(connection,transaction,token);
    }

    public async Task RequireCurrentAsync(DbConnection connection,DbTransaction transaction,CancellationToken token)
    {
        if (bound is null || !ReferenceEquals(boundTransaction,transaction))
            throw new FinancialContractException("authority_transaction_contract");
        if (ReadBinding(bound.Account)!=bound) throw new AccountAuthenticationRequiredException();
        await VerifyAsync(connection,transaction,token);
    }

    private WalletAuthorityRequest ReadBinding(Guid account)
    {
        var context=accessor.HttpContext;
        if (context is not null && (!HttpMethods.IsGet(context.Request.Method)
            || !context.Request.Path.Equals(new PathString("/api/v1/economy/wallet"),StringComparison.OrdinalIgnoreCase)))
            throw new FinancialContractException("permission");
        if (context is null || account==Guid.Empty || !currentUser.IsAuthenticated
            || currentUser.UserId is not Guid subject || subject==Guid.Empty || !confirmed.IsConfirmedFor(subject))
            throw new AccountAuthenticationRequiredException();
        var sessions=context.User.FindAll("session_id").ToArray(); var expirations=context.User.FindAll("exp").ToArray();
        if (sessions.Length!=1 || !Guid.TryParse(sessions[0].Value,out var session) || session==Guid.Empty
            || expirations.Length!=1 || !long.TryParse(expirations[0].Value,NumberStyles.None,CultureInfo.InvariantCulture,out var seconds)
            || !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(),out var header)
            || !header.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(header.Parameter))
            throw new AccountAuthenticationRequiredException();
        DateTimeOffset tokenExpiry;
        try { tokenExpiry=DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { throw new AccountAuthenticationRequiredException(); }
        if (protectedToken is not null && (protectedToken!=header.Parameter || expiry!=tokenExpiry))
            throw new AccountAuthenticationRequiredException();
        protectedToken=header.Parameter; expiry=tokenExpiry;
        return new(subject,account,session);
    }

    private async Task VerifyAsync(DbConnection connection,DbTransaction transaction,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request=bound ?? throw new AccountAuthenticationRequiredException();
        if (ReadBinding(request.Account)!=request) throw new AccountAuthenticationRequiredException();
        var observations=await PostgresAuthorityRegistry.ReadAsync(connection,transaction,request,true,token);
        var identity=await users.VerifyAsync(request.Subject,protectedToken!,token);
        if (identity==SupabaseUserVerification.Unauthorized) throw new AccountAuthenticationRequiredException();
        if (identity==SupabaseUserVerification.Unconfirmed) throw new FinancialContractException("identity");
        if (identity!=SupabaseUserVerification.Confirmed) throw new FinancialContractException("provider_session_contract");
        var upstream=await provider.ReadAsync(request.Subject,request.Session,token);
        await using var clock=PostgresAuthorityRegistry.Command(connection,transaction,"SELECT clock_timestamp()");
        var rawNow=await clock.ExecuteScalarAsync(token);
        var now=rawNow switch { DateTimeOffset value=>value, DateTime value=>new DateTimeOffset(value),
            _=>throw new FinancialContractException("authority_clock_contract") };
        token.ThrowIfCancellationRequested();
        if (ReadBinding(request.Account)!=request || expiry<=now) throw new AccountAuthenticationRequiredException();
        if (!upstream.Valid || upstream.Subject!=request.Subject || upstream.Session!=request.Session
            || upstream.ValidUntil is { } until && until<=now)
            throw new AccountAuthenticationRequiredException();
        if (string.IsNullOrWhiteSpace(upstream.Checkpoint)) throw new FinancialContractException("provider_session_contract");
        var decision=WalletAuthorityPrerequisites.Check(request,observations.Session,observations.Account,now);
        if (decision==WalletAuthorityPrerequisiteResult.Unavailable) throw new FinancialContractException("financial_authority_contract");
        if (decision!=WalletAuthorityPrerequisiteResult.Satisfied) throw new FinancialContractException("permission");
        if (observedAccount is not null && (observedAccount!=observations.Account || observedSession!=observations.Session))
            throw new FinancialContractException("permission");
        observedAccount=observations.Account; observedSession=observations.Session;
    }
}
