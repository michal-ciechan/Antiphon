using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewSourcePinEventMerges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "MergeConfidence",
                table: "ReviewSourcePinEvents",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MergeMethod",
                table: "ReviewSourcePinEvents",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MergeModel",
                table: "ReviewSourcePinEvents",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NewHash",
                table: "ReviewSourcePinEvents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OldHash",
                table: "ReviewSourcePinEvents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PullRequestUrl",
                table: "ReviewSourcePinEvents",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MergeConfidence",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "MergeMethod",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "MergeModel",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "NewHash",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "OldHash",
                table: "ReviewSourcePinEvents");

            migrationBuilder.DropColumn(
                name: "PullRequestUrl",
                table: "ReviewSourcePinEvents");
        }
    }
}
