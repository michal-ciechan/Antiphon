using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddDatabaseReleaseStamp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DatabaseReleaseStamps",
                columns: table => new
                {
                    Id = table.Column<bool>(type: "boolean", nullable: false),
                    Release = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DatabaseReleaseStamps", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE "DatabaseReleaseStamps" IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF EXISTS (SELECT FROM "DatabaseReleaseStamps") THEN
                        RAISE EXCEPTION USING ERRCODE = '55000',
                            MESSAGE = 'Roll back the server on the expanded schema to preserve the database release stamp.';
                    END IF;
                END;
                $guard$;
                """);
            migrationBuilder.DropTable(name: "DatabaseReleaseStamps");
        }
    }
}
