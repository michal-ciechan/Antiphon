using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class IndexHistoricalLandEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '60s';");
            migrationBuilder.Sql(HotProbeIndexes.EnsureHistoricalLandSql);
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // An operator may have built this index before the migration. Older servers can keep it.
        }
    }
}
