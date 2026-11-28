using System.Text.Json.Serialization;

namespace Andril.Groups.Lifecycle;

// Only a trusted M4 transaction-held source may produce this aggregate. No message
// content, sender IDs, deleted-message assumption or synthetic zero is stored here.
public sealed record GroupMessageActivity(
    [property: JsonIgnore] GroupLifecycleScope Group,
    [property: JsonIgnore] DateTimeOffset WindowStartUtc,
    [property: JsonIgnore] DateTimeOffset WindowEndUtc,
    [property: JsonIgnore] long QualifyingMessageCount,
    [property: JsonIgnore] Guid EvidenceId,
    [property: JsonIgnore] Guid SourceRevision,
    [property: JsonIgnore] Guid ApprovedRulesId,
    [property: JsonIgnore] bool EligibleForEvaluation)
{
    public override string ToString() => "GroupMessageActivity [private]";
}
