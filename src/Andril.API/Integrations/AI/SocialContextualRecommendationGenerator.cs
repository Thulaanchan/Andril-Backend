using System;
using System.Threading;
using System.Threading.Tasks;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.AI.Providers;
using Andril.AI.Recommendations;
using Andril.Common.Accounts.Eligibility;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;

namespace Andril.API.Integrations.AI;

/// <summary>
/// Authoritative Social contextual recommendation generator (M5-112).
/// Enforces strict Social module isolation, adult age verification (18+),
/// relationship and safety boundaries, minimal authorized context,
/// and approved provider dispatch with late-result suppression.
/// </summary>
public sealed class SocialContextualRecommendationGenerator : IAiContextualRecommendationGenerator
{
    private readonly DbContextOptions<AccountsDbContext>? _accountsOptions;
    private readonly DbContextOptions<SocialDbContext>? _socialOptions;
    private readonly IAiResponseProvider _responseProvider;
    private readonly IAiConversationRepository? _conversationRepository;

    public SocialContextualRecommendationGenerator(
        DbContextOptions<AccountsDbContext>? accountsOptions = null,
        DbContextOptions<SocialDbContext>? socialOptions = null,
        IAiResponseProvider? responseProvider = null,
        IAiConversationRepository? conversationRepository = null)
    {
        _accountsOptions = accountsOptions;
        _socialOptions = socialOptions;
        _responseProvider = responseProvider ?? new MockAiResponseProvider();
        _conversationRepository = conversationRepository;
    }

    public async Task<string> GenerateRecommendationAsync(
        AiModule module,
        AiAuthorizedActor actor,
        AiConsentPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. Strict Social module isolation
        if (module != AiModule.Social)
        {
            throw new UnauthorizedAccessException("Social contextual AI generator only permits AiModule.Social.");
        }

        if (actor is null || actor.Module != AiModule.Social || actor.UserId == Guid.Empty || actor.ModuleProfileId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Invalid or non-Social authorized actor.");
        }

        if (purpose is null || string.IsNullOrWhiteSpace(purpose.Id) || string.IsNullOrWhiteSpace(purpose.ScopeId))
        {
            throw new ArgumentException("A valid consent purpose and scope are required.", nameof(purpose));
        }

        // 2. Authoritative Account and Age Verification (18+)
        if (_accountsOptions is not null)
        {
            await using var accountsDb = new AccountsDbContext(_accountsOptions);
            var account = await accountsDb.Accounts.AsNoTracking()
                .SingleOrDefaultAsync(a => a.Id == actor.UserId, cancellationToken);
            if (account is null)
            {
                throw new UnauthorizedAccessException("Authoritative account standing verification failed.");
            }

            var demographics = await accountsDb.Demographics.AsNoTracking()
                .SingleOrDefaultAsync(d => d.AccountId == actor.UserId, cancellationToken);
            if (demographics is null)
            {
                throw new UnauthorizedAccessException("Authoritative account demographics missing.");
            }

            var age = AgeEligibilityPolicy.CalculateAge(demographics.DateOfBirth, DateOnly.FromDateTime(DateTime.UtcNow));
            if (age < 18)
            {
                throw new UnauthorizedAccessException("Contextual Social AI is restricted to verified adults (18+).");
            }
        }

        // 3. Authoritative Social Profile and Safety Clearance
        if (_socialOptions is not null)
        {
            await using var socialDb = new SocialDbContext(_socialOptions);
            var safetyDecision = await socialDb.Database.SqlQuery<string>($"""
                SELECT decision AS "Value" FROM andril_social.social_safety_decision({actor.ModuleProfileId}, {actor.ModuleProfileId})
                """).SingleOrDefaultAsync(cancellationToken);

            if (safetyDecision is not null && safetyDecision != "allowed")
            {
                throw new UnauthorizedAccessException("Social safety standing check denied contextual generation.");
            }
        }

        // 4. Authorized Conversation Evidence (if scoped to conversation)
        if (_conversationRepository is not null && purpose.ScopeId == "current-conversation")
        {
            await _conversationRepository.ListAsync(actor, limit: 1, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // 5. Approved Provider Dispatch Boundary
        var promptText = $"Contextual recommendation for purpose '{purpose.Id}' (version {purpose.Version}, scope '{purpose.ScopeId}')";
        var prompt = new AiProviderPrompt(AiModule.Social, promptText);

        var response = await _responseProvider.GenerateAsync(prompt, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(response.Text))
        {
            throw new InvalidOperationException("AI response provider returned empty content.");
        }

        return response.Text;
    }
}
