using Andril.Communication.Chat;
using Xunit;

namespace Andril.UnitTests.Communication.Chat;

public sealed class ChatAttachmentContractTests
{
    [Fact]
    public void AttachmentPolicyDefaultsToDenyAndRequiresConfiguredSizeAndContentTypeAgreement()
    {
        var disabled = ChatAttachmentPolicy.Create(false, 10_000, ["image/png"]);
        Assert.False(disabled.AllowsUpload(8, "image/png", PngHeader));

        var policy = ChatAttachmentPolicy.Create(true, 10_000, ["image/png", "application/pdf"]);
        Assert.True(policy.AllowsUpload(8, "image/png", PngHeader));
        Assert.False(policy.AllowsUpload(8, "image/jpeg", PngHeader));
        Assert.False(policy.AllowsUpload(10_001, "image/png", PngHeader));
        Assert.False(policy.AllowsUpload(8, "image/png", "MZ"u8));
        Assert.False(ChatAttachmentPolicy.Create(true, 10_000, ["application/octet-stream"]).Enabled);
    }

    [Theory]
    [InlineData(ChatAttachmentState.Initiated, ChatAttachmentScanState.Pending, false)]
    [InlineData(ChatAttachmentState.Quarantined, ChatAttachmentScanState.Clean, false)]
    [InlineData(ChatAttachmentState.Clean, ChatAttachmentScanState.Pending, false)]
    [InlineData(ChatAttachmentState.Rejected, ChatAttachmentScanState.Rejected, false)]
    [InlineData(ChatAttachmentState.Clean, ChatAttachmentScanState.Clean, true)]
    public void AttachmentIsReadableOnlyAfterCleanStateAndExplicitCleanScan(
        ChatAttachmentState state, ChatAttachmentScanState scanState, bool expected) =>
        Assert.Equal(expected, ChatAttachmentPolicy.IsAccessible(state, scanState));

    private static ReadOnlySpan<byte> PngHeader => [137, 80, 78, 71, 13, 10, 26, 10];
}
