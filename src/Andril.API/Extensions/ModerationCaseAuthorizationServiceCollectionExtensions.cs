using Andril.Common.Moderation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Registers fail-closed M5 moderation case authority defaults and coordination services.
/// Uses deny-all reviewer authority, repository, evidence reader, and audit sink implementations
/// when authoritative M2/M6/persistence providers have not been supplied, and strictly does not
/// grant reviewer access from ordinary Admin permissions or enable live moderation endpoints.
/// </summary>
public static class ModerationCaseAuthorizationServiceCollectionExtensions
{
    public static IServiceCollection AddModerationCaseAuthority(
        this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<IModerationCaseReviewerAuthority, DenyAllModerationCaseReviewerAuthority>();
        services.TryAddScoped<IModerationCaseRepository, DenyAllModerationCaseRepository>();
        services.TryAddScoped<IModerationCaseEvidenceReader, DenyAllModerationCaseEvidenceReader>();
        services.TryAddScoped<IModerationCaseAuditWriter, DenyAllModerationCaseAuditWriter>();
        services.TryAddScoped<ModerationCaseCoordinationService>();

        return services;
    }
}
