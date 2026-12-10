using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Andril.Persistence.Migrations.Messaging;

// The second published migration may already have run before the prerequisite
// correction was shipped. This forward migration is applied in both histories.
[DbContext(typeof(MessagingStoreDbContext))]
[Migration("20261203030000_MessagingActiveParticipantPolicyCorrection")]
public sealed class MessagingActiveParticipantPolicyCorrection : Migration
{
    protected override void BuildTargetModel(ModelBuilder modelBuilder) =>
        modelBuilder.HasDefaultSchema("andril_chat");

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP POLICY chat_conversations_participant_select ON andril_chat.conversations;
        DROP POLICY chat_participants_member_select ON andril_chat.conversation_participants;
        DROP POLICY chat_messages_participant_select ON andril_chat.messages;
        DROP POLICY chat_message_receipts_scope ON andril_chat.message_receipts;

        CREATE POLICY chat_participants_member_select ON andril_chat.conversation_participants
            FOR SELECT TO CURRENT_USER USING (
                conversation_participants.module = nullif(current_setting('andril.module', true), '')
                AND conversation_participants.module_profile_id =
                    nullif(current_setting('andril.profile', true), '')::uuid
                AND conversation_participants.is_active
            );

        CREATE POLICY chat_conversations_participant_select ON andril_chat.conversations
            FOR SELECT TO CURRENT_USER USING (
                conversations.module = nullif(current_setting('andril.module', true), '')
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = conversations.module
                      AND p.conversation_id = conversations.conversation_id
                      AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                      AND p.is_active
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
                      AND p.is_active
                )
            );

        CREATE POLICY chat_message_receipts_scope ON andril_chat.message_receipts
            FOR SELECT TO CURRENT_USER USING (
                message_receipts.module = nullif(current_setting('andril.module', true), '')
                AND EXISTS (
                    SELECT 1 FROM andril_chat.conversation_participants p
                    WHERE p.module = message_receipts.module
                      AND p.conversation_id = message_receipts.conversation_id
                      AND p.module_profile_id = nullif(current_setting('andril.profile', true), '')::uuid
                      AND p.is_active
                )
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        -- The published group migration drops is_active next. Return to the
        -- prerequisite's nonrecursive policy shape before that column goes.
        DROP POLICY chat_conversations_participant_select ON andril_chat.conversations;
        DROP POLICY chat_participants_member_select ON andril_chat.conversation_participants;
        DROP POLICY chat_messages_participant_select ON andril_chat.messages;
        DROP POLICY chat_message_receipts_scope ON andril_chat.message_receipts;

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
}
