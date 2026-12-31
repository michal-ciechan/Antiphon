using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddHotProbeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Adopt a matching index, or build one only while the table is under the inline limit.
            // Above that limit this raises during ACCESS SHARE, before SHARE ROW EXCLUSIVE.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '2s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '5s';");
            migrationBuilder.Sql(HotProbeIndexes.EnsureSql);
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '2s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '5s';");
            // Keep every index. The previous server still runs with them present.
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }
    }
}
