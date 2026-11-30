using Andril.Learning.Services;

namespace Andril.Learning.Interfaces;

public interface ILearningHomeReader
{
    Task<LearningHomeResult> ReadAsync(CancellationToken cancellationToken=default);
}
