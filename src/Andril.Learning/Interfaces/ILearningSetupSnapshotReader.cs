namespace Andril.Learning.Interfaces;

/// <summary>Owner-only persisted preferences read. Does not grant setup completion or catalogue/mutation authority.</summary>
public interface ILearningSetupSnapshotReader
{
    Task<LearningSetupReadResult> ReadAsync(CancellationToken cancellationToken=default);
}
