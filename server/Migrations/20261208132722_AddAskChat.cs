using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddAskChat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AskDeliveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AskId = table.Column<Guid>(type: "uuid", nullable: false),
                    LinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ReplyHandle = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ChannelMessageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SentVersion = table.Column<int>(type: "integer", nullable: false),
                    SentSeq = table.Column<int>(type: "integer", nullable: false),
                    SentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AskDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AskDeliveries_Asks_AskId",
                        column: x => x.AskId,
                        principalTable: "Asks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AskInboundReceipts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProviderMessageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    GatewayId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ProviderUserId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AskInboundReceipts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChatIdentityLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Workspace = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProviderUserId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ReplyHandle = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    GatewayId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatIdentityLinks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChatLinkCodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LinkId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatLinkCodes", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AskDeliveries_AskId_Provider_ConversationId",
                table: "AskDeliveries",
                columns: new[] { "AskId", "Provider", "ConversationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AskDeliveries_Provider_ConversationId_ChannelMessageId",
                table: "AskDeliveries",
                columns: new[] { "Provider", "ConversationId", "ChannelMessageId" });

            migrationBuilder.CreateIndex(
                name: "IX_AskInboundReceipts_Provider_ConversationId_ProviderMessageId",
                table: "AskInboundReceipts",
                columns: new[] { "Provider", "ConversationId", "ProviderMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChatIdentityLinks_Login",
                table: "ChatIdentityLinks",
                column: "Login");

            migrationBuilder.CreateIndex(
                name: "IX_ChatIdentityLinks_Provider_Workspace_ProviderUserId",
                table: "ChatIdentityLinks",
                columns: new[] { "Provider", "Workspace", "ProviderUserId" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChatLinkCodes_CodeHash",
                table: "ChatLinkCodes",
                column: "CodeHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AskDeliveries");

            migrationBuilder.DropTable(
                name: "AskInboundReceipts");

            migrationBuilder.DropTable(
                name: "ChatIdentityLinks");

            migrationBuilder.DropTable(
                name: "ChatLinkCodes");
        }
    }
}
