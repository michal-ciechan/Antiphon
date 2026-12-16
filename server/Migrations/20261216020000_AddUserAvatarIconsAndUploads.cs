using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    /// <summary>
    /// GitHub #290: how each avatar was set and the shown upload's hash on Users, the uploaded pictures, and the reserved icons. Icons chosen
    /// under GitHub #289 count as chosen (their keys are kept by the new icon set).
    /// </summary>
    public partial class AddUserAvatarIconsAndUploads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AvatarSource",
                table: "Users",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AvatarUploadSha",
                table: "Users",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.Sql("""UPDATE "Users" SET "AvatarSource" = 'chosen' WHERE "AvatarIcon" IS NOT NULL;""");

            migrationBuilder.CreateTable(
                name: "AvatarIconReservations",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Note = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ReservedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ReservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AvatarIconReservations", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "UserAvatarUploads",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    ContentType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Size = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    UploadedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    UploadedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReviewedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserAvatarUploads", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_UserAvatarUploads_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_UserAvatarUploads_Status",
                table: "UserAvatarUploads",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AvatarIconReservations");

            migrationBuilder.DropTable(
                name: "UserAvatarUploads");

            migrationBuilder.DropColumn(
                name: "AvatarSource",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AvatarUploadSha",
                table: "Users");
        }
    }
}
