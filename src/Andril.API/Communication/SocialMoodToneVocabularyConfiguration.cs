using Microsoft.Extensions.Configuration;

namespace Andril.API.Communication;

internal static class SocialMoodToneVocabularyConfiguration
{
    internal static IReadOnlySet<string> Read(IConfiguration configuration)
    {
        var values = configuration.GetSection("Communication:Chat:SocialMoodTones").Get<string[]>() ?? [];
        if (values.Any(string.IsNullOrWhiteSpace) ||
            values.Distinct(StringComparer.Ordinal).Count() != values.Length)
            return new HashSet<string>(StringComparer.Ordinal);
        return values.ToHashSet(StringComparer.Ordinal);
    }
}
