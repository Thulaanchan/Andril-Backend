using Andril.Communication.Chat;

namespace Andril.API.Communication;

internal static class ChatAttachmentPolicyConfiguration
{
    internal static ChatAttachmentPolicy Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Communication:Chat:Attachments");
        return ChatAttachmentPolicy.Create(
            section.GetValue<bool>("Enabled"),
            section.GetValue<long?>("MaximumBytes") ?? 0,
            section.GetSection("AllowedMediaTypes").Get<string[]>() ?? []);
    }
}
