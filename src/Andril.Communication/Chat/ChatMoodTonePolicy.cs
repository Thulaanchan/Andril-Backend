using Andril.Communication.Interfaces;

namespace Andril.Communication.Chat;

/// <summary>
/// Centralizes MoodTone rules for validated Chat modules. An approved Social
/// vocabulary must be integrated here before any non-null tone can be accepted.
/// Caller-provided labels or allowlists cannot establish vocabulary approval.
/// </summary>
internal static class ChatMoodTonePolicy
{
    internal static void Validate(
        ChatModule module,
        string? moodTone,
        IReadOnlySet<string>? approvedSocialMoodTones = null)
    {
        if (moodTone is null)
        {
            return;
        }

        if (module != ChatModule.Social)
        {
            throw new ArgumentException("MoodTone is only supported in Social.", nameof(moodTone));
        }

        // Only an explicit server configuration supplies the enabled vocabulary.
        // Values are matched exactly; client input never expands the vocabulary.
        if (approvedSocialMoodTones is null || !approvedSocialMoodTones.Contains(moodTone))
            throw new ArgumentException("MoodTone is not enabled by the Social vocabulary configuration.", nameof(moodTone));
    }
}
