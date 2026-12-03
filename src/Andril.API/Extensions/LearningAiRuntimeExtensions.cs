using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Services;
using Andril.API.Integrations.AI;
using Andril.Groups.Interfaces;
using Andril.Learning.Discovery;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>
/// Default-off opt-in runtime composition for Controlled Learning AI endpoints
/// (acknowledgements, 500-char submission boundary, and read-only Classroom/Partner tools).
/// Never fabricates external LLM credentials or provider responses: unconfigured external
/// provider dispatch strictly fails closed with Unavailable (503).
/// </summary>
public static class LearningAiRuntimeExtensions
{
    private sealed record Enabled;

    public static IServiceCollection AddVerifiedLearningAiRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!configuration.GetValue<bool>("Learning:AiRuntime:Enabled")) return services;

        var role = configuration["Learning:AiRuntime:RuntimeRole"];
        if (string.IsNullOrWhiteSpace(role))
            throw new InvalidOperationException("Learning AI runtime requires an explicit restricted runtime role.");

        if (!services.Any(d => d.ServiceType == typeof(IAiPrivacyNoticeGate)))
            throw new InvalidOperationException("Learning AI runtime requires an authoritative current privacy/processing gate.");

        services.AddSingleton(new Enabled());
        services.AddControlledLearningAiOpenApi();
        services.TryAddScoped<IAiModuleProfileAccessReader, CurrentLearningAiModuleProfileAccessReader>();
        services.TryAddScoped<IAiActorAuthorization, AccountBackedAiActorAuthorization>();
        services.TryAddScoped<AiPrivacyNoticeGuard>();

        // Register hardened OpenAI Responses HttpClient & provider adapters only when explicitly enabled & valid,
        // while failing closed on dispatch/provider boundaries when unconfigured.
        AiProviderReadinessInspector.AddVerifiedAiProviderHttpClient(services, configuration);
        if (AiProviderReadinessInspector.Inspect(configuration).Configured)
        {
            services.TryAddScoped<IAiProviderDispatchBoundary, OpenAiResponsesDispatchBoundary>();
            services.TryAddScoped<IAiResponseProvider, OpenAiLearningResponseProvider>();
        }
        else
        {
            services.TryAddSingleton<IAiProviderDispatchBoundary, UnconfiguredAiProviderDispatchBoundary>();
            services.TryAddSingleton<IAiResponseProvider, UnconfiguredAiResponseProvider>();
        }

        if (services.Any(d => d.ServiceType == typeof(IAiPrivacyAcknowledgementRepository))
            && services.Any(d => d.ServiceType == typeof(IAiDispatchOperationRepository))
            && services.Any(d => d.ServiceType == typeof(IAiConversationRepository)))
        {
            services.TryAddScoped<AiCoordinatedConversationResultService>(sp =>
            {
                if (sp.GetRequiredService<IAiPrivacyNoticeGate>() is DenyAllAiPrivacyNoticeGate)
                    throw new InvalidOperationException("Learning AI privacy authority is unavailable.");
                return new AiCoordinatedConversationResultService(
                    sp.GetRequiredService<AiPrivacyNoticeGuard>(),
                    sp.GetRequiredService<IAiPrivacyAcknowledgementRepository>(),
                    sp.GetRequiredService<IAiDispatchOperationRepository>(),
                    sp.GetRequiredService<IAiConversationRepository>(),
                    sp.GetRequiredService<IAiProviderDispatchBoundary>(),
                    sp.GetRequiredService<IAiResponseProvider>());
            });
        }

        if (services.Any(d => d.ServiceType == typeof(ILearningClassroomDiscoveryReader)))
        {
            services.TryAddScoped<LearningClassroomAiSearchAdapter>(sp =>
                new LearningClassroomAiSearchAdapter(
                    sp.GetRequiredService<AiPrivacyNoticeGuard>(),
                    sp.GetRequiredService<ILearningClassroomDiscoveryReader>()));
        }

        if (services.Any(d => d.ServiceType == typeof(ILearningPartnerDiscoveryReader)))
        {
            services.TryAddScoped<LearningPartnerAiSearchAdapter>(sp =>
                new LearningPartnerAiSearchAdapter(
                    sp.GetRequiredService<AiPrivacyNoticeGuard>(),
                    sp.GetRequiredService<ILearningPartnerDiscoveryReader>()));
        }

        return services;
    }

    public static WebApplication MapVerifiedLearningAiRuntime(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<Enabled>() is null) return app;
        app.UseControlledLearningAiPrivacy();
        app.MapControlledLearningAi();
        return app;
    }

    private sealed class UnconfiguredAiProviderDispatchBoundary : IAiProviderDispatchBoundary
    {
        public Task<AiProviderDispatchReceipt> DispatchAsync(
            AiProviderDispatchBinding binding,
            Func<CancellationToken, Task> invokeProvider,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("External AI provider dispatch is not configured.");
        }
    }

    private sealed class UnconfiguredAiResponseProvider : IAiResponseProvider
    {
        public Task<AiProviderResponse> GenerateAsync(AiProviderPrompt prompt, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("External AI response provider is not configured.");
        }
    }
}
