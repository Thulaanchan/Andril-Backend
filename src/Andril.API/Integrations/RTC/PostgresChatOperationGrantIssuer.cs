using Andril.Communication.Interfaces;
using Andril.Persistence.Repositories.Communication;
using Andril.Shared.Authentication;
using Npgsql;
using NpgsqlTypes;

namespace Andril.API.Integrations.RTC;

/// <summary>Request-scoped evidence set only after LiveKit signature verification.</summary>
internal sealed class VerifiedChatWebhookEvidence
{
    private VerifiedLiveKitWebhookEvent? _verified;

    internal void Accept(VerifiedLiveKitWebhookEvent verified) => _verified = verified;

    internal bool Matches(ChatOperationGrantScope scope) => _verified is { } verified
        && scope.ResourceText == verified.EventId
        && scope.ResourceAux == $"{verified.RoomName}\n{verified.EventKind.Trim().ToLowerInvariant()}\n{verified.Fingerprint}";
}

/// <summary>
/// The only production issuer. Rechecks provider-backed caller authorization
/// immediately before minting a 15-second PostgreSQL transaction capability.
/// </summary>
internal sealed class PostgresChatOperationGrantIssuer(
    IChatAccessAuthorizer authorizer,
    ICurrentUser currentUser,
    VerifiedChatWebhookEvidence webhookEvidence,
    IConfiguration configuration) : IChatOperationGrantIssuer
{
    public async Task<ChatIssuedOperationGrant?> IssueAsync(ChatOperationGrantScope scope, int backendPid,
        long transactionId, CancellationToken cancellationToken)
    {
        var account = await AuthorizeAccountAsync(scope, cancellationToken);
        if (backendPid < 1 || transactionId < 1 || account is null)
            return null;

        try
        {
            var connectionString = configuration.GetConnectionString("AndrilMessagingGrantIssuer");
            if (string.IsNullOrWhiteSpace(connectionString)) return null;
            var settings = new NpgsqlConnectionStringBuilder(connectionString)
            {
                IncludeErrorDetail = false,
                PersistSecurityInfo = false,
                LogParameters = false
            };
            if (settings.Username?.Split('.', 2)[0] != "andril_chat_grant_issuer") return null;

            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using (var role = new NpgsqlCommand("""
                SELECT current_user = 'andril_chat_grant_issuer'
                   AND session_user = current_user
                   AND NOT rolsuper AND NOT rolbypassrls
                   AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolreplication
                FROM pg_catalog.pg_roles WHERE rolname = current_user
                """, connection))
            {
                if (await role.ExecuteScalarAsync(cancellationToken) is not true) return null;
            }

            await using var command = new NpgsqlCommand("""
                SELECT andril_chat.issue_operation_grant(
                    @op, @subject, @account, @module, @profile, @conversation, @resource,
                    @resource_text, @resource_aux, @group_id, @backend_pid,
                    @transaction_id)
                """, connection);
            Add(command, "op", NpgsqlDbType.Text, scope.Operation);
            Add(command, "subject", NpgsqlDbType.Uuid, scope.SubjectId);
            Add(command, "account", NpgsqlDbType.Uuid,
                account == Guid.Empty ? null : account);
            Add(command, "module", NpgsqlDbType.Text, scope.Module);
            Add(command, "profile", NpgsqlDbType.Uuid, scope.ActorProfileId);
            Add(command, "conversation", NpgsqlDbType.Uuid, scope.ConversationId);
            Add(command, "resource", NpgsqlDbType.Uuid, scope.ResourceId);
            Add(command, "resource_text", NpgsqlDbType.Text, scope.ResourceText);
            Add(command, "resource_aux", NpgsqlDbType.Text, scope.ResourceAux);
            Add(command, "group_id", NpgsqlDbType.Uuid, scope.GroupId);
            Add(command, "backend_pid", NpgsqlDbType.Integer, backendPid);
            Add(command, "transaction_id", NpgsqlDbType.Bigint, transactionId);
            var result = await command.ExecuteScalarAsync(cancellationToken);
            return result is Guid id && id != Guid.Empty
                ? new ChatIssuedOperationGrant(id, account == Guid.Empty ? null : account)
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Guid?> AuthorizeAccountAsync(ChatOperationGrantScope scope, CancellationToken cancellationToken)
    {
        if (scope.Operation == "webhook")
            return scope.SubjectId is null && scope.Module is null &&
                   webhookEvidence.Matches(scope) ? Guid.Empty : null;

        if (!currentUser.IsAuthenticated || currentUser.UserId is not { } subject
            || subject == Guid.Empty || scope.SubjectId != subject
            || scope.ActorProfileId is not { } profile || profile == Guid.Empty
            || !Enum.TryParse<ChatModule>(scope.Module, true, out var module)
            || !Enum.IsDefined(module))
            return null;

        ChatAuthorizedActor? actor;
        if (scope.Operation == "list" || (scope.Operation == "read_call" && scope.ConversationId is null))
        {
            actor = await authorizer.AuthorizeModuleAsync(module, cancellationToken);
        }
        else
        {
            var target = scope.Operation == "sync_group"
                ? scope.GroupId : scope.ConversationId;
            if (target is not { } id || id == Guid.Empty) return null;
            actor = await authorizer.AuthorizeConversationAsync(module, id, cancellationToken);
        }

        if (actor is null || actor.VerifiedSubjectId != subject
            || actor.Module != module || actor.ModuleProfileId != profile)
            return null;

        var allowed = scope.Operation switch
        {
            "list" => scope.ConversationId is null && scope.ResourceId is null,
            "create_direct" => scope.ResourceId is { } peer && peer != Guid.Empty
                && actor.DirectPeerProfileId == peer,
            "sync_group" => scope.GroupId is not null && scope.ResourceId == scope.GroupId,
            "append" or "receipt" or "read_receipts" or "create_call" =>
                scope.ConversationId is not null && scope.ResourceId is { } resource
                && resource != Guid.Empty,
            "read" => scope.ConversationId is not null,
            "read_call" => scope.ResourceId is { } call && call != Guid.Empty
                && (scope.ConversationId is null
                    ? scope.ResourceText is null && scope.ResourceAux is null
                    : scope.ResourceText == "incoming"
                        && actor.DirectPeerProfileId is { } peer && peer != Guid.Empty
                        && scope.ResourceAux == peer.ToString("D")),
            "transition_call" => scope.ConversationId is not null
                && scope.ResourceId is { } call && call != Guid.Empty
                && scope.ResourceText is "ringing" or "accepted" or "connecting"
                    or "active" or "ended" or "rejected" or "cancelled"
                    or "missed" or "failed" or "disconnected",
            "create_stream" => scope.ConversationId is not null
                && scope.ResourceId is { } stream && stream != Guid.Empty
                && Guid.TryParse(scope.ResourceText, out var idem) && idem != Guid.Empty
                && scope.ResourceAux is { Length: 64 } fingerprint
                && fingerprint.All(Uri.IsHexDigit) && fingerprint == fingerprint.ToLowerInvariant(),
            "read_stream" or "join_stream" or "leave_stream" => scope.ConversationId is not null
                && scope.ResourceId is { } stream && stream != Guid.Empty
                && scope.ResourceText is null && scope.ResourceAux is null,
            "transition_stream" => scope.ConversationId is not null
                && scope.ResourceId is { } stream && stream != Guid.Empty
                && scope.ResourceText is "live" or "ended" or "revoked" or "expired" or "failed"
                && scope.ResourceAux is null,
            "initiate_attachment" => scope.ConversationId is not null
                && scope.ResourceId is { } attachment && attachment != Guid.Empty
                && Guid.TryParse(scope.ResourceText, out var attachmentKey) && attachmentKey != Guid.Empty
                && scope.ResourceAux is { Length: 64 } attachmentFingerprint
                && attachmentFingerprint.All(Uri.IsHexDigit)
                && attachmentFingerprint == attachmentFingerprint.ToLowerInvariant(),
            "complete_attachment" or "read_attachment" => scope.ConversationId is not null
                && scope.ResourceId is { } attachment && attachment != Guid.Empty
                && scope.ResourceText is null && scope.ResourceAux is null,
            "associate_attachment" => scope.ConversationId is not null
                && scope.ResourceId is { } attachment && attachment != Guid.Empty
                && Guid.TryParse(scope.ResourceText, out var message) && message != Guid.Empty
                && scope.ResourceAux is null,
            _ => false
        };
        return allowed ? actor.AccountId : null;
    }

    private static void Add(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}
