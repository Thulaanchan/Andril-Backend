using System.Net;
using Andril.API.Authentication;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Economy;
using Npgsql;

namespace Andril.API.Extensions;

internal static class MainApplicationWalletReadExtensions
{
    internal static IServiceCollection AddMainApplicationWalletRead(
        this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        services.AddWalletReadPersistence(configuration);
        services.AddControlledQaFinancialAuthority(configuration,isDevelopment);
        services.AddScoped(sp => new Phase04FinancialStore(
            sp.GetRequiredService<EconomyDbContext>(),
            sp.GetRequiredService<IPhase04FinancialAuthority>(),
            sp.GetRequiredService<TimeProvider>()));
        // Intentionally NO default financial authority: confirmed identity,
        // account ownership or JWT claims alone cannot authorize a wallet read.
        return services;
    }

    internal static void MapEligibleMainApplicationWalletRead(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment()) return;
        var services = app.Services.GetRequiredService<IServiceProviderIsService>();
        if (!services.IsService(typeof(IPhase04FinancialAuthority)))
        {
            app.Logger.LogInformation("Wallet read remains inactive: current financial authority is not bound.");
            return;
        }
        if (!HasLocalWalletDatabaseConfiguration(app.Configuration))
        {
            app.Logger.LogInformation("Wallet read remains inactive: reviewed local database configuration is unavailable.");
            return;
        }

        // A trusted composition must supply the approved live authority and its
        // current eligibility/revocation fences. No config flag manufactures it.
        app.MapPhase04WalletBalance()
            .WithMetadata(new ConfirmedIdentityRequired())
            .WithDescription("Current confirmed owner wallet balance. Development/local composition only; approved current financial authority and local database prerequisites are required.")
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                if (http.Connection.LocalIpAddress is not { } local || !IPAddress.IsLoopback(local)
                    || http.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote)
                    || !string.Equals(http.Request.Host.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                    return Results.NotFound();
                return await next(context);
            });
    }

    internal static bool HasLocalWalletDatabaseConfiguration(IConfiguration configuration)
    {
        try
        {
            var accounts = configuration.GetConnectionString("AndrilAccounts");
            var economy = configuration.GetConnectionString("AndrilEconomy") ?? accounts;
            if (string.IsNullOrWhiteSpace(accounts) || string.IsNullOrWhiteSpace(economy)) return false;
            var owner = new NpgsqlConnectionStringBuilder(accounts);
            var wallet = new NpgsqlConnectionStringBuilder(economy);
            static bool Local(NpgsqlConnectionStringBuilder value) =>
                value.Host is "localhost" or "127.0.0.1" or "::1"
                && !string.IsNullOrWhiteSpace(value.Database)
                && !string.IsNullOrWhiteSpace(value.Username);
            return Local(owner) && Local(wallet)
                && owner.Host == wallet.Host && owner.Port == wallet.Port
                && owner.Database == wallet.Database;
        }
        catch (ArgumentException) { return false; }
    }
}
