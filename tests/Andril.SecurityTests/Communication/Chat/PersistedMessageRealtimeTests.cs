using System.Text.Json;
using Andril.API.Extensions;
using Andril.Communication.Interfaces;
using Andril.Persistence.Repositories.Communication;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Andril.SecurityTests.Communication.Chat;

public sealed class PersistedMessageRealtimeTests
{
    private static StoredMessagingMessage Message() => new(Guid.NewGuid(), Guid.NewGuid(),
        ChatModule.Hobbies, Guid.NewGuid(), "private text", DateTimeOffset.UtcNow);

    [Fact]
    public async Task HttpSendNotifiesExistingHubEventWithMetadataOnly()
    {
        var message = Message();
        var proxy = new RecordingProxy();
        await VerifiedChatHub.NotifyPersistedMessageAsync(proxy, message,
            NullLogger<VerifiedChatHub>.Instance, CancellationToken.None);
        Assert.Equal("MessageCreated", proxy.Method);
        var payload = JsonSerializer.SerializeToElement(Assert.Single(proxy.Arguments!));
        Assert.Equal(message.MessageId, payload.GetProperty("messageId").GetGuid());
        Assert.Equal(message.ConversationId, payload.GetProperty("conversationId").GetGuid());
        Assert.Equal("hobbies", payload.GetProperty("module").GetString());
        Assert.Equal(4, payload.EnumerateObject().Count());
        Assert.False(payload.TryGetProperty("text", out _));
        Assert.False(payload.TryGetProperty("senderProfileId", out _));
    }

    [Fact]
    public async Task RealtimeDisabledOrFailedDoesNotInvalidatePersistedHttpSend()
    {
        await VerifiedChatHub.NotifyPersistedMessageAsync(null, Message(),
            NullLogger<VerifiedChatHub>.Instance, CancellationToken.None);
        await VerifiedChatHub.NotifyPersistedMessageAsync(new RecordingProxy { Fail = true }, Message(),
            NullLogger<VerifiedChatHub>.Instance, CancellationToken.None);
    }

    [Fact]
    public void SameConversationIdHasSeparateModuleGroups()
    {
        var id = Guid.NewGuid();
        Assert.Equal($"Hobbies:{id:D}", VerifiedChatHub.GroupKey(ChatModule.Hobbies, id));
        Assert.NotEqual(VerifiedChatHub.GroupKey(ChatModule.Hobbies, id), VerifiedChatHub.GroupKey(ChatModule.Social, id));
        Assert.NotEqual(VerifiedChatHub.GroupKey(ChatModule.Learning, id), VerifiedChatHub.GroupKey(ChatModule.Social, id));
    }

    private sealed class RecordingProxy : IClientProxy
    {
        public bool Fail { get; init; }
        public string? Method { get; private set; }
        public object?[]? Arguments { get; private set; }
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new InvalidOperationException("synthetic transport failure");
            Method = method;
            Arguments = args;
            return Task.CompletedTask;
        }
    }
}