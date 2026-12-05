using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.API.Authorization.Social;
using Andril.Persistence.Repositories.AI;
using Xunit;

namespace Andril.SecurityTests.AI;

public sealed class SocialConsentEvidenceBindingTests
{
    private static AiConsentReference Scope() => new(
        new AiOperationReference(new AiAuthorizedActor(Guid.NewGuid(), Guid.NewGuid(), AiModule.Social),
            Guid.NewGuid(), Guid.NewGuid()),
        new AiConsentPurpose(PostgresSocialConsentTransactionAuthority.DefaultPurposeId,
            PostgresSocialConsentTransactionAuthority.DefaultPurposeVersion,
            PostgresSocialConsentTransactionAuthority.DefaultScopeId),
        Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void ScopeRequiresExactActorConversationOperationEpochsAndSelfOwnership()
    {
        var reference = Scope();
        var good = new SocialConsentScopeObservation(reference, true, true, true, true);
        Assert.True(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, null));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good with { SelfOwned = false }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good with { Selected = false }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good with { Available = false }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good with { RecoveryVerified = false }));
        foreach (var different in new[]
        {
            reference with { SessionEpoch = Guid.NewGuid() },
            reference with { ModuleEpoch = Guid.NewGuid() },
            reference with { Operation = reference.Operation with { ConversationId = Guid.NewGuid() } },
            reference with { Operation = reference.Operation with { OperationId = Guid.NewGuid() } },
            reference with { Operation = reference.Operation with { Actor = reference.Operation.Actor with { UserId = Guid.NewGuid() } } },
            reference with { Operation = reference.Operation with { Actor = reference.Operation.Actor with { ModuleProfileId = Guid.NewGuid() } } },
            reference with { Operation = reference.Operation with { Actor = reference.Operation.Actor with { Module = AiModule.Learning } } },
            reference with { Purpose = reference.Purpose with { ScopeId = "participant" } }
        })
            Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(reference, good with { Reference = different }));
        var foreign = reference with { Operation = reference.Operation with { Actor = reference.Operation.Actor with { Module = AiModule.Hobbies } } };
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesScope(foreign, good with { Reference = foreign }));
    }

    [Fact]
    public void ExactExplicitRequestIsNotAnAllowDecision()
    {
        var reference = Scope();
        var id = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var request = new AiConsentOfferRequest(reference, requestId, id);
        var good = new SocialConsentInteractionObservation(id, reference, requestId,
            SocialConsentInteractionKind.ExplicitRequest, PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision, null);
        Assert.True(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, null));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { EvidenceId = Guid.NewGuid() }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { RequestId = Guid.NewGuid() }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { Kind = SocialConsentInteractionKind.Allow }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { OfferRevision = Guid.NewGuid() }));
        var decision = new AiConsentDecisionRequest(reference, requestId, Guid.NewGuid(), AiConsentDecision.Allow, id);
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(decision, good));
    }

    [Fact]
    public void DecisionRequiresExactNoticeOfferRevisionActionAndLifecycleScope()
    {
        var reference = Scope();
        var id = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var request = new AiConsentDecisionRequest(reference, Guid.NewGuid(), revision, AiConsentDecision.Allow, id);
        var good = new SocialConsentInteractionObservation(id, reference, request.RequestId,
            SocialConsentInteractionKind.Allow, PostgresSocialConsentTransactionAuthority.DefaultNoticeRevision, revision);
        Assert.True(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { NoticeRevision = "old-notice" }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { OfferRevision = Guid.NewGuid() }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { Kind = SocialConsentInteractionKind.NotNow }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request, good with { RequestId = Guid.NewGuid() }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(request,
            good with { Reference = reference with { ModuleEpoch = Guid.NewGuid() } }));
        var decline = request with { Decision = AiConsentDecision.NotNow };
        Assert.True(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(decline,
            good with { Kind = SocialConsentInteractionKind.NotNow }));
        Assert.False(SocialConsentRuntimeEvidenceAdapter.MatchesInteraction(decline, good));
    }
}
