using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

// This prerequisite can also run after the published group migration on an
// already-upgraded database. The final migration reapplies the active-member rules.
[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261202060000_MessagingParticipantPolicyCorrection")]
public sealed class MessagingParticipantPolicyCorrection : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP POLICY chat_conversations_participant_select ON andril_chat.conversations;
        DROP POLICY chat_participants_member_select ON andril_chat.conversation_participants;
        DROP POLICY chat_messages_participant_select ON andril_chat.messages;

        -- The participant table policy must never query itself. Other policies
        -- see only the current profile's participant row through this policy.
        CREATE POLICY chat_participants_member_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                conversation_participants.module = nullif(current_setting('andril.module', true), '')
                AND conversation_participants.module_profile_id =
                    nullif(current_setting('andril.profile', true), '')::uuid
            );

        CREATE POLICY chat_conversations_participant_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                conversations.module = nullif(current_setting('andril.module', true), '')
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = conversations.module
                      AND p.conversation_id = conversations.conversation_id
                      AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                )
            );

        CREATE POLICY chat_messages_participant_select ON andril_chat.messages
            FOR SELECT TO CURRENT_USER USING (
                messages.module = nullif(current_setting('andril.module', true), '')
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = messages.module
                      AND p.conversation_id = messages.conversation_id
                      AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                )
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- Rollback retains the safe policy shape. Restoring the published recursive
        -- text would make the initial migration unusable again.
        SELECT 1;
        """);
}
