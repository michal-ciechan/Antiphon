using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class TeamHomeAfterMerge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChangeReaches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ShippedChangeId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: false),
                    Sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DeploymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    TestRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChangeReaches", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Deployments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Release = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Deployer = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StartedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    LogUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    IsRollback = table.Column<bool>(type: "boolean", nullable: false),
                    RollbackOfId = table.Column<Guid>(type: "uuid", nullable: true),
                    PromotionId = table.Column<Guid>(type: "uuid", nullable: true),
                    HealthWatchId = table.Column<Guid>(type: "uuid", nullable: true),
                    Log = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deployments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Environments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Key = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Deployer = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    GitHubEnvironment = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Command = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RollbackCommand = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Profile = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ChecksJson = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    SoakMinutes = table.Column<int>(type: "integer", nullable: false),
                    HealthJson = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    PromoteJson = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Rollback = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Production = table.Column<bool>(type: "boolean", nullable: false),
                    Order = table.Column<int>(type: "integer", nullable: false),
                    FlowName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Declared = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Environments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HealthWatches",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeploymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ExpectStatus = table.Column<int>(type: "integer", nullable: false),
                    ExpectText = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    Until = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Probes = table.Column<int>(type: "integer", nullable: false),
                    Failures = table.Column<int>(type: "integer", nullable: false),
                    FailuresInRow = table.Column<int>(type: "integer", nullable: false),
                    LastAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastStatus = table.Column<int>(type: "integer", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    EvidenceJson = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                    PreviousDeploymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    RollbackState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    RollbackBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RollbackDeploymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    RegressedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HealthWatches", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Promotions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromEnvironmentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Release = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ChecksJson = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    SoakUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    DeploymentId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Promotions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ShippedChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Author = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    MergeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MergedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ChangeFlowId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShippedChanges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TestRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    EnvironmentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Sha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Release = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PassedCount = table.Column<int>(type: "integer", nullable: false),
                    FailedCount = table.Column<int>(type: "integer", nullable: false),
                    SkippedCount = table.Column<int>(type: "integer", nullable: false),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Source = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TestRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeReaches_Repo_PrNumber",
                table: "ChangeReaches",
                columns: new[] { "Repo", "PrNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ChangeReaches_ShippedChangeId_EnvironmentId",
                table: "ChangeReaches",
                columns: new[] { "ShippedChangeId", "EnvironmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deployments_EnvironmentId_CreatedAt",
                table: "Deployments",
                columns: new[] { "EnvironmentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Deployments_EnvironmentId_ExternalId",
                table: "Deployments",
                columns: new[] { "EnvironmentId", "ExternalId" },
                unique: true,
                filter: "\"ExternalId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Deployments_Status_Deployer",
                table: "Deployments",
                columns: new[] { "Status", "Deployer" });

            migrationBuilder.CreateIndex(
                name: "IX_Environments_Host_Repo_Key",
                table: "Environments",
                columns: new[] { "Host", "Repo", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HealthWatches_DeploymentId",
                table: "HealthWatches",
                column: "DeploymentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HealthWatches_State_Until",
                table: "HealthWatches",
                columns: new[] { "State", "Until" });

            migrationBuilder.CreateIndex(
                name: "IX_Promotions_EnvironmentId_Sha",
                table: "Promotions",
                columns: new[] { "EnvironmentId", "Sha" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Promotions_State",
                table: "Promotions",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "IX_ShippedChanges_Host_Repo_PrNumber",
                table: "ShippedChanges",
                columns: new[] { "Host", "Repo", "PrNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShippedChanges_Repo_MergedAt",
                table: "ShippedChanges",
                columns: new[] { "Repo", "MergedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TestRuns_EnvironmentId_CreatedAt",
                table: "TestRuns",
                columns: new[] { "EnvironmentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TestRuns_Repo_Sha",
                table: "TestRuns",
                columns: new[] { "Repo", "Sha" });

            migrationBuilder.CreateIndex(
                name: "IX_TestRuns_Repo_Source_ExternalId",
                table: "TestRuns",
                columns: new[] { "Repo", "Source", "ExternalId" },
                unique: true,
                filter: "\"ExternalId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChangeReaches");

            migrationBuilder.DropTable(
                name: "Deployments");

            migrationBuilder.DropTable(
                name: "Environments");

            migrationBuilder.DropTable(
                name: "HealthWatches");

            migrationBuilder.DropTable(
                name: "Promotions");

            migrationBuilder.DropTable(
                name: "ShippedChanges");

            migrationBuilder.DropTable(
                name: "TestRuns");
        }
    }
}
