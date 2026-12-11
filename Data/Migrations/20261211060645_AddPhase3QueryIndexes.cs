using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SRAAS.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPhase3QueryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_messages_channel_created",
                table: "messages");

            migrationBuilder.DropIndex(
                name: "IX_message_attachments_org_id",
                table: "message_attachments");

            migrationBuilder.DropIndex(
                name: "IX_channels_org_id",
                table: "channels");

            migrationBuilder.DropIndex(
                name: "IX_channel_members_org_member_id",
                table: "channel_members");

            migrationBuilder.RenameIndex(
                name: "IX_message_attachments_message_id",
                table: "message_attachments",
                newName: "idx_attachments_message");

            migrationBuilder.CreateIndex(
                name: "idx_refresh_tokens_expires",
                table: "refresh_tokens",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "idx_refresh_tokens_revoked_used",
                table: "refresh_tokens",
                columns: new[] { "is_revoked", "last_used_at" });

            migrationBuilder.CreateIndex(
                name: "idx_messages_channel_created_id",
                table: "messages",
                columns: new[] { "channel_id", "created_at", "id" },
                descending: new[] { false, true, true },
                filter: "is_deleted = false");

            migrationBuilder.CreateIndex(
                name: "idx_messages_org_channel_active",
                table: "messages",
                columns: new[] { "org_id", "channel_id" },
                filter: "is_deleted = false");

            migrationBuilder.CreateIndex(
                name: "idx_attachments_created",
                table: "message_attachments",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "idx_attachments_org_created",
                table: "message_attachments",
                columns: new[] { "org_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "idx_devices_org_last_seen",
                table: "devices",
                columns: new[] { "org_id", "last_seen_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "idx_channels_org_app_device",
                table: "channels",
                columns: new[] { "org_id", "app_id", "device_id" });

            migrationBuilder.CreateIndex(
                name: "idx_channels_org_device",
                table: "channels",
                columns: new[] { "org_id", "device_id" });

            migrationBuilder.CreateIndex(
                name: "idx_channel_members_member_channel",
                table: "channel_members",
                columns: new[] { "org_member_id", "channel_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_refresh_tokens_expires",
                table: "refresh_tokens");

            migrationBuilder.DropIndex(
                name: "idx_refresh_tokens_revoked_used",
                table: "refresh_tokens");

            migrationBuilder.DropIndex(
                name: "idx_messages_channel_created_id",
                table: "messages");

            migrationBuilder.DropIndex(
                name: "idx_messages_org_channel_active",
                table: "messages");

            migrationBuilder.DropIndex(
                name: "idx_attachments_created",
                table: "message_attachments");

            migrationBuilder.DropIndex(
                name: "idx_attachments_org_created",
                table: "message_attachments");

            migrationBuilder.DropIndex(
                name: "idx_devices_org_last_seen",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "idx_channels_org_app_device",
                table: "channels");

            migrationBuilder.DropIndex(
                name: "idx_channels_org_device",
                table: "channels");

            migrationBuilder.DropIndex(
                name: "idx_channel_members_member_channel",
                table: "channel_members");

            migrationBuilder.RenameIndex(
                name: "idx_attachments_message",
                table: "message_attachments",
                newName: "IX_message_attachments_message_id");

            migrationBuilder.CreateIndex(
                name: "idx_messages_channel_created",
                table: "messages",
                columns: new[] { "channel_id", "created_at" },
                descending: new[] { false, true },
                filter: "is_deleted = false");

            migrationBuilder.CreateIndex(
                name: "IX_message_attachments_org_id",
                table: "message_attachments",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "IX_channels_org_id",
                table: "channels",
                column: "org_id");

            migrationBuilder.CreateIndex(
                name: "IX_channel_members_org_member_id",
                table: "channel_members",
                column: "org_member_id");
        }
    }
}
