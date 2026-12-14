using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net.Http.Headers;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Economy.VirtualGifts;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;

namespace Andril.API.Authorization.Economy;

/// <summary>
/// Full live financial authority enforcing server-authoritative authentication,
/// current session freshness, lifecycle eligibility, recipient verification,
/// policy-version acknowledgments, and transaction limits for both reads and
/// mutations (FA01–FA07, P10–P21, P44–P45).
/// </summary>
internal sealed class LiveFinancialAuthority(
    ICurrentUser currentUser,
    IOnboardingIdentity confirmed,
    IHttpContextAccessor accessor,
    ISupabaseUserVerifier users,
    IProviderCurrentSessionReader provider,
    IVirtualGiftCatalog? giftCatalog = null,
    IPolicyCatalogProvider? policyCatalog = null,
    IPhase04GiftRecipientAuthorization? giftRecipientAuthorization = null) : IPhase04FinancialAuthority
{
    private readonly IVirtualGiftCatalog gifts = giftCatalog ?? new ConfiguredVirtualGiftCatalog();
    private WalletAuthorityRequest? bound;
    private DateTimeOffset expiry;
    private string? protectedToken;
    private DbTransaction? boundTransaction;
    private AccountAuthorityObservation? observedAccount;
    private SessionAuthorityObservation? observedSession;
    private (string TermsVersion, string PrivacyVersion)? observedPolicies;

    internal static long ResolveGiftPrice(IVirtualGiftCatalog catalog, string product) =>
        catalog.FindGift(product)?.CoinCost ?? 0;

    public async Task<SettlementPermission> BindSettlementAsync(
        ModuleSettlementRequest request,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);

        if (request.Subject == Guid.Empty || request.RecipientProfile == Guid.Empty || request.RequestKey == Guid.Empty
            || request.Module is not ("learning" or "hobbies" or "social")
            || !Enum.IsDefined(request.Kind))
            throw new FinancialContractException("permission");

        // Verify caller authentication and confirmed identity
        var caller = accessor.HttpContext;
        if (caller is null || !currentUser.IsAuthenticated
            || currentUser.UserId is not Guid subject || subject == Guid.Empty || subject != request.Subject
            || !confirmed.IsConfirmedFor(subject))
            throw new AccountAuthenticationRequiredException();

        // 1. Resolve Sender Account from Subject
        Guid senderAccount;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT id FROM andril_identity.accounts WHERE supabase_user_id = @sub";
            var p = cmd.CreateParameter(); p.ParameterName = "sub"; p.Value = subject; cmd.Parameters.Add(p);
            var res = await cmd.ExecuteScalarAsync(token);
            if (res is not Guid accountId || accountId == Guid.Empty)
                throw new FinancialContractException("permission");
            senderAccount = accountId;
        }

        // Bind transaction, current Supabase session, eligibility, standing and policy versions.
        await RequirePurchaseAsync(senderAccount, userInitiated: true, connection, transaction, token);

        // 2. Resolve Sender Profile for the specified module
        Guid senderProfile;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT id FROM andril_identity.private_module_profiles WHERE account_id = @acc AND module = @mod";
            var p1 = cmd.CreateParameter(); p1.ParameterName = "acc"; p1.Value = senderAccount; cmd.Parameters.Add(p1);
            var p2 = cmd.CreateParameter(); p2.ParameterName = "mod"; p2.Value = request.Module; cmd.Parameters.Add(p2);
            var res = await cmd.ExecuteScalarAsync(token);
            if (res is not Guid profId || profId == Guid.Empty)
                throw new FinancialContractException("permission");
            senderProfile = profId;
        }

        // 3. Resolve Recipient Profile & Account for the same module
        Guid recipientAccount;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT account_id FROM andril_identity.private_module_profiles WHERE id = @recProf AND module = @mod";
            var p1 = cmd.CreateParameter(); p1.ParameterName = "recProf"; p1.Value = request.RecipientProfile; cmd.Parameters.Add(p1);
            var p2 = cmd.CreateParameter(); p2.ParameterName = "mod"; p2.Value = request.Module; cmd.Parameters.Add(p2);
            var res = await cmd.ExecuteScalarAsync(token);
            if (res is not Guid recAccId || recAccId == Guid.Empty)
                throw new FinancialContractException("permission");
            recipientAccount = recAccId;
        }

        // Prohibit self-transfer and cross-profile self-settlement
        if (senderAccount == recipientAccount || senderProfile == request.RecipientProfile)
            throw new FinancialContractException("permission");

        if (request.Kind == SettlementKind.Gift)
        {
            if (giftRecipientAuthorization is null)
                throw new FinancialContractException("gift_recipient_contract");
            if (!await giftRecipientAuthorization.IsAuthorizedRecipientAsync(
                    subject, senderProfile, request.RecipientProfile, request.Module, connection, transaction, token))
                throw new FinancialContractException("permission");
        }

        // 4. Verify Recipient Account active lifecycle state
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT state FROM andril_identity.account_owner_states WHERE account_id = @recAcc";
            var p = cmd.CreateParameter(); p.ParameterName = "recAcc"; p.Value = recipientAccount; cmd.Parameters.Add(p);
            var state = await cmd.ExecuteScalarAsync(token) as string;
            if (!string.Equals(state, "Active", StringComparison.OrdinalIgnoreCase))
                throw new FinancialContractException("permission");
        }

        // 5. Enforce Transaction Limits and calculate Coin amount
        long coins;
        long approvedLimit;
        var todayUtc = DateTimeOffset.UtcNow.Date;

        if (request.Kind == SettlementKind.Transfer)
        {
            // Transfer Rules: min 5, max 500, daily 2,000 coins across all modules (UTC reset), fee 0
            if (request.Amount < 5 || request.Amount > 500)
                throw new FinancialContractException("permission");

            long transferredToday;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT COALESCE(SUM(coins), 0) FROM andril_economy.coin_settlements WHERE sender_account = @sender AND kind = 'Transfer' AND created_at >= @today";
                var p1 = cmd.CreateParameter(); p1.ParameterName = "sender"; p1.Value = senderAccount; cmd.Parameters.Add(p1);
                var p2 = cmd.CreateParameter(); p2.ParameterName = "today"; p2.Value = todayUtc; cmd.Parameters.Add(p2);
                transferredToday = Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
            }

            if (transferredToday + request.Amount > 2000)
                throw new FinancialContractException("permission");

            coins = request.Amount;
            approvedLimit = Math.Min(500, 2000 - transferredToday);
        }
        else if (request.Kind == SettlementKind.Gift)
        {
            // Gift Rules: min 1, max 1,000, daily 1,000 coins across all modules
            // Only explicitly supplied active catalogue products establish a price.
            long giftPrice = ResolveGiftPrice(gifts, request.Product);
            if (giftPrice < 1 || giftPrice > 1000)
                throw new FinancialContractException("permission");

            long giftedToday;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT COALESCE(SUM(coins), 0) FROM andril_economy.coin_settlements WHERE sender_account = @sender AND kind = 'Gift' AND created_at >= @today";
                var p1 = cmd.CreateParameter(); p1.ParameterName = "sender"; p1.Value = senderAccount; cmd.Parameters.Add(p1);
                var p2 = cmd.CreateParameter(); p2.ParameterName = "today"; p2.Value = todayUtc; cmd.Parameters.Add(p2);
                giftedToday = Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
            }

            if (giftedToday + giftPrice > 1000)
                throw new FinancialContractException("permission");

            coins = giftPrice;
            approvedLimit = Math.Min(1000, 1000 - giftedToday);
        }
        else
        {
            throw new FinancialContractException("permission");
        }

        return new SettlementPermission(senderAccount, recipientAccount, senderProfile, request.RecipientProfile, coins, approvedLimit);
    }

    public async Task RequirePurchaseAsync(
        Guid account,
        bool userInitiated,
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken token)
    {
        if (account == Guid.Empty) throw new FinancialContractException("permission");
        var request = ReadBinding(account);
        if (bound is not null && (bound != request || !ReferenceEquals(boundTransaction, transaction)))
            throw new AccountAuthenticationRequiredException();
        bound = request;
        boundTransaction = transaction;
        await VerifyAsync(connection, transaction, token, userInitiated);
    }

    public async Task RequireCurrentAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken token)
    {
        if (bound is null || !ReferenceEquals(boundTransaction, transaction))
            throw new FinancialContractException("authority_transaction_contract");
        if (ReadBinding(bound.Account) != bound)
            throw new AccountAuthenticationRequiredException();
        await VerifyAsync(connection, transaction, token, false);
    }

    private WalletAuthorityRequest ReadBinding(Guid account)
    {
        var context = accessor.HttpContext;
        if (context is not null && !context.Request.Path.StartsWithSegments("/api/v1/economy", StringComparison.OrdinalIgnoreCase))
            throw new FinancialContractException("permission");
        if (context is null || account == Guid.Empty || !currentUser.IsAuthenticated
            || currentUser.UserId is not Guid subject || subject == Guid.Empty || !confirmed.IsConfirmedFor(subject))
            throw new AccountAuthenticationRequiredException();
        var sessions = context.User.FindAll("session_id").ToArray();
        var expirations = context.User.FindAll("exp").ToArray();
        if (sessions.Length != 1 || !Guid.TryParse(sessions[0].Value, out var session) || session == Guid.Empty
            || expirations.Length != 1 || !long.TryParse(expirations[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(header.Parameter))
            throw new AccountAuthenticationRequiredException();
        DateTimeOffset tokenExpiry;
        try { tokenExpiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { throw new AccountAuthenticationRequiredException(); }
        if (protectedToken is not null && (protectedToken != header.Parameter || expiry != tokenExpiry))
            throw new AccountAuthenticationRequiredException();
        protectedToken = header.Parameter;
        expiry = tokenExpiry;
        return new(subject, account, session);
    }

    private async Task VerifyAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken token,
        bool userInitiatedMutation = false)
    {
        token.ThrowIfCancellationRequested();
        var request = bound ?? throw new AccountAuthenticationRequiredException();
        if (ReadBinding(request.Account) != request) throw new AccountAuthenticationRequiredException();

        (string TermsVersion, string PrivacyVersion)? requiredPolicies = null;
        if (userInitiatedMutation || observedPolicies is not null)
        {
            var catalog = policyCatalog ?? throw new FinancialContractException("policy_contract");
            var currentCatalog = catalog.GetCurrent();
            if (!AccountPolicyRecord.ValidVersion(currentCatalog.Terms.Version)
                || !AccountPolicyRecord.ValidVersion(currentCatalog.Privacy.Version))
                throw new FinancialContractException("policy_contract");
            var active = (currentCatalog.Terms.Version, currentCatalog.Privacy.Version);
            if (observedPolicies is { } prior && prior != active)
                throw new FinancialContractException("policy_version_changed");
            requiredPolicies = active;
        }

        var observations = await PostgresAuthorityRegistry.ReadAsync(connection, transaction, request, true, token);
        var identity = await users.VerifyAsync(request.Subject, protectedToken!, token);
        if (identity == SupabaseUserVerification.Unauthorized) throw new AccountAuthenticationRequiredException();
        if (identity == SupabaseUserVerification.Unconfirmed) throw new FinancialContractException("identity");
        if (identity != SupabaseUserVerification.Confirmed) throw new FinancialContractException("provider_session_contract");
        var upstream = await provider.ReadAsync(request.Subject, request.Session, token);
        await using var clock = PostgresAuthorityRegistry.Command(connection, transaction, "SELECT clock_timestamp()");
        var rawNow = await clock.ExecuteScalarAsync(token);
        var now = rawNow switch
        {
            DateTimeOffset value => value,
            DateTime value => new DateTimeOffset(value),
            _ => throw new FinancialContractException("authority_clock_contract")
        };
        token.ThrowIfCancellationRequested();
        if (ReadBinding(request.Account) != request || expiry <= now) throw new AccountAuthenticationRequiredException();
        if (!upstream.Valid || upstream.Subject != request.Subject || upstream.Session != request.Session
            || upstream.ValidUntil is { } until && until <= now)
            throw new AccountAuthenticationRequiredException();
        if (string.IsNullOrWhiteSpace(upstream.Checkpoint)) throw new FinancialContractException("provider_session_contract");
        var decision = WalletAuthorityPrerequisites.Check(request, observations.Session, observations.Account, now);
        if (decision == WalletAuthorityPrerequisiteResult.Unavailable) throw new FinancialContractException("financial_authority_contract");
        if (decision != WalletAuthorityPrerequisiteResult.Satisfied) throw new FinancialContractException("permission");
        if (observedAccount is not null && (observedAccount != observations.Account || observedSession != observations.Session))
            throw new FinancialContractException("permission");
        if (userInitiatedMutation && (observations.Account?.WalletReadEligible != true))
            throw new FinancialContractException("permission");
        if (requiredPolicies is { } boundPolicyVersions)
        {
            await using var policyCmd = PostgresAuthorityRegistry.Command(connection, transaction, """
                SELECT count(DISTINCT action)
                FROM andril_identity.account_policy_records
                WHERE account_id = @acc
                  AND ((action = 'terms_agreed' AND version = @terms)
                    OR (action = 'privacy_acknowledged' AND version = @privacy))
                """);
            var pAcc = policyCmd.CreateParameter(); pAcc.ParameterName = "acc"; pAcc.Value = request.Account; policyCmd.Parameters.Add(pAcc);
            var pTerms = policyCmd.CreateParameter(); pTerms.ParameterName = "terms"; pTerms.Value = boundPolicyVersions.TermsVersion; policyCmd.Parameters.Add(pTerms);
            var pPrivacy = policyCmd.CreateParameter(); pPrivacy.ParameterName = "privacy"; pPrivacy.Value = boundPolicyVersions.PrivacyVersion; policyCmd.Parameters.Add(pPrivacy);
            var ackCount = Convert.ToInt64(await policyCmd.ExecuteScalarAsync(token));
            if (ackCount != 2)
                throw new FinancialContractException("policy_not_acknowledged");
            observedPolicies = boundPolicyVersions;
        }
        observedAccount = observations.Account;
        observedSession = observations.Session;
    }
}
