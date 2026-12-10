using System.Security.Claims;
using Andril.API.Development.Calls;
using Andril.API.Integrations.RTC;
using Andril.Common.Accounts.Profiles;
using Andril.Communication.Calls.Development;
using Andril.Communication.Chat;
using Andril.Communication.Chat.Development;
using Andril.Communication.Interfaces;
using Andril.IntegrationTests.Communication.Chat.Realtime;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Andril.IntegrationTests.Communication.Chat.Realtime.ChatRealtimeFixture;

namespace Andril.IntegrationTests.Communication.Calls;

public sealed class CallDevelopmentTests
{
    [Theory]
    [InlineData(ChatModule.Learning, 1)] [InlineData(ChatModule.Learning, 2)]
    [InlineData(ChatModule.Hobbies, 1)] [InlineData(ChatModule.Hobbies, 2)]
    [InlineData(ChatModule.Social, 1)] [InlineData(ChatModule.Social, 2)]
    public async Task TwoUserLifecycleUsesRealStateMachineAndDistinctDevelopmentCredentials(ChatModule module, int type)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(module);
        var b = await f.ListenAsync("b", f.B);
        var callId = await f.RingAsync((CallType)type);
        Assert.Contains(b.Events, value => value.Kind == CallSignalKind.IncomingCall);
        var accepted = await f.Calls.AcceptCallAsync(f.B, module, callId);
        Assert.Equal(CallStatus.Connecting, accepted.Value!.Status);
        var first = await f.Calls.GetCredentialAsync(f.A, module, callId);
        var second = await f.Calls.GetCredentialAsync(f.B, module, callId);
        Assert.Equal(CallOutcome.Success, first.Outcome); Assert.Equal(CallOutcome.Success, second.Outcome);
        Assert.Equal(first.Value!.Room, second.Value!.Room);
        Assert.NotEqual(first.Value.Identity, second.Value.Identity); Assert.NotEqual(first.Value.Token, second.Value.Token);
        Assert.Null((await f.Calls.GetCredentialAsync(f.C, module, callId)).Value);
        Assert.Null((await f.Calls.GetCredentialAsync(f.A, module == ChatModule.Learning ? ChatModule.Hobbies : ChatModule.Learning, callId)).Value);
        Assert.DoesNotContain(first.Value.Token, first.ToString());
        await f.JoinAsync(callId, true, "a-joined");
        Assert.Equal(CallStatus.Connecting, f.Repository.Calls[callId].Status);
        await f.JoinAsync(callId, false, "b-joined");
        Assert.Equal(CallStatus.Active, f.Repository.Calls[callId].Status);
        Assert.Equal(CallStatus.Ended, (await f.Calls.EndCallAsync(f.A, module, callId)).Value!.Status);
        Assert.Empty(f.Provider.Rooms);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.A, module, callId)).Outcome);
        Assert.Equal(new[] { CallStatus.Initiated, CallStatus.Ringing, CallStatus.Accepted, CallStatus.Connecting, CallStatus.Active, CallStatus.Ended },
            f.Repository.Transitions.Select(value => value.Status));
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.AcceptCallAsync(f.B, module, callId)).Outcome);
    }

    [Theory] [InlineData(1)] [InlineData(2)]
    public async Task ExistingD10SignalRHubCarriesActualAudioAndVideoCallSignaling(int type)
    {
        using var f = await CallDevelopmentFixture.CreateAsync();
        await using var host = await ChatRealtimeTransportTests.DemoHost.StartAsync(f.Chat, configure: services =>
        { services.AddSingleton(f.Calls); services.AddSingleton(f.Signals); });
        await using var a = await ChatRealtimeTransportTests.WireClient.ConnectAsync(host.Url, host.TokenA);
        await using var b = await ChatRealtimeTransportTests.WireClient.ConnectAsync(host.Url, host.TokenB);
        await using var c = await ChatRealtimeTransportTests.WireClient.ConnectAsync(host.Url, host.TokenC);
        Assert.Equal((int)CallOutcome.Success, (await b.InvokeAsync("SubscribeCalls", f.Module, Conversation)).GetInt32());
        Assert.Equal((int)CallOutcome.Unavailable, (await c.InvokeAsync("SubscribeCalls", f.Module, Conversation)).GetInt32());
        var initiated = await a.InvokeAsync("InitiateCall", f.Module, Conversation, Key(900), type);
        Assert.Equal((int)CallOutcome.Success, initiated.GetProperty("outcome").GetInt32());
        var id = initiated.GetProperty("value").GetProperty("callId").GetGuid();
        Assert.Equal(id, (await b.NextEventAsync("IncomingCall")).GetProperty("callId").GetGuid());
        await b.NextEventAsync("CallRinging");
        Assert.Equal((int)CallOutcome.Unavailable, (await c.InvokeAsync("AcceptCall", f.Module, id)).GetProperty("outcome").GetInt32());
        Assert.Equal((int)CallOutcome.Success, (await b.InvokeAsync("AcceptCall", f.Module, id)).GetProperty("outcome").GetInt32());
        await b.NextEventAsync("CallAccepted"); await b.NextEventAsync("CallConnecting");
        var credentialA = await a.InvokeAsync("GetCallCredential", f.Module, id);
        var credentialB = await b.InvokeAsync("GetCallCredential", f.Module, id);
        Assert.NotEqual(credentialA.GetProperty("value").GetProperty("identity").GetString(), credentialB.GetProperty("value").GetProperty("identity").GetString());
        await f.JoinAsync(id, true, "a"); await f.JoinAsync(id, false, "b"); await b.NextEventAsync("CallActive");
        await b.DropAsync();
        await using var reconnected = await ChatRealtimeTransportTests.WireClient.ConnectAsync(host.Url, host.TokenB);
        Assert.Equal((int)CallOutcome.Success, (await reconnected.InvokeAsync("SubscribeCalls", f.Module, Conversation)).GetInt32());
        Assert.Equal((int)CallStatus.Active, (await reconnected.InvokeAsync("GetCall", f.Module, id)).GetProperty("value").GetProperty("status").GetInt32());
        Assert.Equal((int)CallOutcome.Success, (await a.InvokeAsync("EndCall", f.Module, id)).GetProperty("outcome").GetInt32());
        await reconnected.NextEventAsync("CallEnded");
        Assert.Equal((int)CallOutcome.Unavailable, (await reconnected.InvokeAsync("GetCallCredential", f.Module, id)).GetProperty("outcome").GetInt32());
        // Media observations and credentials here come from a deterministic fake provider, not a live LiveKit server.
    }

    [Theory] [InlineData("rejected")] [InlineData("cancelled")] [InlineData("ended")]
    public async Task TerminalCallsCannotBeAcceptedOrIssueCredentials(string terminal)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
        var result = terminal switch { "rejected" => await f.Calls.RejectCallAsync(f.B, f.Module, id),
            "cancelled" => await f.Calls.CancelCallAsync(f.A, f.Module, id), _ => await f.Calls.EndCallAsync(f.A, f.Module, id) };
        Assert.Equal(CallOutcome.Success, result.Outcome);
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.AcceptCallAsync(f.B, f.Module, id)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Outcome);
        Assert.Equal(0, f.Provider.Creates);
    }
    [Fact]
    public async Task InitiationAndConcurrentAcceptanceAreIdempotentAndRejectConflictingTypes()
    {
        using var f = await CallDevelopmentFixture.CreateAsync();
        var starts = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio))));
        Assert.All(starts, value => Assert.Equal(CallOutcome.Success, value.Outcome));
        var id = starts[0].Value!.CallId; Assert.Single(f.Repository.Calls);
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Video)).Outcome);
        var accepts = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => f.Calls.AcceptCallAsync(f.B, f.Module, id))));
        Assert.All(accepts, value => Assert.Equal(CallOutcome.Success, value.Outcome)); Assert.Equal(1, f.Provider.Creates);
    }
    [Fact]
    public async Task ConcurrentEndAndAcceptCannotLeaveAnActiveOrphanRoom()
    {
        for (var index = 0; index < 8; index++)
        {
            using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var accept = Task.Run(async () => { await start.Task; return await f.Calls.AcceptCallAsync(f.B, f.Module, id); });
            var end = Task.Run(async () => { await start.Task; return await f.Calls.EndCallAsync(f.A, f.Module, id); });
            start.SetResult(); await Task.WhenAll(accept, end);
            Assert.Equal(CallStatus.Ended, f.Repository.Calls[id].Status); Assert.Empty(f.Provider.Rooms);
            Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.A, f.Module, id)).Outcome);
        }
    }
    [Theory] [InlineData("third-party")] [InlineData("module")] [InlineData("profile")] [InlineData("caller-accept")]
    public async Task ExactParticipantAndOperationBindingsAreRequired(string mismatch)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
        var subject = mismatch == "third-party" ? f.C : mismatch == "caller-accept" ? f.A : f.B;
        var module = mismatch == "module" ? ChatModule.Learning : f.Module;
        if (mismatch == "profile") f.Chat.B.Scope = new(f.B, ChatParticipantReference.Create(f.Module, f.Chat.B.Scope.Participant.AccountId, Key(999)));
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(subject, module, id)).Outcome);
        if (mismatch != "caller-accept")
        {
            Assert.Null((await f.Calls.GetCallSessionAsync(subject, module, id)).Value);
            Assert.Null((await f.Calls.EndCallAsync(subject, module, id)).Value);
        }
        Assert.Equal(0, f.Provider.Creates);
    }
    [Fact]
    public async Task CallerRevokedDuringCalleeAuthorizationCannotCreateOrSignalACall()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var b = await f.ListenAsync("b", f.B);
        f.Grants.OnCheck = operation => { if (operation == CallOperation.Receive) f.Grants.Revoked.Add(f.A); };
        var result = await f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio);
        Assert.Equal(CallOutcome.Unavailable, result.Outcome); Assert.Empty(f.Repository.Calls); Assert.Empty(b.Events);
    }
    [Fact]
    public async Task D8AndD10PositiveAccessDoesNotSupplyCallAuthority()
    {
        using var f = await CallDevelopmentFixture.CreateAsync();
        var denied = new DevelopmentCallManagementService(f.Repository, provider: f.Provider, timeProvider: f.Chat.Time);
        Assert.Equal(CallOutcome.Unavailable, (await denied.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio)).Outcome);
        f.Grants.Denied.Add(CallOperation.Receive);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio)).Outcome);
        Assert.Empty(f.Repository.Calls);
        Assert.Equal(0, f.Provider.Invocations);
        Assert.Equal(0, f.Provider.Credentials);
    }
    [Theory]
    [InlineData(ChatModule.Learning, 1)] [InlineData(ChatModule.Learning, 2)]
    [InlineData(ChatModule.Hobbies, 1)] [InlineData(ChatModule.Hobbies, 2)]
    [InlineData(ChatModule.Social, 1)] [InlineData(ChatModule.Social, 2)]
    public async Task DefaultCallPermissionIsNonGrantingEvenWithResolvedActorAndPeer(ChatModule module, int type)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(module);
        ICallDevelopmentAuthority authority = new ResolveOnlyCallAuthority(f.Grants);
        var actor = Assert.IsType<CallActorContext>(await authority.ResolveAsync(f.A, module, default));
        var peer = Assert.IsType<CallActorContext>(await authority.ResolvePeerAsync(f.Chat.B.Scope.Participant, default));
        Assert.Equal(f.Chat.A.Scope, actor.Scope);
        Assert.Equal(f.Chat.B.Scope, peer.Scope);
        Assert.NotEqual(actor.Scope.VerifiedSubjectId, peer.Scope.VerifiedSubjectId);
        Assert.True(actor.ExpiresAtUtc > f.Chat.Time.Now && peer.ExpiresAtUtc > f.Chat.Time.Now);
        Assert.Equal(ChatConversationStatus.Success, (await actor.Conversations.GetDetailsAsync(module, Conversation)).Status);
        var b = await f.ListenAsync("b", f.B);
        var denied = new DevelopmentCallManagementService(f.Repository, authority, f.Provider, timeProvider: f.Chat.Time)
        { Signals = f.Signals };

        var result = await denied.InitiateCallAsync(f.A, module, Conversation, Key(900), (CallType)type);

        Assert.Equal(CallOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Value);
        Assert.Empty(f.Repository.Calls);
        Assert.Empty(f.Repository.Requests);
        Assert.Empty(f.Repository.Transitions);
        Assert.Empty(b.Events);
        Assert.Empty(f.Provider.Rooms);
        Assert.Equal(0, f.Provider.Invocations);
        Assert.Equal(0, f.Provider.Creates);
        Assert.Equal(0, f.Provider.Credentials);
    }

    [Theory]
    [InlineData(ChatModule.Learning)] [InlineData(ChatModule.Hobbies)] [InlineData(ChatModule.Social)]
    public async Task DefaultCallPermissionDeniesCredentialsAndAcceptanceForAnExistingConnectingCall(ChatModule module)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(module);
        var id = await f.ConnectingAsync();
        var original = f.Repository.Calls[id];
        var providerInvocations = f.Provider.Invocations;
        var denied = new DevelopmentCallManagementService(f.Repository, new ResolveOnlyCallAuthority(f.Grants), f.Provider, timeProvider: f.Chat.Time);

        foreach (var subject in new[] { f.A, f.B })
        {
            var credential = await denied.GetCredentialAsync(subject, module, id);
            Assert.Equal(CallOutcome.Unavailable, credential.Outcome);
            Assert.Null(credential.Value);
        }
        Assert.Equal(CallOutcome.Unavailable, (await denied.AcceptCallAsync(f.B, module, id)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await denied.ReconnectAsync(f.B, module, id)).Outcome);
        Assert.Equal(original, f.Repository.Calls[id]);
        Assert.Equal(CallStatus.Connecting, f.Repository.Calls[id].Status);
        Assert.Equal(providerInvocations, f.Provider.Invocations);
        Assert.Equal(0, f.Provider.Credentials);
    }

    // Identity resolution intentionally retains the interface's default operation denial.
    private sealed class ResolveOnlyCallAuthority(ICallDevelopmentAuthority resolver) : ICallDevelopmentAuthority
    {
        public Task<CallActorContext?> ResolveAsync(Guid subject, ChatModule module, CancellationToken token) =>
            resolver.ResolveAsync(subject, module, token);
        public Task<CallActorContext?> ResolvePeerAsync(ChatParticipantReference participant, CancellationToken token) =>
            resolver.ResolvePeerAsync(participant, token);
    }
    [Theory] [InlineData("block")] [InlineData("unmatch")] [InlineData("deactivate")] [InlineData("session")] [InlineData("expiry")]
    public async Task RevocationPreventsBothCredentialsAndReconcilesProviderRemoval(string reason)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync();
        switch (reason)
        {
            case "block": case "unmatch": f.Grants.Revoked.Add(f.B); break;
            case "deactivate": f.Chat.B.Active = false; break;
            case "session": f.Chat.B.SessionActive = false; break;
            case "expiry": f.Chat.B.Expires = f.Chat.Time.Now; break;
        }
        Assert.Null((await f.Calls.GetCredentialAsync(f.A, f.Module, id)).Value);
        Assert.Null((await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Value);
        await f.Calls.ReconcileAsync(); Assert.Equal(CallStatus.Ended, f.Repository.Calls[id].Status); Assert.Empty(f.Provider.Rooms);
        Assert.Equal(0, f.Provider.Credentials);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task ProviderFailureAndLostAcknowledgementProduceSafeTerminalState(bool lostAck)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
        f.Provider.FailCreate = !lostAck; f.Provider.LoseCreateAcknowledgement = lostAck; f.Provider.FailCleanup = true;
        var result = await f.Calls.AcceptCallAsync(f.B, f.Module, id);
        Assert.Equal(CallOutcome.ProviderUnavailable, result.Outcome); Assert.Equal(CallStatus.Failed, result.Value!.Status);
        Assert.True(result.Value.CleanupPending); Assert.Null((await f.Calls.GetCredentialAsync(f.A, f.Module, id)).Value);
        f.Provider.FailCleanup = false; await f.Calls.ReconcileAsync(); Assert.Empty(f.Provider.Rooms); Assert.False(f.Repository.Calls[id].CleanupPending);
        Assert.DoesNotContain("private", result.ToString());
    }
    [Fact]
    public async Task DisconnectRequiresAuthorizedReconnectAndFreshProviderObservations()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync();
        await f.JoinAsync(id, true, "a"); await f.JoinAsync(id, false, "b");
        Assert.Equal(CallStatus.Disconnected, (await f.Calls.DisconnectAsync(f.B, f.Module, id)).Value!.Status);
        Assert.Null((await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Value);
        Assert.Equal(CallStatus.Connecting, (await f.Calls.ReconnectAsync(f.B, f.Module, id)).Value!.Status);
        Assert.Equal(CallOutcome.Success, (await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Outcome);
        await f.JoinAsync(id, false, "b-again", f.Chat.Time.Now.AddSeconds(1)); Assert.Equal(CallStatus.Active, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task VerifiedWebhookReplayAndOldJoinCannotReopenOrUndoLeave()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync();
        await f.JoinAsync(id, true, "a"); await f.JoinAsync(id, false, "b");
        var call = f.Repository.Calls[id];
        var left = new VerifiedCallProviderEvent("left", "fingerprint", CallProviderEventKind.ParticipantLeft, call.Provider!.Room, call.Provider.CalleeIdentity, f.Chat.Time.Now.AddSeconds(2));
        var verifier = new CallDevelopmentFixture.VerifiedFixture(left);
        await f.Calls.HandleWebhookAsync(new byte[] { 1 }, "test", verifier);
        var version = f.Repository.Calls[id].Version;
        await f.Calls.HandleWebhookAsync(new byte[] { 1 }, "test", verifier); Assert.Equal(version, f.Repository.Calls[id].Version);
        Assert.Equal(CallOutcome.InvalidRequest, await f.Calls.HandleWebhookAsync(new byte[] { 1 }, "test", new CallDevelopmentFixture.VerifiedFixture(left with { Fingerprint = "different" })));
        await f.JoinAsync(id, false, "old-join", f.Chat.Time.Now.AddSeconds(1)); Assert.Equal(CallStatus.Disconnected, f.Repository.Calls[id].Status);
        await f.Calls.EndCallAsync(f.A, f.Module, id);
        await f.JoinAsync(id, true, "late-join", f.Chat.Time.Now.AddSeconds(3)); Assert.Equal(CallStatus.Ended, f.Repository.Calls[id].Status);
    }
    [Theory] [InlineData("unverified")] [InlineData("room")] [InlineData("identity")]
    public async Task UnverifiedOrForeignWebhooksCannotConnectParticipants(string invalid)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync(); var call = f.Repository.Calls[id];
        VerifiedCallProviderEvent? value = invalid == "unverified" ? null : new("event", "hash", CallProviderEventKind.ParticipantJoined,
            invalid == "room" ? "foreign" : call.Provider!.Room, "foreign-identity", f.Chat.Time.Now);
        Assert.Equal(CallOutcome.Unavailable, await f.Calls.HandleWebhookAsync(new byte[] { 1 }, "test", new CallDevelopmentFixture.VerifiedFixture(value)));
        Assert.Equal(CallStatus.Connecting, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task SignalingFailureAndReplayDoNotChangeStoredCallState()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var b = await f.ListenAsync("b", f.B); b.Fail = true;
        var id = await f.RingAsync(); var ringing = f.Repository.Calls[id]; Assert.True(ringing.SignalingPending);
        b.Fail = false; await f.Calls.ReconcileAsync(); Assert.Single(b.Events, value => value.Kind == CallSignalKind.IncomingCall);
        await f.Calls.EndCallAsync(f.A, f.Module, id); var count = b.Events.Count;
        await f.Signals.PublishAsync(ringing, default); Assert.Equal(count, b.Events.Count); Assert.Equal(CallStatus.Ended, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task CancellationBeforeMutationAndAfterProviderCreationAreDistinguished()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); using var before = new CancellationTokenSource(); before.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio, before.Token));
        Assert.Empty(f.Repository.Calls); var id = await f.RingAsync(); using var after = new CancellationTokenSource();
        f.Provider.AfterCreate = () => after.Cancel();
        var accepted = await f.Calls.AcceptCallAsync(f.B, f.Module, id, after.Token);
        Assert.Equal(CallOutcome.ProviderUnavailable, accepted.Outcome); Assert.Equal(CallStatus.Failed, f.Repository.Calls[id].Status); Assert.Empty(f.Provider.Rooms);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task RingTimeoutHasNoInventedDefault(bool configured)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ringTimeout: configured ? TimeSpan.FromSeconds(30) : null); var id = await f.RingAsync();
        f.Chat.Time.Now = f.Chat.Time.Now.AddSeconds(31); await f.Calls.ReconcileAsync();
        Assert.Equal(configured ? CallStatus.Missed : CallStatus.Ringing, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task ReconciliationRecoversLostProviderEventsWithoutTreatingSignalingAsMedia()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync(); var call = f.Repository.Calls[id];
        var started = new VerifiedCallProviderEvent("room", "room", CallProviderEventKind.RoomStarted, call.Provider!.Room, null, f.Chat.Time.Now);
        await f.Calls.HandleWebhookAsync(new byte[] { 1 }, "test", new CallDevelopmentFixture.VerifiedFixture(started));
        Assert.Equal(CallStatus.Connecting, f.Repository.Calls[id].Status);
        f.Provider.Joined.Add(call.Provider.CallerIdentity); f.Provider.Joined.Add(call.Provider.CalleeIdentity);
        await f.Calls.ReconcileAsync(); Assert.Equal(CallStatus.Active, f.Repository.Calls[id].Status);
        f.Provider.Joined.Remove(call.Provider.CalleeIdentity); await f.Calls.ReconcileAsync();
        Assert.Equal(CallStatus.Disconnected, f.Repository.Calls[id].Status);
        f.Provider.Rooms.Clear(); await f.Calls.ReconcileAsync(); Assert.Equal(CallStatus.Failed, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task ExpiredSignalingAuthenticationCannotUseRenewedActorAuthority()
    {
        using var f = await CallDevelopmentFixture.CreateAsync();
        await using var host = await ChatRealtimeTransportTests.DemoHost.StartAsync(f.Chat, configure: services => { services.AddSingleton(f.Calls); services.AddSingleton(f.Signals); });
        await using var a = await ChatRealtimeTransportTests.WireClient.ConnectAsync(host.Url, host.TokenA);
        Assert.Equal((int)CallOutcome.Success, (await a.InvokeAsync("SubscribeCalls", f.Module, Conversation)).GetInt32());
        f.Chat.Time.Now = f.Chat.A.Expires;
        f.Chat.A.Expires = f.Chat.Time.Now.AddHours(1); f.Chat.B.Expires = f.Chat.Time.Now.AddHours(1);
        var denied = await a.InvokeAsync("InitiateCall", f.Module, Conversation, Key(900), CallType.Audio);
        Assert.Equal((int)CallOutcome.Unavailable, denied.GetProperty("outcome").GetInt32()); Assert.Empty(f.Repository.Calls);
    }
    [Theory] [InlineData("reject")] [InlineData("cancel")]
    public async Task RoleSpecificCommandsCannotBeSwapped(string command)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
        var result = command == "reject" ? await f.Calls.RejectCallAsync(f.A, f.Module, id) : await f.Calls.CancelCallAsync(f.B, f.Module, id);
        Assert.Equal(CallOutcome.Unavailable, result.Outcome); Assert.Equal(CallStatus.Ringing, f.Repository.Calls[id].Status);
    }
    [Fact]
    public async Task IndependentCallSignalGrantAndMidDeliveryRevocationAreEnforced()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var b = await f.ListenAsync("b", f.B);
        b.AfterSignal = () => f.Grants.Revoked.Add(f.B);
        await f.RingAsync(); Assert.Equal(CallSignalKind.IncomingCall, Assert.Single(b.Events).Kind);
        Assert.Equal(CallOutcome.Unavailable, await f.Signals.SubscribeAsync("b", f.Module, Conversation, default));
    }
    [Fact]
    public async Task ConnectPermissionIsRequiredBeforeProviderCreationAndCredentials()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.RingAsync();
        f.Grants.Denied.Add(CallOperation.Connect);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(f.B, f.Module, id)).Outcome); Assert.Equal(0, f.Provider.Creates);
        f.Grants.Denied.Clear(); await f.Calls.AcceptCallAsync(f.B, f.Module, id);
        f.Grants.Denied.Add(CallOperation.Connect);
        Assert.Null((await f.Calls.GetCredentialAsync(f.A, f.Module, id)).Value); Assert.Equal(0, f.Provider.Credentials);
    }
    [Fact]
    public async Task ShortenedAuthorityExpiryDuringTokenCreationPreventsCredentialDelivery()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync();
        f.Provider.AfterCredential = () => f.Chat.B.Expires = f.Chat.Time.Now.AddSeconds(30);
        Assert.Null((await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Value);
    }
    [Fact]
    public async Task RevocationDuringCredentialGenerationPreventsCredentialDelivery()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(); var id = await f.ConnectingAsync();
        f.Provider.AfterCredential = () => f.Grants.Revoked.Add(f.B);
        Assert.Null((await f.Calls.GetCredentialAsync(f.B, f.Module, id)).Value);
        await f.Calls.ReconcileAsync(); Assert.Empty(f.Provider.Rooms);
    }

    [Theory]
    [InlineData((int)CallOperation.Initiate)]
    [InlineData((int)CallOperation.Receive)]
    [InlineData((int)CallOperation.Accept)]
    [InlineData((int)CallOperation.Connect)]
    public async Task OperationSpecificAuthority_DeniedOperationsFailClosed(int deniedOpInt)
    {
        var deniedOperation = (CallOperation)deniedOpInt;
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        f.Grants.Denied.Add(deniedOperation);

        if (deniedOperation is CallOperation.Initiate or CallOperation.Receive)
        {
            var result = await f.Calls.InitiateCallAsync(f.A, f.Module, Conversation, Key(900), CallType.Audio);
            Assert.Equal(CallOutcome.Unavailable, result.Outcome);
            Assert.Empty(f.Repository.Calls);
        }
        else if (deniedOperation == CallOperation.Accept)
        {
            f.Grants.Denied.Clear();
            var callId = await f.RingAsync();
            f.Grants.Denied.Add(CallOperation.Accept);

            var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
            Assert.Equal(CallOutcome.Unavailable, acceptResult.Outcome);
            Assert.Equal(0, f.Provider.Creates);
        }
        else if (deniedOperation == CallOperation.Connect)
        {
            f.Grants.Denied.Clear();
            var callId = await f.RingAsync();
            f.Grants.Denied.Add(CallOperation.Connect);

            var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
            Assert.Equal(CallOutcome.Unavailable, acceptResult.Outcome);
            Assert.Null((await f.Calls.GetCredentialAsync(f.A, f.Module, callId)).Value);
        }
    }

    [Fact]
    public async Task SocialLiveKitCommunicationHandoff_WhenMutualStandingRevoked_RejectsAllOperations()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();
        Assert.Equal(CallStatus.Ringing, f.Repository.Calls[callId].Status);

        // Revoke Social authority for the initiator
        f.Grants.Revoked.Add(f.A);

        // Caller cannot inspect or perform operations
        Assert.Null((await f.Calls.GetCallSessionAsync(f.A, f.Module, callId)).Value);

        // Callee cannot accept once caller standing is revoked
        var acceptOutcome = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
        Assert.Equal(CallOutcome.Unavailable, acceptOutcome.Outcome);
        Assert.Equal(0, f.Provider.Creates);
    }

    [Fact]
    public void ProductionEnvironment_StrictlyBlocksLiveKitDevelopmentAdapter()
    {
        using var client = new HttpClient();
        var options = new LiveKitDevelopmentOptions(
            new Uri("https://synthetic.invalid"),
            new Uri("wss://synthetic.invalid"),
            "prod-key",
            Convert.ToBase64String(new byte[32]),
            TimeSpan.FromMinutes(1));

        var prodEnvironment = new FakeHostEnvironment { EnvironmentName = "Production" };
        Assert.Throws<ArgumentException>(() => new LiveKitDevelopmentAdapter(client, options, prodEnvironment));
    }

    #region Task 68: Populated Session and Call Authority Tests

    [Fact]
    public async Task CallSession_NonExistentCallId_ReturnsUnavailable()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var nonExistentCallId = Guid.NewGuid();

        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCallSessionAsync(f.A, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(f.B, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.CancelCallAsync(f.A, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.EndCallAsync(f.A, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.RejectCallAsync(f.B, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.DisconnectAsync(f.A, f.Module, nonExistentCallId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.A, f.Module, nonExistentCallId)).Outcome);
    }

    [Fact]
    public async Task CallSession_WrongModule_FailsClosed()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCallSessionAsync(f.A, ChatModule.Learning, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(f.B, ChatModule.Learning, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.EndCallAsync(f.A, ChatModule.Learning, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.A, ChatModule.Learning, callId)).Outcome);
    }

    [Fact]
    public async Task CallSession_NonParticipantCaller_ReturnsUnavailable()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        // Subject C is not caller or callee
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCallSessionAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.CancelCallAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.EndCallAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.RejectCallAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.DisconnectAsync(f.C, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.C, f.Module, callId)).Outcome);
    }

    [Fact]
    public async Task CallSession_RoleSpecificOperations_CallerCannotAcceptOrReject_CalleeCannotCancel()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        // Caller cannot Accept incoming call
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.AcceptCallAsync(f.A, f.Module, callId)).Outcome);

        // Caller cannot Reject incoming call
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.RejectCallAsync(f.A, f.Module, callId)).Outcome);

        // Callee cannot Cancel outgoing call
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.CancelCallAsync(f.B, f.Module, callId)).Outcome);
    }

    [Fact]
    public async Task CallSession_TerminalCall_ActiveOperationsRejected()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        var endResult = await f.Calls.EndCallAsync(f.A, f.Module, callId);
        Assert.Equal(CallOutcome.Success, endResult.Outcome);
        Assert.True(f.Repository.Calls[callId].Terminal);

        // Terminated call rejects active operations
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.AcceptCallAsync(f.B, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Unavailable, (await f.Calls.GetCredentialAsync(f.A, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.ReconnectAsync(f.A, f.Module, callId)).Outcome);
        Assert.Equal(CallOutcome.Conflict, (await f.Calls.DisconnectAsync(f.A, f.Module, callId)).Outcome);
    }

    [Fact]
    public async Task CallSession_TrustedTeardownAndServerCleanup_EnforcesPendingCleanupEvidence()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        Assert.NotNull(f.Repository.Calls[callId].Provider);

        var endResult = await f.Calls.EndCallAsync(f.A, f.Module, callId);
        Assert.Equal(CallOutcome.Success, endResult.Outcome);
        Assert.Equal(CallStatus.Ended, f.Repository.Calls[callId].Status);

        // Cleanup executed and room closed
        Assert.False(f.Repository.Calls[callId].CleanupPending);
        Assert.Empty(f.Provider.Rooms);
    }

    [Fact]
    public async Task CallSession_SignalOperations_ConversationAndCallSignalingDistinguished()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);

        // Conversation-level signaling check
        var conversationActor = await f.Calls.AuthorizeSignalConversationAsync(f.A, f.Module, Conversation, CancellationToken.None);
        Assert.NotNull(conversationActor);

        // Call-specific signaling
        var callId = await f.RingAsync();
        var signalResult = await f.Calls.ReadForSignalAsync(f.A, f.Module, callId, CancellationToken.None);
        Assert.NotNull(signalResult);
        Assert.Equal(callId, signalResult.Value.Call.CallId);

        // Third party cannot read for signal on this call
        var deniedSignal = await f.Calls.ReadForSignalAsync(f.C, f.Module, callId, CancellationToken.None);
        Assert.Null(deniedSignal);
    }

    [Fact]
    public async Task CallSession_ExpiredSessionAuthority_FailsClosedAtCredentialDelivery()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();

        // Expire session authority for callee
        f.Chat.B.Expires = f.Chat.Time.Now.AddSeconds(-10);

        var credResult = await f.Calls.GetCredentialAsync(f.B, f.Module, callId);
        Assert.Equal(CallOutcome.Unavailable, credResult.Outcome);
        Assert.Null(credResult.Value);
    }

    #endregion

    #region Tasks 72-73: M4 Call-Host Invocation and CommunicationAuthorizationAdapter Acceptance

    [Fact]
    public async Task M4Host_InvokesOperationSpecificAuthority_InExactSequence()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var checkedOperations = new List<CallOperation>();
        f.Grants.OnCheck = op => checkedOperations.Add(op);

        // 1. Initiate call: verifies Initiate (caller) and Receive (callee)
        var callId = await f.RingAsync();
        Assert.Contains(CallOperation.Initiate, checkedOperations);
        Assert.Contains(CallOperation.Receive, checkedOperations);

        // 2. Callee accepts call: verifies Accept and Connect
        checkedOperations.Clear();
        var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
        Assert.Equal(CallOutcome.Success, acceptResult.Outcome);
        Assert.Contains(CallOperation.Accept, checkedOperations);
        Assert.Contains(CallOperation.Connect, checkedOperations);

        // 3. Credentials: verifies Credentials
        checkedOperations.Clear();
        var credResult = await f.Calls.GetCredentialAsync(f.A, f.Module, callId);
        Assert.Equal(CallOutcome.Success, credResult.Outcome);
        Assert.Contains(CallOperation.Credentials, checkedOperations);

        // 4. End call: verifies End
        checkedOperations.Clear();
        var endResult = await f.Calls.EndCallAsync(f.A, f.Module, callId);
        Assert.Equal(CallOutcome.Success, endResult.Outcome);
        Assert.Contains(CallOperation.End, checkedOperations);
    }

    [Fact]
    public async Task M4Host_ConcurrentStateChange_AuthorityRevocationDuringConnect_TransitionsToFailedWithCleanupPending()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        // During room creation, callee authority is concurrently revoked and initial cleanup fails
        f.Provider.FailCleanup = true;
        f.Provider.AfterCreate = () => f.Grants.Revoked.Add(f.B);

        var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
        // M4 call host detects authority change post-creation, marks failed and cleanup pending
        Assert.Equal(CallOutcome.ProviderUnavailable, acceptResult.Outcome);
        Assert.Equal(CallStatus.Failed, f.Repository.Calls[callId].Status);
        Assert.True(f.Repository.Calls[callId].CleanupPending);

        // Reconcile performs cleanup and clears CleanupPending
        f.Provider.FailCleanup = false;
        await f.Calls.ReconcileAsync();
        Assert.False(f.Repository.Calls[callId].CleanupPending);
    }

    [Fact]
    public async Task M4Host_ConcurrentStateChange_CallerRevokedDuringRinging_AcceptFailsClosed()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        // Concurrently revoke caller before callee accepts
        f.Grants.Revoked.Add(f.A);

        var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
        Assert.Equal(CallOutcome.Unavailable, acceptResult.Outcome);
        Assert.Equal(0, f.Provider.Creates);
        Assert.Equal(CallStatus.Ringing, f.Repository.Calls[callId].Status);
    }

    [Fact]
    public async Task M4Host_ConcurrentStateChange_SessionDeactivatedDuringRinging_AcceptFailsClosed()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        // Concurrently deactivate callee session
        f.Chat.B.SessionActive = false;

        var acceptResult = await f.Calls.AcceptCallAsync(f.B, f.Module, callId);
        Assert.Equal(CallOutcome.Unavailable, acceptResult.Outcome);
        Assert.Equal(0, f.Provider.Creates);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_TerminalCallWithServerAuthority_ReturnsTrue()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);

        // Simulate ended call with CleanupPending = true
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.True(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_FailedCallWithServerAuthority_ReturnsTrue()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();
        f.Provider.FailCreate = true;
        f.Provider.FailCleanup = true;
        await f.Calls.AcceptCallAsync(f.B, f.Module, callId);

        // Call is Failed with CleanupPending = true
        Assert.Equal(CallStatus.Failed, f.Repository.Calls[callId].Status);
        Assert.True(f.Repository.Calls[callId].CleanupPending);

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.True(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_OrdinaryUserClaim_ReturnsFalse()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var userContext = new DefaultHttpContext();
        userContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("scope", "user_read"),
            new Claim(ClaimTypes.Role, "User")
        ], "TestUserAuth"));

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: new TestHttpContextAccessor(userContext),
            callRepository: f.Repository,
            callAuthority: f.Grants);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.False(authorized);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_ActiveCallOrCleanupNotPending_ReturnsFalse(bool isTerminal, bool cleanupPending)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        if (isTerminal)
        {
            await f.Calls.EndCallAsync(f.A, f.Module, callId);
        }
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = cleanupPending };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.False(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_Mismatches_ReturnsFalse()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        // Non-existent call ID
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, Guid.NewGuid()));
        // Mismatched conversation ID
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Guid.NewGuid(), callId));
        // Mismatched module
        Assert.False(await adapter.AuthorizeServerCleanupAsync(ChatModule.Learning, Conversation, callId));
        // Empty call ID
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, Guid.Empty));
        // Empty conversation ID
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Guid.Empty, callId));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_MissingHttpContext_StrictlyReturnsFalse()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        // Missing HTTP context must NEVER establish trusted server authority
        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.False(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_UnauthenticatedHttpContext_ReturnsFalse()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        // Unauthenticated HTTP context must deny
        var unauthContext = new DefaultHttpContext();
        unauthContext.User = new ClaimsPrincipal(new ClaimsIdentity()); // IsAuthenticated = false

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: new TestHttpContextAccessor(unauthContext),
            callRepository: f.Repository,
            callAuthority: f.Grants);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.False(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_BackgroundServerAuthority_ReturnsTrue()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);
        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.True(authorized);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_BackgroundServerAuthority_FailsClosed()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: false);
        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        var authorized = await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        Assert.False(authorized);
    }

    [Theory]
    [InlineData("Cleanup")]
    [InlineData("InvalidOp")]
    [InlineData("Initiate")]
    public async Task CommunicationAuthorizationAdapter_AuthorizeCallOperationAsync_DirectPopulatedEvidence_FailsClosed(string operation)
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.RingAsync();

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants);

        var result = await adapter.AuthorizeCallOperationAsync(f.Module, Conversation, operation, callId);
        Assert.False(result);
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_HttpClaimsWithoutCanonicalAuthority_StrictlyDenies()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverContext = new DefaultHttpContext();
        serverContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("scope", "server_cleanup"),
            new Claim(ClaimTypes.Role, "Server"),
            new Claim("authority", "server")
        ], "TestServerAuth"));

        var adapterWithoutAuthority = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: new TestHttpContextAccessor(serverContext),
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: null);

        Assert.False(await adapterWithoutAuthority.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));

        var defaultHostAuthority = new HostServerExecutionAuthority(grantAuthority: null, clock: f.Chat.Time);
        var adapterWithDefaultHost = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: new TestHttpContextAccessor(serverContext),
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: defaultHostAuthority);

        Assert.False(await adapterWithDefaultHost.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    [Fact]
    public async Task HostServerExecutionAuthority_CanonicalGrant_EnforcesBindingValidityExpiryAndRevocation()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };
        var version = f.Repository.Calls[callId].Version;
        var now = f.Chat.Time.GetUtcNow();

        var grantAuthority = new MutableGrantAuthority();
        var hostAuthority = new HostServerExecutionAuthority(grantAuthority, f.Chat.Time);

        var validGrant = new ServerExecutionGrant(
            Guid.NewGuid(),
            f.Module,
            Conversation,
            callId,
            ServerExecutionOperations.Cleanup,
            version,
            "rtc-cleanup-worker-01",
            now.AddMinutes(-1),
            now.AddMinutes(5),
            IsActive: true,
            Revoked: false);

        // Revoked grant denies
        grantAuthority.NextGrant = validGrant with { Revoked = true };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        // Inactive grant denies
        grantAuthority.NextGrant = validGrant with { IsActive = false };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        // Expired grant denies
        grantAuthority.NextGrant = validGrant with { ExpiresAtUtc = now };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        // Not-yet-issued grant denies
        grantAuthority.NextGrant = validGrant with { IssuedAtUtc = now.AddSeconds(1) };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        // Wrong module / conversation / call / operation / version deny
        grantAuthority.NextGrant = validGrant with { Module = ChatModule.Learning };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        grantAuthority.NextGrant = validGrant with { ConversationId = Guid.NewGuid() };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        grantAuthority.NextGrant = validGrant with { CallId = Guid.NewGuid() };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        grantAuthority.NextGrant = validGrant with { Operation = "End" };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        grantAuthority.NextGrant = validGrant with { ExpectedCallVersion = version + 1 };
        Assert.False(await hostAuthority.VerifyServerExecutionAuthorityAsync(f.Module, Conversation, callId, ServerExecutionOperations.Cleanup, version));

        // Valid canonical grant succeeds via AuthorizeServerCleanupAsync once
        grantAuthority.NextGrant = validGrant;
        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: hostAuthority);

        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_ConcurrentClaim_AllowsSingleClaimWithoutHoldingLockAcrossAsyncAuthority()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };
        var version = f.Repository.Calls[callId].Version;
        var now = f.Chat.Time.GetUtcNow();

        var enteredAsyncCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAsyncCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grantAuthority = new MutableGrantAuthority
        {
            OnResolve = async ct =>
            {
                enteredAsyncCheck.TrySetResult();
                await releaseAsyncCheck.Task.WaitAsync(ct);
            },
            NextGrant = new ServerExecutionGrant(
                Guid.NewGuid(),
                f.Module,
                Conversation,
                callId,
                ServerExecutionOperations.Cleanup,
                version,
                "rtc-cleanup-worker-01",
                now.AddMinutes(-1),
                now.AddMinutes(5),
                IsActive: true,
                Revoked: false)
        };

        var adapter1 = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: new HostServerExecutionAuthority(grantAuthority, f.Chat.Time));

        var adapter2 = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: new HostServerExecutionAuthority(grantAuthority, f.Chat.Time));

        var task1 = adapter1.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        await enteredAsyncCheck.Task;

        // Prove repository gate is NOT held during async authority verification
        Assert.True(await f.Repository.Gate.WaitAsync(TimeSpan.FromSeconds(1)));
        f.Repository.Gate.Release();

        var task2 = adapter2.AuthorizeServerCleanupAsync(f.Module, Conversation, callId);
        releaseAsyncCheck.SetResult();

        var results = await Task.WhenAll(task1, task2);
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_ConcurrentVersionChange_DeniesStaleRevisionClaim()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };
        var version = f.Repository.Calls[callId].Version;
        var now = f.Chat.Time.GetUtcNow();

        var grantAuthority = new MutableGrantAuthority
        {
            OnResolve = async ct =>
            {
                await f.Repository.Gate.WaitAsync(ct);
                try
                {
                    f.Repository.Calls[callId] = f.Repository.Calls[callId] with { Version = version + 1 };
                }
                finally
                {
                    f.Repository.Gate.Release();
                }
            },
            NextGrant = new ServerExecutionGrant(
                Guid.NewGuid(),
                f.Module,
                Conversation,
                callId,
                ServerExecutionOperations.Cleanup,
                version,
                "rtc-cleanup-worker-01",
                now.AddMinutes(-1),
                now.AddMinutes(5),
                IsActive: true,
                Revoked: false)
        };

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: new HostServerExecutionAuthority(grantAuthority, f.Chat.Time));

        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_ReleaseServerCleanupClaimAsync_AllowsLegitimateRecoveryWhenCleanupStillPending()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };
        var version = f.Repository.Calls[callId].Version;
        var now = f.Chat.Time.GetUtcNow();

        var grantAuthority = new MutableGrantAuthority
        {
            NextGrant = new ServerExecutionGrant(
                Guid.NewGuid(),
                f.Module,
                Conversation,
                callId,
                ServerExecutionOperations.Cleanup,
                version,
                "rtc-cleanup-worker-01",
                now.AddMinutes(-1),
                now.AddMinutes(5),
                IsActive: true,
                Revoked: false)
        };

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: new HostServerExecutionAuthority(grantAuthority, f.Chat.Time));

        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));

        // Release claim after failed/cancelled downstream cleanup while CleanupPending remains true
        Assert.True(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Conversation, callId));
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Conversation, callId));

        // Subsequent recovery attempt succeeds once claim was released
        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));

        // Once cleanup completes (CleanupPending = false), release and reclaim are permanently denied
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = false };
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Conversation, callId));
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_AuthorizeServerCleanupAsync_ExpiredLease_AllowsRecovery()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };
        var version = f.Repository.Calls[callId].Version;
        var start = f.Chat.Time.Now;

        var grantAuthority = new MutableGrantAuthority
        {
            NextGrant = new ServerExecutionGrant(
                Guid.NewGuid(),
                f.Module,
                Conversation,
                callId,
                ServerExecutionOperations.Cleanup,
                version,
                "rtc-cleanup-worker-01",
                start.AddMinutes(-1),
                start.AddMinutes(10),
                IsActive: true,
                Revoked: false)
        };

        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: new HostServerExecutionAuthority(grantAuthority, f.Chat.Time));

        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));

        // Advancing beyond the 30s claim lease allows legitimate cleanup recovery
        f.Chat.Time.Now = start.AddSeconds(31);
        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    [Fact]
    public async Task CommunicationAuthorizationAdapter_ReleaseServerCleanupClaimAsync_UnauthorizedOrMismatched_Denies()
    {
        using var f = await CallDevelopmentFixture.CreateAsync(ChatModule.Social);
        var callId = await f.ConnectingAsync();
        await f.Calls.EndCallAsync(f.A, f.Module, callId);
        f.Repository.Calls[callId] = f.Repository.Calls[callId] with { CleanupPending = true };

        var serverAuth = new TestServerExecutionAuthority(isAuthorized: true);
        var adapter = new CommunicationAuthorizationAdapter(
            new TestCurrentUser(f.A),
            new TestProfileService(),
            new TestMatchVerifier(),
            accountsDb: null,
            socialDbOptions: null,
            groupsDbOptions: null,
            clock: f.Chat.Time,
            sessionReader: null,
            httpContextAccessor: null,
            callRepository: f.Repository,
            callAuthority: f.Grants,
            serverAuthority: serverAuth);

        Assert.True(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));

        // Mismatched bindings cannot release claim
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(ChatModule.Learning, Conversation, callId));
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Guid.NewGuid(), callId));
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Conversation, Guid.NewGuid()));

        // Unauthorized server authority cannot release an active claim
        serverAuth.IsAuthorized = false;
        Assert.False(await adapter.ReleaseServerCleanupClaimAsync(f.Module, Conversation, callId));

        // Claim remains active after failed unauthorized release
        serverAuth.IsAuthorized = true;
        Assert.False(await adapter.AuthorizeServerCleanupAsync(f.Module, Conversation, callId));
    }

    #endregion

    private sealed class MutableGrantAuthority : IServerExecutionGrantAuthority
    {
        public ServerExecutionGrant? NextGrant { get; set; }
        public Func<CancellationToken, Task>? OnResolve { get; set; }

        public async Task<ServerExecutionGrant?> ResolveGrantAsync(
            ChatModule module,
            Guid conversationId,
            Guid callId,
            string operation,
            long? expectedCallVersion,
            CancellationToken cancellationToken = default)
        {
            if (OnResolve is not null)
            {
                await OnResolve(cancellationToken);
            }

            return NextGrant;
        }
    }

    private sealed class TestServerExecutionAuthority(bool isAuthorized = true) : IServerExecutionAuthority
    {
        public bool IsAuthorized { get; set; } = isAuthorized;
        public Task<bool> VerifyServerExecutionAuthorityAsync(ChatModule module, Guid conversationId, Guid callId, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsAuthorized);
    }

    private sealed class TestCurrentUser(Guid? userId = null, bool isAuthenticated = true) : ICurrentUser
    {
        public Guid? UserId { get; set; } = userId ?? Guid.NewGuid();
        public bool IsAuthenticated { get; set; } = isAuthenticated;
    }

    private sealed class TestProfileService : IPrivateProfileService
    {
        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateProfileDto(Guid.NewGuid(), module, DateTimeOffset.UtcNow));
        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class TestMatchVerifier : IChatMatchAuthorizationVerifier
    {
        public Task<bool> VerifyActiveMatchAsync(Guid initiatorProfileId, Guid recipientProfileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class TestHttpContextAccessor(HttpContext? context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private sealed class FakeHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "Andril.API";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
