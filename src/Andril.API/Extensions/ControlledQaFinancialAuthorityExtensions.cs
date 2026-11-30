using Andril.API.Authentication;
using Andril.API.Authorization.Economy;
using Andril.Economy.Wallet;
using Andril.Persistence.Repositories.Economy;
using Andril.Persistence.Repositories.Economy.Authority;

namespace Andril.API.Extensions;

internal static class ControlledQaFinancialAuthorityExtensions
{
    internal static IServiceCollection AddControlledQaFinancialAuthority(this IServiceCollection services,IConfiguration configuration,bool isDevelopment = false)
    {
        // Called only by the existing Development main-host composition. The
        // setting authorizes a QA attempt, not an allow decision or production
        // release. Every actual request still requires all authoritative sources.
        if (bool.TryParse(configuration["FinancialAuthority:ControlledQaWalletRead"],out var enabled) && enabled
            && MainApplicationWalletReadExtensions.HasLocalWalletDatabaseConfiguration(configuration)
            && isDevelopment && PostgresProviderCurrentSessionReader.IsConfigured(configuration,isDevelopment))
        {
            services.AddScoped<IProviderCurrentSessionReader,PostgresProviderCurrentSessionReader>();
            services.AddScoped<IWalletAccountResolver,ReadonlyFinancialAccountResolver>();
            services.AddScoped<IApprovedFinancialCatalogue,ApprovedFinancialCatalogue>();
            services.AddScoped<IApprovedUpgradeBilling,ApprovedImmediateUpgradeBilling>();
            services.AddScoped<IApprovedRenewalEvidence,ApprovedRenewalEvidence>();
            services.AddScoped<IPhase04PaymentAdapter>(_ => new DevelopmentMockPaymentAdapter(isDevelopment));
            services.AddScoped<LiveFinancialAuthority>();
            services.AddScoped<IPhase04FinancialAuthority,LiveWalletReadAuthority>();
        }
        return services;
    }
}
