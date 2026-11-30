using Andril.Learning.Entities;

namespace Andril.Learning.Interfaces;

public sealed record LearningCatalogueCategory(Guid Id, string Name);
public sealed record LearningCatalogueSkill(Guid Id, Guid CategoryId, string Name,
    bool Approved, LearningSkillCatalogueStatus Status);

/// <summary>Complete immutable publication. IDs survive renaming; historical selections are never remapped.</summary>
public sealed class LearningCataloguePublication
{
    public Guid Revision { get; }
    public string ApprovalReference { get; }
    public IReadOnlyList<LearningCatalogueCategory> Categories { get; }
    public IReadOnlyList<LearningCatalogueSkill> Skills { get; }
    public LearningCataloguePublication(Guid revision, string approvalReference,
        IEnumerable<LearningCatalogueCategory> categories, IEnumerable<LearningCatalogueSkill> skills)
    {
        if (revision == Guid.Empty) throw new ArgumentException("A publication revision is required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalReference);
        ArgumentNullException.ThrowIfNull(categories); ArgumentNullException.ThrowIfNull(skills);
        var c = categories.ToArray(); var s = skills.ToArray();
        if (c.Any(x => x is null || x.Id == Guid.Empty || string.IsNullOrWhiteSpace(x.Name)) ||
            c.Select(x => x.Id).Distinct().Count() != c.Length ||
            s.Any(x => x is null || x.Id == Guid.Empty || !c.Any(y => y.Id == x.CategoryId) ||
                string.IsNullOrWhiteSpace(x.Name) || !Enum.IsDefined(x.Status)) ||
            s.Select(x => x.Id).Distinct().Count() != s.Length)
            throw new ArgumentException("Invalid complete catalogue publication.");
        Revision = revision; ApprovalReference = approvalReference;
        Categories = Array.AsReadOnly(c); Skills = Array.AsReadOnly(s);
    }
    public LearningSkillCatalogue Eligibility() => new(Skills.Select(x => new LearningSkillCatalogue.Skill(x.Id, x.Approved, x.Status)));
    public override string ToString() => "Learning catalogue publication";
}

public enum LearningCatalogueOutcome { Available, Denied, Unavailable, Conflict, CommitUnknown }
public sealed record LearningCatalogueRead(LearningCatalogueOutcome Outcome, LearningCataloguePublication? Publication = null);
public interface ILearningCataloguePublicationReader : ILearningSkillCatalogueReader
{
    Task<LearningCatalogueRead> ReadPublicationAsync(CancellationToken cancellationToken = default);
}

/// <summary>M6-supplied administrator authority. Must resolve the authenticated administrator,
/// approved Product publication reference AND the exact complete revision/categories/skills,
/// current curation capability and required administrative MFA/session checks server-side, hold
/// revocation coordination through callback commit, and reject unknown authority. No default grant.
/// The callback must never be executed for an unapproved publication or client-asserted role.</summary>
public interface ILearningCatalogueCurationAuthority
{
    Task<LearningCatalogueOutcome> WithAuthorizedPublicationAsync(Guid operationId,
        LearningCataloguePublication publication, Func<CancellationToken, Task<LearningCatalogueOutcome>> action,
        CancellationToken cancellationToken = default);
}

public interface ILearningCataloguePublisher
{
    Task<LearningCatalogueOutcome> PublishAsync(Guid operationId, Guid? expectedRevision,
        LearningCataloguePublication publication, CancellationToken cancellationToken = default);
}
