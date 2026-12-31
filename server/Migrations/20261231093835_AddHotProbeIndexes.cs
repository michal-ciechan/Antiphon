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
            // Skip a valid index. Raise when one is unusable, or when the heap is not below 1 GB.
            // Otherwise plain CREATE INDEX. Above that heap the operator follows the manual procedure.
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '60s';");
            migrationBuilder.Sql(HotProbeIndexes.EnsureSql);
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '60s';");
            // Keep every index. The previous server still runs with them present.
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }
    }
}
