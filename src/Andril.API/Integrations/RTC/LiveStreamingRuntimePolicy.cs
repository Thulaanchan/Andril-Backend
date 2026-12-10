namespace Andril.API.Integrations.RTC;

internal sealed record LiveStreamingRuntimePolicy(bool Enabled, int MaximumDurationSeconds, int MaximumParticipants)
{
    internal bool IsConfigured => Enabled && MaximumDurationSeconds > 0 && MaximumParticipants >= 2;

    internal static LiveStreamingRuntimePolicy Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        const string section = "Communication:LiveStreaming";
        return new LiveStreamingRuntimePolicy(
            configuration.GetValue<bool>($"{section}:Enabled"),
            configuration.GetValue<int?>($"{section}:MaximumDurationSeconds") ?? 0,
            configuration.GetValue<int?>($"{section}:MaximumParticipants") ?? 0);
    }
}
