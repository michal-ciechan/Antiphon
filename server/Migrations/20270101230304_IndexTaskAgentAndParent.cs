using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class IndexTaskAgentAndParent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.Sql("SET LOCAL statement_timeout = '60s';");
            migrationBuilder.Sql(HotProbeIndexes.EnsureTaskOwnerSql);
            // The index on every assigned task answers what this one did, which held only tasks with an alias.
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_AgentTasks_AgentId";""");
            migrationBuilder.Sql("""
                SET LOCAL statement_timeout TO DEFAULT;
                SET LOCAL lock_timeout TO DEFAULT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // An operator may have built the new indexes before the migration. Older servers can keep them.
            migrationBuilder.Sql("""
                CREATE INDEX IF NOT EXISTS "IX_AgentTasks_AgentId" ON "AgentTasks" ("AgentId")
                WHERE "RequestedModelAlias" IS NOT NULL;
                """);
        }
    }
}
