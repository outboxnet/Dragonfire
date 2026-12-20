using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dragonfire.WebhookPlatform.SampleApp.Migrations.Outbox
{
    /// <inheritdoc />
    public partial class OutboxOrderingIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_PartitionKey_Status",
                schema: "outbox",
                table: "OutboxMessages");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_Ordering",
                schema: "outbox",
                table: "OutboxMessages",
                columns: new[] { "EntityId", "TenantId", "CreatedAt" },
                filter: "[Status] IN (0, 1) AND [EntityId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessages_Ordering",
                schema: "outbox",
                table: "OutboxMessages");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessages_PartitionKey_Status",
                schema: "outbox",
                table: "OutboxMessages",
                columns: new[] { "TenantId", "UserId", "EntityId", "Status", "LockedUntil" });
        }
    }
}
