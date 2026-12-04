using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.AI;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Andril.SecurityTests.AI;

public sealed class SocialConsentRuntimeEvidenceTests
{
    [Fact]
    public async Task MissingRuntimeEvidenceDeniesEvenNonemptyAuthenticatedReferences()
    {
        var user = new CurrentUser();
        var session = Guid.NewGuid();
        var authority = new PostgresSocialConsentTransactionAuthority(user, () => session);
        await using var database = new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().Options);
        var actor = new AiAuthorizedActor(user.UserId!.Value, Guid.NewGuid(), AiModule.Social);
        var operation = new AiOperationReference(actor, Guid.NewGuid(), Guid.NewGuid());
        var purpose = new AiConsentPurpose(PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
            PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
            PostgresSocialConsentTransactionAuthority.DefaultScopeId);
        var reference = new AiConsentReference(operation, purpose, session, Guid.NewGuid());
        var token = CancellationToken.None;

        // Unconfigured DbContext proves denial happens before database/provider work.
        Assert.Null(await authority.ResolveAsync(database, operation, purpose, token));
        Assert.False(await authority.VerifyNewRequestAsync(database,
            new AiConsentOfferRequest(reference, Guid.NewGuid(), Guid.NewGuid()), token));
        Assert.False(await authority.VerifyDecisionAsync(database,
            new AiConsentDecisionRequest(reference, Guid.NewGuid(), Guid.NewGuid(),
                AiConsentDecision.Allow, Guid.NewGuid()), token));
        Assert.False(await authority.VerifyDecisionAsync(database,
            new AiConsentDecisionRequest(reference, Guid.NewGuid(), Guid.NewGuid(),
                AiConsentDecision.NotNow, Guid.NewGuid()), token));
        Assert.False(await authority.TryAdmitAttemptAsync(database,
            new AiConsentStartRequest(reference, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), token));
        Assert.False(await authority.FencePendingAsync(database, reference, Guid.NewGuid(), token));
        Assert.False(await authority.VerifySystemEventAsync(database,
            new AiConsentSystemInvalidation(Guid.NewGuid(), reference, AiConsentRevocationReason.Logout), token));
    }

    private sealed class CurrentUser : ICurrentUser
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public bool IsAuthenticated => true;
    }
}
