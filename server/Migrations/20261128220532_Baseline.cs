using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Antiphon.Server.Migrations
{
    /// <inheritdoc />
    public partial class Baseline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AgentPinCleanupRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OriginalAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CanonicalHost = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CanonicalCwd = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    TargetRelativePath = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    TargetAbsolutePath = table.Column<string>(type: "character varying(1400)", maxLength: 1400, nullable: false),
                    PathSchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinCleanupRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskLoadWindows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    PhysicalHostKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RunnerBootId = table.Column<Guid>(type: "uuid", nullable: false),
                    WindowOrdinal = table.Column<int>(type: "integer", nullable: false),
                    StartEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DetailsJson = table.Column<string>(type: "text", nullable: false),
                    Complete = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskLoadWindows", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskParks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    BlockEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Workspace = table.Column<int>(type: "integer", nullable: false),
                    WorktreeId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorktreePath = table.Column<string>(type: "text", nullable: true),
                    RemoteWorktreePath = table.Column<string>(type: "text", nullable: true),
                    FullRef = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    BaselineSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RepositoryIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    EndpointFingerprint = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    VerifiedRemoteSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PublicationReceiptId = table.Column<Guid>(type: "uuid", nullable: true),
                    PublicationReceiptDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RunnerSeatReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportReference = table.Column<string>(type: "text", nullable: true),
                    ReportDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TranscriptSequence = table.Column<long>(type: "bigint", nullable: true),
                    BlockedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    HeldFromState = table.Column<int>(type: "integer", nullable: true),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReleasePendingAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ParkedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SyncState = table.Column<int>(type: "integer", nullable: false),
                    SyncSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SyncReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SyncAttempts = table.Column<int>(type: "integer", nullable: false),
                    SyncNextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceReadyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResumeInputEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResumeAttempt = table.Column<int>(type: "integer", nullable: true),
                    ResumeSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResumePendingAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LegacyDiscovery = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    WorkspaceSnapshotJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskParks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskSyncDebts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    SettlementEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    WorktreePath = table.Column<string>(type: "text", nullable: true),
                    RemoteWorktreePath = table.Column<string>(type: "text", nullable: true),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FullRef = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    BaselineSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DesktopBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EndpointFingerprint = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceReadyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmedSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WorkspaceSnapshotJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskSyncDebts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Alerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Severity = table.Column<int>(type: "integer", nullable: false),
                    Source = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Detail = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    DedupKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RoutedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SuppressedCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Alerts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BlockedTaskParkReclaimCursors",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    AfterTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlockedTaskParkReclaimCursors", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CapacityRecoveryProviderStates",
                columns: table => new
                {
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    NextAdmissionAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastActionKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    LastActionAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WaveRevision = table.Column<int>(type: "integer", nullable: false),
                    GrantedWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    GrantedActionKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    GrantedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    GrantVersion = table.Column<int>(type: "integer", nullable: false),
                    ExpectedWaitVersion = table.Column<int>(type: "integer", nullable: false),
                    ExpectedWaveRevision = table.Column<int>(type: "integer", nullable: false),
                    ExpectedOwnerId = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CapacityRecoveryProviderStates", x => x.Kind);
                });

            migrationBuilder.CreateTable(
                name: "CapacityRecoveryWaits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsumerKind = table.Column<int>(type: "integer", nullable: false),
                    ConsumerKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BlockedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    TaskAttempt = table.Column<int>(type: "integer", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedKind = table.Column<int>(type: "integer", nullable: false),
                    RequestedAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExecutionKind = table.Column<int>(type: "integer", nullable: false),
                    ActionOrdinal = table.Column<int>(type: "integer", nullable: false),
                    ActionKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AdmissionCount = table.Column<int>(type: "integer", nullable: false),
                    SelectedMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    LaunchSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LaunchReceipt = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    DispatchAttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfirmedPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    OutcomeReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    RefusalDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    AuthorizationSnapshot = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    CompatibilityResult = table.Column<int>(type: "integer", nullable: true),
                    CompatibilityVersion = table.Column<int>(type: "integer", nullable: false),
                    LatestClearObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ObservedClearCauses = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    NeedsRevalidationGrant = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CapacityRecoveryWaits", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CardCompletionAcceptances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ExpectedCardToken = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    PipelineDefinitionRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CurrentStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkflowUpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ImplementationTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryPath = table.Column<string>(type: "text", nullable: false),
                    SourceRef = table.Column<string>(type: "text", nullable: false),
                    ReviewedSourceSha = table.Column<string>(type: "text", nullable: false),
                    ReviewEvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    LandedSha = table.Column<string>(type: "text", nullable: true),
                    PolicyRevision = table.Column<string>(type: "text", nullable: false),
                    DecisionRevision = table.Column<string>(type: "text", nullable: false),
                    AcceptanceItemsJson = table.Column<string>(type: "text", nullable: false),
                    DeploymentItemsJson = table.Column<string>(type: "text", nullable: false),
                    EmptyObligationsDecisionJson = table.Column<string>(type: "text", nullable: true),
                    CompanionObligationJson = table.Column<string>(type: "text", nullable: false),
                    ReadyForRelease = table.Column<bool>(type: "boolean", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardCompletionAcceptances", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChannelInbounds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    NativeMessageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    EnvelopeJson = table.Column<string>(type: "text", nullable: true),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChatChannelId = table.Column<Guid>(type: "uuid", nullable: true),
                    QueueMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TransferredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WakeTimeoutIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AcceptanceSequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ContinuityHoldIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LivenessHoldIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SuspensionHoldIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    InputWithheldIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelInbounds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChannelIngressIncidents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ConversationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    OriginalMessageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Topic = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Partition = table.Column<int>(type: "integer", nullable: false),
                    Offset = table.Column<long>(type: "bigint", nullable: false),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DetectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Acknowledged = table.Column<bool>(type: "boolean", nullable: false),
                    AcknowledgementError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    AppHostHealth = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelIngressIncidents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ComplexityChains",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Complexity = table.Column<int>(type: "integer", nullable: false),
                    CandidatesJson = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Provenance = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    NotAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClearedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Role = table.Column<int>(type: "integer", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplexityChains", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DispatchConcurrencySettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ScopeKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    OverridesJson = table.Column<string>(type: "jsonb", nullable: false),
                    SeedJson = table.Column<string>(type: "jsonb", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    LastProvenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    LastCallerTaskId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DispatchConcurrencySettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExpectationEpisodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectiveId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SubjectKey = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    FirstObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Evidence = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    ConfigDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpectationEpisodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExpectationWatchStates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectiveId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ConfigDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    LastSuccessfulScanAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextNudgeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastObservationError = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    NoteOutboxCursorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NoteOutboxCursorId = table.Column<Guid>(type: "uuid", nullable: true),
                    NoteQueueCursorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NoteQueueCursorId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpectationWatchStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostBudgets",
                columns: table => new
                {
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MaxInFlight = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostBudgets", x => x.HostId);
                });

            migrationBuilder.CreateTable(
                name: "HostCleanupHolds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    StorageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CanonicalPath = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerGeneration = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UnresolvedTaskPrefix = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Creator = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DisposedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DispositionReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostCleanupHolds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostCleanupRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    StorageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RunnerStoreId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProcessBootId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ConfigDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlanDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReceiptDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LocalDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Daily = table.Column<bool>(type: "boolean", nullable: false),
                    Execute = table.Column<bool>(type: "boolean", nullable: false),
                    Complete = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlannedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SampledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SampleComplete = table.Column<bool>(type: "boolean", nullable: false),
                    NamespaceAllocatedBytes = table.Column<long>(type: "bigint", nullable: true),
                    DiskCapacityBytes = table.Column<long>(type: "bigint", nullable: true),
                    FreeBytesBefore = table.Column<long>(type: "bigint", nullable: true),
                    FreeBytesAfter = table.Column<long>(type: "bigint", nullable: true),
                    AttemptLimit = table.Column<int>(type: "integer", nullable: false),
                    ByteLimit = table.Column<long>(type: "bigint", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    ReservedBytes = table.Column<long>(type: "bigint", nullable: false),
                    ReclaimedBytes = table.Column<long>(type: "bigint", nullable: false),
                    EligibleWorktreeBytes = table.Column<long>(type: "bigint", nullable: false),
                    NextCursor = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    InvalidationPending = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostCleanupRuns", x => x.Id);
                    table.CheckConstraint("CK_HostCleanupRuns_Budget", "\"AttemptLimit\" > 0 AND \"ByteLimit\" > 0 AND \"Attempts\" >= 0 AND \"Attempts\" <= \"AttemptLimit\" AND \"ReservedBytes\" >= 0 AND \"ReservedBytes\" <= \"ByteLimit\" AND \"ReclaimedBytes\" >= 0 AND \"EligibleWorktreeBytes\" >= 0");
                });

            migrationBuilder.CreateTable(
                name: "HostLoadHourlyRollups",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PhysicalHostKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SourceEpoch = table.Column<Guid>(type: "uuid", nullable: false),
                    HourUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Metric = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    HistogramJson = table.Column<string>(type: "text", nullable: false),
                    StatisticsJson = table.Column<string>(type: "text", nullable: false),
                    CreatedTransactionId = table.Column<long>(type: "bigint", nullable: false, defaultValueSql: "pg_current_xact_id()::text::bigint")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadHourlyRollups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostLoadIngestCursors",
                columns: table => new
                {
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    Cursor = table.Column<string>(type: "text", nullable: true),
                    GapsJson = table.Column<string>(type: "text", nullable: false),
                    Complete = table.Column<bool>(type: "boolean", nullable: false),
                    CommittedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadIngestCursors", x => x.RunnerId);
                });

            migrationBuilder.CreateTable(
                name: "HostLoadObservedEvents",
                columns: table => new
                {
                    EventId = table.Column<Guid>(type: "uuid", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadObservedEvents", x => x.EventId);
                });

            migrationBuilder.CreateTable(
                name: "HostLoadRetentionStates",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Backlog = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadRetentionStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostLoadSampleIdentities",
                columns: table => new
                {
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    BootId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    PayloadHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IngestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadSampleIdentities", x => new { x.RunnerStoreId, x.BootId, x.Sequence });
                });

            migrationBuilder.CreateTable(
                name: "HostLoadSamples",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    BootId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PhysicalHostKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SourceEpoch = table.Column<Guid>(type: "uuid", nullable: true),
                    SampledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IngestedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DerivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    IsPrimary = table.Column<bool>(type: "boolean", nullable: false),
                    PayloadJson = table.Column<string>(type: "text", nullable: false),
                    CountersJson = table.Column<string>(type: "text", nullable: true),
                    CreatedTransactionId = table.Column<long>(type: "bigint", nullable: false, defaultValueSql: "pg_current_xact_id()::text::bigint")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadSamples", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostMaintenanceActivities",
                columns: table => new
                {
                    StorageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    HostId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    CustodyReconciled = table.Column<bool>(type: "boolean", nullable: false),
                    MaintenanceIntentId = table.Column<Guid>(type: "uuid", nullable: true),
                    MaintenanceKind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MaintenanceRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CleanupOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkerStoreId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    WorkerBootId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    WorkerPid = table.Column<int>(type: "integer", nullable: true),
                    WorkerStartToken = table.Column<long>(type: "bigint", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostMaintenanceActivities", x => x.StorageId);
                });

            migrationBuilder.CreateTable(
                name: "HostOccupancySamples",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SampledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InventoryState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    InventoryReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    InFlight = table.Column<int>(type: "integer", nullable: false),
                    DispatchedWorking = table.Column<int>(type: "integer", nullable: false),
                    Sessions = table.Column<int>(type: "integer", nullable: false),
                    PendingLaunch = table.Column<int>(type: "integer", nullable: false),
                    InFlightMirrors = table.Column<int>(type: "integer", nullable: false),
                    IdleSeats = table.Column<int>(type: "integer", nullable: false),
                    PooledWarmSeats = table.Column<int>(type: "integer", nullable: false),
                    OrphanSlots = table.Column<int>(type: "integer", nullable: false),
                    EffectiveLimit = table.Column<int>(type: "integer", nullable: true),
                    DeclaredCapacity = table.Column<int>(type: "integer", nullable: true),
                    OldestIdleSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostOccupancySamples", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LlmProviders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProviderType = table.Column<int>(type: "integer", nullable: false),
                    ApiKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BaseUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    DefaultModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LlmProviders", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ModelAvailabilityHolds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ModelAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    DisabledUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HitAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClearedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RawText = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SourceSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    ClearCause = table.Column<int>(type: "integer", nullable: true),
                    EvidenceRecoveryId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleaseConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReleasePendingAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ModelAvailabilityHolds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OrchestratorInstructionsStates",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Version = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    SnapshotJson = table.Column<string>(type: "text", nullable: false),
                    PreviousSnapshotJson = table.Column<string>(type: "text", nullable: true),
                    WrittenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WrittenPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    LastReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    LastWriteError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrchestratorInstructionsStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PipelineHandoffActions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    PredecessorTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    SettlementEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    NextStage = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkflowRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    PipelineDefinitionRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CurrentStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkflowUpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotificationId = table.Column<Guid>(type: "uuid", nullable: true),
                    QueueId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientGeneration = table.Column<string>(type: "text", nullable: true),
                    ReceiptSequence = table.Column<long>(type: "bigint", nullable: true),
                    WireDigest = table.Column<string>(type: "text", nullable: true),
                    SettledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EligibleAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ChildCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ChildDispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReasonCode = table.Column<string>(type: "text", nullable: true),
                    NextObservationAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RequestDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    ChildTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PipelineHandoffActions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewEvidenceCorrections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    ReviewTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    PredecessorOutcomeId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportDigest = table.Column<string>(type: "text", nullable: false),
                    SourceSha = table.Column<string>(type: "text", nullable: false),
                    SourceRef = table.Column<string>(type: "text", nullable: false),
                    RepositoryPath = table.Column<string>(type: "text", nullable: false),
                    SelectionPath = table.Column<string>(type: "text", nullable: false),
                    SelectionCommitSha = table.Column<string>(type: "text", nullable: false),
                    SelectionSection = table.Column<string>(type: "text", nullable: false),
                    SelectionDigest = table.Column<string>(type: "text", nullable: false),
                    RequiredRowsJson = table.Column<string>(type: "text", nullable: false),
                    CanonicalBundleDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ImportedEvidenceIdentity = table.Column<string>(type: "text", nullable: false),
                    ProducerIdentity = table.Column<string>(type: "text", nullable: false),
                    ValidationResultJson = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SuccessorOutcomeId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewEvidenceCorrections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewSubjects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Host = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Repo = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    PrNumber = table.Column<int>(type: "integer", nullable: true),
                    Title = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    AuthorLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    AuthorDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OpenedByLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    AuthorResolvedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BaseRef = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    HeadRef = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerTeams = table.Column<List<string>>(type: "text[]", nullable: false),
                    OwnerUsers = table.Column<List<string>>(type: "text[]", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewSubjects", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReviewWorkflowRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GraphJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewWorkflowRevisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RunnerRoutingSettings",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    GlobalRunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    LastProvenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LastCallerTaskId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunnerRoutingSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RunnerSeatReleases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Attempt = table.Column<int>(type: "integer", nullable: true),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SettlementEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    SettlementRevision = table.Column<Guid>(type: "uuid", nullable: true),
                    SettledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ActionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OutcomeCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ObservationToken = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BindingIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FileRevision = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TranscriptRevision = table.Column<long>(type: "bigint", nullable: true),
                    FirstStableObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunnerSeatReleases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SessionRunnerStates",
                columns: table => new
                {
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Draining = table.Column<bool>(type: "boolean", nullable: false),
                    DrainedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DrainReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RedirectTo = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RetireWhenIdle = table.Column<bool>(type: "boolean", nullable: false),
                    IdleObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RetiredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RetireReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedByTaskId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionRunnerStates", x => x.RunnerId);
                });

            migrationBuilder.CreateTable(
                name: "SpecialistAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    PhysicalAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CapabilityFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "character varying(800)", maxLength: 800, nullable: true),
                    Reading = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    PromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    ReportSequence = table.Column<long>(type: "bigint", nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SpecialistAttempts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SpecialistRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CheckNumber = table.Column<int>(type: "integer", nullable: false),
                    Purpose = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: true),
                    ConfigurationRevision = table.Column<Guid>(type: "uuid", nullable: true),
                    QualificationCandidateId = table.Column<Guid>(type: "uuid", nullable: true),
                    QualificationAuthorization = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Title = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Facts = table.Column<string>(type: "text", nullable: false),
                    WinnerAttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reading = table.Column<string>(type: "character varying(240)", maxLength: 240, nullable: true),
                    Reason = table.Column<string>(type: "character varying(800)", maxLength: 800, nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HealthAppliedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CallerMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    CallerPublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FactsSnapshotJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SpecialistRequests", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StageOutcomes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Stage = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    SubjectTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    StageTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                    TokensIn = table.Column<long>(type: "bigint", nullable: true),
                    TokensOut = table.Column<long>(type: "bigint", nullable: true),
                    DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                    ResolutionTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResolutionCostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Ref = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SupersedesId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReviewedRepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReviewedSourceRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ReviewedSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CommissionedRound = table.Column<int>(type: "integer", nullable: true),
                    OrdinaryScopeCompleted = table.Column<int>(type: "integer", nullable: true),
                    VerificationProfileVersion = table.Column<int>(type: "integer", nullable: true),
                    ReviewedSourceClean = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StageOutcomes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StandingSpecialistCandidateStates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentKind = table.Column<int>(type: "integer", nullable: false),
                    ModelLevel = table.Column<int>(type: "integer", nullable: false),
                    PhysicalAgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ModelAlias = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    DeclaredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UnprovisionedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastAdmissionRefusedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextEligibleAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProfileRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    QualificationEvidenceJson = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: true),
                    QualifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TransientFailures = table.Column<int>(type: "integer", nullable: false),
                    QualificationAuthorization = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimedQualificationAuthorization = table.Column<Guid>(type: "uuid", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CapabilityFingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    MaxInputUtf8Bytes = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StandingSpecialistCandidateStates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StandingSpecialistHealths",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ActiveCandidateId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActiveSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FirstFailureAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    StarvedSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UnavailableSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastValidCheckAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConsecutiveFailedRequests = table.Column<int>(type: "integer", nullable: false),
                    LastRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastAttemptTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(800)", maxLength: 800, nullable: true),
                    CandidateSummary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastRequestStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StandingSpecialistHealths", x => x.AgentId);
                });

            migrationBuilder.CreateTable(
                name: "StandingSpecialistRoutings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidatesJson = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StandingSpecialistRoutings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SubscriptionUsageSamples",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    SubscriptionKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PlanLabel = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    RemainingPercent = table.Column<double>(type: "double precision", nullable: true),
                    ResetsAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResetsAtRaw = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceCommand = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ParseStatus = table.Column<int>(type: "integer", nullable: false),
                    RawExcerpt = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SubscriptionUsageSamples", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TaskSupervisionNotices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    SourceEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    Purpose = table.Column<int>(type: "integer", nullable: false),
                    EpisodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ParentStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RecipientSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecipientStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RecipientFloor = table.Column<long>(type: "bigint", nullable: false),
                    Body = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    QueueMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmingPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    FailureFrontier = table.Column<long>(type: "bigint", nullable: false),
                    ReportFloor = table.Column<long>(type: "bigint", nullable: false),
                    ScanFrontier = table.Column<long>(type: "bigint", nullable: false),
                    ReportText = table.Column<string>(type: "character varying(16000)", maxLength: 16000, nullable: true),
                    ReportDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReportFromSequence = table.Column<long>(type: "bigint", nullable: true),
                    ReportThroughSequence = table.Column<long>(type: "bigint", nullable: true),
                    ReportForwardedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReportTranscriptStableSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextReportScanAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReportScanAttempts = table.Column<int>(type: "integer", nullable: true),
                    ReportWatchCloseReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ReportWatchClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskSupervisionNotices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TemplateGroups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    IsBuiltIn = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TemplateGroups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    IsAdmin = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceUseReservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<int>(type: "integer", nullable: false),
                    CanonicalPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetirementId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReleasedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Active = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceUseReservations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorktreeResidueCandidateCursors",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CandidateKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    LastEvaluatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NotBefore = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastOutcomeKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorktreeResidueCandidateCursors", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorktreeResidueRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Execute = table.Column<bool>(type: "boolean", nullable: false),
                    Preview = table.Column<bool>(type: "boolean", nullable: false),
                    ActionBudget = table.Column<int>(type: "integer", nullable: false),
                    ActionsAccepted = table.Column<int>(type: "integer", nullable: false),
                    Candidates = table.Column<int>(type: "integer", nullable: false),
                    Held = table.Column<int>(type: "integer", nullable: false),
                    Deferred = table.Column<int>(type: "integer", nullable: false),
                    Queued = table.Column<int>(type: "integer", nullable: false),
                    Refused = table.Column<int>(type: "integer", nullable: false),
                    Partial = table.Column<int>(type: "integer", nullable: false),
                    Removed = table.Column<int>(type: "integer", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: true),
                    Scope = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorktreeResidueRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "HostLoadTaskMetricBuckets",
                columns: table => new
                {
                    WindowId = table.Column<Guid>(type: "uuid", nullable: false),
                    HourUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Metric = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    HistogramJson = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostLoadTaskMetricBuckets", x => new { x.WindowId, x.HourUtc, x.Metric });
                    table.ForeignKey(
                        name: "FK_HostLoadTaskMetricBuckets_AgentTaskLoadWindows_WindowId",
                        column: x => x.WindowId,
                        principalTable: "AgentTaskLoadWindows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardCompletionReceipts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptanceRevision = table.Column<int>(type: "integer", nullable: false),
                    AcceptanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ImplementationTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewEvidenceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReviewedSourceSha = table.Column<string>(type: "text", nullable: false),
                    LandedSha = table.Column<string>(type: "text", nullable: false),
                    OriginalCardToken = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultCardToken = table.Column<Guid>(type: "uuid", nullable: false),
                    MoveRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardCompletionReceipts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardCompletionReceipts_CardCompletionAcceptances_Acceptance~",
                        column: x => x.AcceptanceId,
                        principalTable: "CardCompletionAcceptances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DispatchConcurrencyRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SettingsId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    PreviousRevision = table.Column<long>(type: "bigint", nullable: true),
                    SnapshotJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Provenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CallerTaskId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DispatchConcurrencyRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DispatchConcurrencyRevisions_DispatchConcurrencySettings_Se~",
                        column: x => x.SettingsId,
                        principalTable: "DispatchConcurrencySettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HostCleanupCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    CanonicalPath = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    StorageId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    FileId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OwnerGeneration = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Family = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Worktree = table.Column<bool>(type: "boolean", nullable: false),
                    Disposition = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContentClass = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExistingOwner = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OwnerRefusalCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Branch = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PushedSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TargetSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NewestWriteAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ScanComplete = table.Column<bool>(type: "boolean", nullable: false),
                    LogicalBytes = table.Column<long>(type: "bigint", nullable: true),
                    AllocatedBytes = table.Column<long>(type: "bigint", nullable: true),
                    ReservedBytes = table.Column<long>(type: "bigint", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReclaimedBytes = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostCleanupCandidates", x => x.Id);
                    table.CheckConstraint("CK_HostCleanupCandidates_WorktreeInventory", "\"ReclaimedBytes\" >= 0 AND (NOT \"Worktree\" OR (\"ReclaimedBytes\" = 0 AND \"ReservedBytes\" IS NULL AND (\"Outcome\" IS NULL OR \"Outcome\" = 'inventory_only')))");
                    table.ForeignKey(
                        name: "FK_HostCleanupCandidates_HostCleanupRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "HostCleanupRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CapacityRecoveryWaitHolds",
                columns: table => new
                {
                    WaitId = table.Column<Guid>(type: "uuid", nullable: false),
                    HoldId = table.Column<Guid>(type: "uuid", nullable: false),
                    ObservedRevision = table.Column<int>(type: "integer", nullable: false),
                    ReleaseAcknowledgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CapacityRecoveryWaitHolds", x => new { x.WaitId, x.HoldId });
                    table.ForeignKey(
                        name: "FK_CapacityRecoveryWaitHolds_CapacityRecoveryWaits_WaitId",
                        column: x => x.WaitId,
                        principalTable: "CapacityRecoveryWaits",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CapacityRecoveryWaitHolds_ModelAvailabilityHolds_HoldId",
                        column: x => x.HoldId,
                        principalTable: "ModelAvailabilityHolds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PipelineHandoffObservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    ReasonCode = table.Column<string>(type: "text", nullable: false),
                    Detail = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    ObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextObservationAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PipelineHandoffObservations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PipelineHandoffObservations_PipelineHandoffActions_ActionId",
                        column: x => x.ActionId,
                        principalTable: "PipelineHandoffActions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Stage = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    BotOnlyRounds = table.Column<int>(type: "integer", nullable: false),
                    NeedsHumanApproval = table.Column<bool>(type: "boolean", nullable: true),
                    WaitingOn = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    Categories = table.Column<List<string>>(type: "text[]", nullable: false),
                    BlastReach = table.Column<int>(type: "integer", nullable: true),
                    BlastExternalContract = table.Column<int>(type: "integer", nullable: true),
                    BlastData = table.Column<int>(type: "integer", nullable: true),
                    BlastRollbackAtRelease = table.Column<int>(type: "integer", nullable: true),
                    BlastReversalAfterMonths = table.Column<int>(type: "integer", nullable: true),
                    BlastExposure = table.Column<int>(type: "integer", nullable: true),
                    WorkflowName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    WorkflowRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkflowHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SteerPrompt = table.Column<string>(type: "text", nullable: true),
                    BaseTipSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewRuns_ReviewSubjects_SubjectId",
                        column: x => x.SubjectId,
                        principalTable: "ReviewSubjects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewRuns_ReviewWorkflowRevisions_WorkflowRevisionId",
                        column: x => x.WorkflowRevisionId,
                        principalTable: "ReviewWorkflowRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RunnerKindDefaults",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SettingsId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    AgentKind = table.Column<int>(type: "integer", nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunnerKindDefaults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunnerKindDefaults_RunnerRoutingSettings_SettingsId",
                        column: x => x.SettingsId,
                        principalTable: "RunnerRoutingSettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RunnerRoutingRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SettingsId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    PreviousRevision = table.Column<long>(type: "bigint", nullable: true),
                    SnapshotJson = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Provenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CallerTaskId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunnerRoutingRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunnerRoutingRevisions_RunnerRoutingSettings_SettingsId",
                        column: x => x.SettingsId,
                        principalTable: "RunnerRoutingSettings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    YamlDefinition = table.Column<string>(type: "text", nullable: false),
                    IsBuiltIn = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TemplateGroupId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowTemplates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkflowTemplates_TemplateGroups_TemplateGroupId",
                        column: x => x.TemplateGroupId,
                        principalTable: "TemplateGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "WorktreeResidueRunCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Lane = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetirementId = table.Column<Guid>(type: "uuid", nullable: true),
                    LandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    LandRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Branch = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    DirectoryRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    RegistrationRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    BranchRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    EvaluatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ActionKey = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    DoneRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndpointId = table.Column<Guid>(type: "uuid", nullable: true),
                    EndpointIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EndpointState = table.Column<int>(type: "integer", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Retryable = table.Column<bool>(type: "boolean", nullable: true),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RunnerStoreId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: true),
                    TaskAttempt = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorktreeResidueRunCandidates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorktreeResidueRunCandidates_WorktreeResidueRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "WorktreeResidueRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewContextPacks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    GroupKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PrefixHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    TokenEstimate = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewContextPacks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewContextPacks_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewFindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CheckId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CheckWhy = table.Column<string>(type: "text", nullable: true),
                    Severity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Flags = table.Column<List<string>>(type: "text[]", nullable: false),
                    BypassesRoundBar = table.Column<bool>(type: "boolean", nullable: false),
                    Confidence = table.Column<double>(type: "double precision", nullable: false),
                    FilePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    LineStart = table.Column<int>(type: "integer", nullable: true),
                    LineEnd = table.Column<int>(type: "integer", nullable: true),
                    Anchor = table.Column<string>(type: "text", nullable: false),
                    Title = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    Suggestion = table.Column<string>(type: "text", nullable: true),
                    Hunk = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RoundRaised = table.Column<int>(type: "integer", nullable: false),
                    Posted = table.Column<bool>(type: "boolean", nullable: false),
                    SyncState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ExternalThreadUrl = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ExternalCommentId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ExternalThreadId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewFindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewFindings_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewGates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NodeId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TeamKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AssigneeLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AssigneeDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Decision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DecidedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SteerPrompt = table.Column<string>(type: "text", nullable: true),
                    Reasons = table.Column<List<string>>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewGates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewGates_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewIterations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    Round = table.Column<int>(type: "integer", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    BaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HeadSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewIterations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewIterations_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewNodeExecutions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    NodeId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ItemKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Provider = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Transport = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    InputTokens = table.Column<long>(type: "bigint", nullable: false),
                    OutputTokens = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    CostBasis = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    InputsHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    OutputJson = table.Column<string>(type: "jsonb", nullable: true),
                    Warnings = table.Column<string[]>(type: "text[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewNodeExecutions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewNodeExecutions_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewPackLedgerEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Iteration = table.Column<int>(type: "integer", nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Source = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Score = table.Column<double>(type: "double precision", nullable: false),
                    Tokens = table.Column<int>(type: "integer", nullable: false),
                    Included = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewPackLedgerEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewPackLedgerEntries_ReviewRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ReviewRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ModelRoutings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StageName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ModelName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ProviderId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WorkflowTemplateId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ModelRoutings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ModelRoutings_LlmProviders_ProviderId",
                        column: x => x.ProviderId,
                        principalTable: "LlmProviders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ModelRoutings_WorkflowTemplates_WorkflowTemplateId",
                        column: x => x.WorkflowTemplateId,
                        principalTable: "WorkflowTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewFindingEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ActorLogin = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ActorDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ReasonCategory = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Scope = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Text = table.Column<string>(type: "text", nullable: true),
                    SyncState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewFindingEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewFindingEvents_ReviewFindings_FindingId",
                        column: x => x.FindingId,
                        principalTable: "ReviewFindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewGatePasses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GateId = table.Column<Guid>(type: "uuid", nullable: false),
                    Login = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewGatePasses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewGatePasses_ReviewGates_GateId",
                        column: x => x.GateId,
                        principalTable: "ReviewGates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentBundleAttachments",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    BundleKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentBundleAttachments", x => new { x.AgentId, x.BundleKey });
                });

            migrationBuilder.CreateTable(
                name: "AgentIncidents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Severity = table.Column<int>(type: "integer", nullable: false),
                    Message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    ExitCode = table.Column<int>(type: "integer", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HumanNotifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExitSignal = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentIncidents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentPinnedInstructions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Text = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    SourceNamespace = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceRef = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedBySessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedBySessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SupersedesPinId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinnedInstructions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentPinnedInstructionStates",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FirstUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinnedInstructionStates", x => x.AgentId);
                });

            migrationBuilder.CreateTable(
                name: "AgentPinOperations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResultPinId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResultRevokedPinId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResultRevision = table.Column<int>(type: "integer", nullable: false),
                    ResultHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedNewRow = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinOperations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentPinProjections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CanonicalHost = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CanonicalCwd = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    PathSchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    TargetRelativePath = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    TargetAbsolutePath = table.Column<string>(type: "character varying(1400)", maxLength: 1400, nullable: false),
                    LocationGeneration = table.Column<int>(type: "integer", nullable: false),
                    DesiredRevision = table.Column<int>(type: "integer", nullable: false),
                    ProjectedRevision = table.Column<int>(type: "integer", nullable: true),
                    LastWrittenByteHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MarkerVersion = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ImportStatus = table.Column<int>(type: "integer", nullable: false),
                    ImportMode = table.Column<int>(type: "integer", nullable: false),
                    ImportTarget = table.Column<string>(type: "character varying(1400)", maxLength: 1400, nullable: true),
                    ImportOwnedStart = table.Column<int>(type: "integer", nullable: true),
                    ImportOwnedLength = table.Column<int>(type: "integer", nullable: true),
                    IntendedBeforeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IntendedAfterHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HasConfiguredConsumer = table.Column<bool>(type: "boolean", nullable: false),
                    HasLiveSessionConsumer = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinProjections", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentPinReconciliations",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    DesiredRevision = table.Column<int>(type: "integer", nullable: false),
                    DesiredHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentPinReconciliations", x => x.AgentId);
                });

            migrationBuilder.CreateTable(
                name: "AgentReviewCheckpoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CommitSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentReviewCheckpoints", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Agents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Slug = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    WorkingDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Details = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    DefaultWorkflowTemplateId = table.Column<Guid>(type: "uuid", nullable: true),
                    AssignmentPolicy = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    PersistentSessionId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CurrentCardId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: true),
                    AlwaysOn = table.Column<bool>(type: "boolean", nullable: false),
                    RemoteControlEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    SystemPromptAppend = table.Column<string>(type: "text", nullable: true),
                    ModelLevel = table.Column<int>(type: "integer", nullable: false),
                    IsPoolDelegate = table.Column<bool>(type: "boolean", nullable: false),
                    PoolIdleSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PoolReservedForRootTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ModelId = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TuiProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReplyStyle = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    AutoCompactContextPercent = table.Column<int>(type: "integer", nullable: true),
                    AutoCompactEnabled = table.Column<bool>(type: "boolean", nullable: true),
                    AutoCompactIdleMinutes = table.Column<int>(type: "integer", nullable: true),
                    LaunchEnvJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    PoolProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionBackend = table.Column<int>(type: "integer", nullable: false),
                    PolicyRefreshMode = table.Column<int>(type: "integer", nullable: true),
                    HerdrTabLabel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    HerdrWorkspaceLabel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    StandingSpecialistOwnerId = table.Column<Guid>(type: "uuid", nullable: true),
                    StandingSpecialistRole = table.Column<int>(type: "integer", nullable: true),
                    PinClaudeImportMode = table.Column<int>(type: "integer", nullable: false),
                    HerdrLabelFollowSequence = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    HerdrLabelFollowSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    HerdrLabelFollowStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HerdrPlacementEditToken = table.Column<Guid>(type: "uuid", nullable: false, defaultValue: new Guid("00000000-0000-0000-0000-000000000000")),
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PoolKillRetries = table.Column<int>(type: "integer", nullable: true),
                    ProviderEndpointJson = table.Column<string>(type: "jsonb", nullable: true),
                    ProviderEndpointMode = table.Column<int>(type: "integer", nullable: false),
                    PoolProviderProjectionJson = table.Column<string>(type: "text", nullable: true),
                    PoolClaudeEffort = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Agents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Agents_WorkflowTemplates_DefaultWorkflowTemplateId",
                        column: x => x.DefaultWorkflowTemplateId,
                        principalTable: "WorkflowTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "AgentSupervisionStates",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Suspended = table.Column<bool>(type: "boolean", nullable: false),
                    ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false),
                    NextRestartAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastEscalationTier = table.Column<int>(type: "integer", nullable: false),
                    LastHealthyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LivenessLatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HerdrConsecutiveFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    HerdrFailureHeldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HerdrHealthySince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastHerdrFailureKind = table.Column<int>(type: "integer", nullable: true),
                    LastHerdrObservedSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastHerdrObservedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CapacityNextDueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CapacityRecoveryActionKey = table.Column<string>(type: "text", nullable: true),
                    CapacityWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    ContinuityEvidence = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ContinuityHeldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ContinuityReason = table.Column<int>(type: "integer", nullable: true),
                    ContinuitySessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastObservedRestartSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastObservedRestartStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RestartBackoffFailures = table.Column<int>(type: "integer", nullable: false),
                    ContinuityResumeFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ActiveCompactionRecoveryId = table.Column<Guid>(type: "uuid", nullable: true),
                    CompactionRestartReceiptEligible = table.Column<bool>(type: "boolean", nullable: false),
                    LastAutomaticCompactionRestartAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AutomaticFreshAlertedHoldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AutomaticFreshConsumed = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    AutomaticResumeFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LastAutomaticResumeSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastAutomaticResumeStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentSupervisionStates", x => x.AgentId);
                    table.ForeignKey(
                        name: "FK_AgentSupervisionStates_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ChatChannels",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    ReplyHandle = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    LastChannelMessageId = table.Column<string>(type: "text", nullable: true),
                    LastMessageAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastMessagePreview = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    LastAuthor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    MessageCount = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AlertMinSeverity = table.Column<int>(type: "integer", nullable: true),
                    DigestEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    DigestLastSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReplyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReplyPreview = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    OutboundAgentProfile = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatChannels", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChatChannels_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "CheckCompactionRecoveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PhysicalAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BoundaryIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BoundarySequence = table.Column<long>(type: "bigint", nullable: true),
                    ContinuationSequence = table.Column<long>(type: "bigint", nullable: true),
                    NativeContinuationIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    OwningCheckTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrdinaryPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    BoundaryTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BoundaryCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ContinuationTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ContinuationCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfiguredThresholdMinutes = table.Column<int>(type: "integer", nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EvidenceJson = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    StopRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    StopOutcomeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResumeSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ResumeAcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LaunchOutcome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UsefulCheckTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CallerReceiptNotificationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConfirmingPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    ObservationBindingIdentity = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ObservationTranscriptRevision = table.Column<long>(type: "bigint", nullable: true),
                    ObservationOutputRevision = table.Column<long>(type: "bigint", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckCompactionRecoveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CheckCompactionRecoveries_Agents_PhysicalAgentId",
                        column: x => x.PhysicalAgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FileReviewStates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Level = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FileReviewStates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FileReviewStates_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "FileSectionReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    SectionKey = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FileSectionReviews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FileSectionReviews_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "KeepSixOrchestrators",
                columns: table => new
                {
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Target = table.Column<int>(type: "integer", nullable: false),
                    Provenance = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EnabledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HoldReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    HoldUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastReminderEnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OutstandingMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastAcknowledgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KeepSixOrchestrators", x => x.AgentId);
                    table.ForeignKey(
                        name: "FK_KeepSixOrchestrators_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReviewThreads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Line = table.Column<int>(type: "integer", nullable: false),
                    Snippet = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewThreads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewThreads_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ChannelOutboundDeliveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ChannelId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    InboundAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PromptSequence = table.Column<long>(type: "bigint", nullable: false),
                    FirstTextSequence = table.Column<long>(type: "bigint", nullable: false),
                    LastTextSequence = table.Column<long>(type: "bigint", nullable: false),
                    SendKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProfileName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ConverterAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PromptRevision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PromptText = table.Column<string>(type: "text", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    MaxPending = table.Column<int>(type: "integer", nullable: false),
                    InputPath = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    InputSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OutputPath = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    OutputSha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ConversionTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<long>(type: "bigint", nullable: false),
                    LeaseOwner = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublicationAttempts = table.Column<int>(type: "integer", nullable: false),
                    FailureReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ConversionOutcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CaptureJson = table.Column<string>(type: "text", nullable: true),
                    FailureEpisode = table.Column<int>(type: "integer", nullable: false),
                    FailureReportedEpisode = table.Column<int>(type: "integer", nullable: false),
                    MetadataAppliedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PreparationAttempts = table.Column<int>(type: "integer", nullable: false),
                    PreparationDeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublicationAttemptBudgetBase = table.Column<int>(type: "integer", nullable: false),
                    ReservedThroughSequence = table.Column<long>(type: "bigint", nullable: true),
                    RootDeliveryId = table.Column<Guid>(type: "uuid", nullable: true),
                    TailClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelOutboundDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChannelOutboundDeliveries_ChannelOutboundDeliveries_RootDel~",
                        column: x => x.RootDeliveryId,
                        principalTable: "ChannelOutboundDeliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ChannelOutboundDeliveries_ChatChannels_ChannelId",
                        column: x => x.ChannelId,
                        principalTable: "ChatChannels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LegacyCheckNotePublications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedTaskAttempt = table.Column<int>(type: "integer", nullable: false),
                    CheckedTaskDispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CheckNumber = table.Column<int>(type: "integer", nullable: false),
                    RecoveryId = table.Column<Guid>(type: "uuid", nullable: false),
                    PhysicalAgentId = table.Column<Guid>(type: "uuid", nullable: false),
                    InterpreterSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    InterpreterAcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CapturedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FactsSnapshotJson = table.Column<string>(type: "text", nullable: false),
                    RenderContextJson = table.Column<string>(type: "text", nullable: false),
                    InterpretationTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    InterpretationDeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InterpretationSnapshotJson = table.Column<string>(type: "text", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    SourceEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    NotificationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProducedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Body = table.Column<string>(type: "text", nullable: true),
                    ContentDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    EventDetail = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    SuppressionReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    SuppressedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegacyCheckNotePublications", x => x.Id);
                    table.CheckConstraint("CK_LegacyCheckNotePublications_ProducedComplete", "\"State\" <> 1 OR (\"Body\" IS NOT NULL AND length(btrim(\"Body\")) > 0 AND \"ContentDigest\" IS NOT NULL AND \"ProducedAt\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_LegacyCheckNotePublications_CheckCompactionRecoveries_Recov~",
                        column: x => x.RecoveryId,
                        principalTable: "CheckCompactionRecoveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewComments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ThreadId = table.Column<Guid>(type: "uuid", nullable: false),
                    Author = table.Column<int>(type: "integer", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewComments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewComments_ReviewThreads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "ReviewThreads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorktreeId = table.Column<Guid>(type: "uuid", nullable: true),
                    DefinitionName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    AgentKind = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Cwd = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Cols = table.Column<int>(type: "integer", nullable: false),
                    Rows = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExitCode = table.Column<int>(type: "integer", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CompactionRecoveryWatermark = table.Column<long>(type: "bigint", nullable: true),
                    DelegationTokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EffectiveModelId = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TuiProfileRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ComposedBundleStamp = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SessionBackend = table.Column<int>(type: "integer", nullable: false),
                    TerminationSource = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LaunchBlock = table.Column<int>(type: "integer", nullable: true),
                    LaunchResumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    InstructionFileStamp = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PolicyNotifiedStamp = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    BootPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    BootReplyDueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HerdrSupervisionFailureKind = table.Column<int>(type: "integer", nullable: true),
                    GrokRulesExpectedByteCount = table.Column<int>(type: "integer", nullable: true),
                    GrokRulesExpectedSha256 = table.Column<string>(type: "text", nullable: true),
                    GrokRulesFailure = table.Column<string>(type: "text", nullable: true),
                    GrokRulesGeneration = table.Column<Guid>(type: "uuid", nullable: true),
                    GrokRulesLaunchTranscriptFloor = table.Column<long>(type: "bigint", nullable: true),
                    GrokRulesReadyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    GrokRulesReceiptJson = table.Column<string>(type: "text", nullable: true),
                    GrokRulesState = table.Column<int>(type: "integer", nullable: false),
                    CapacityLaunchReceipt = table.Column<string>(type: "text", nullable: true),
                    CapacityRecoveryActionKey = table.Column<string>(type: "text", nullable: true),
                    CapacityWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpecialistLaunchEvidenceJson = table.Column<string>(type: "text", nullable: true),
                    InteractiveLaunchCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RestartFailureKind = table.Column<int>(type: "integer", nullable: true),
                    StandingAgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PinLastNotifiedHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PinLastNotifiedLocationGeneration = table.Column<int>(type: "integer", nullable: true),
                    PinLastNotifiedRevision = table.Column<int>(type: "integer", nullable: true),
                    PinLaunchAbsolutePath = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    PinLaunchHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PinLaunchLocationGeneration = table.Column<int>(type: "integer", nullable: true),
                    PinLaunchRevision = table.Column<int>(type: "integer", nullable: true),
                    PinProjectionId = table.Column<Guid>(type: "uuid", nullable: true),
                    RunnerCwd = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RunnerStoreId = table.Column<Guid>(type: "uuid", nullable: true),
                    OrchestratorInstructionsVersion = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CodexTokenCountAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExitSignal = table.Column<int>(type: "integer", nullable: true),
                    ExitStopIntentJson = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentSessions", x => x.Id);
                    table.CheckConstraint("CK_AgentSessions_RunnerBinding_AllOrNone", "(\"RunnerId\" IS NULL AND \"RunnerStoreId\" IS NULL AND \"RunnerCwd\" IS NULL) OR (\"RunnerId\" IS NOT NULL AND \"RunnerStoreId\" IS NOT NULL AND \"RunnerCwd\" IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "ApiErrorRecoveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    StubSequence = table.Column<long>(type: "bigint", nullable: false),
                    StubUuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Classification = table.Column<int>(type: "integer", nullable: false),
                    ApiErrorClass = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    ApiErrorStatus = table.Column<int>(type: "integer", nullable: true),
                    DetectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedReason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    LastEnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AppliedHoldId = table.Column<Guid>(type: "uuid", nullable: true),
                    AppliedHoldRevision = table.Column<int>(type: "integer", nullable: true),
                    CapacityWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    EvidenceAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    EvidenceStatus = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    EvidenceTimestampSource = table.Column<int>(type: "integer", nullable: true),
                    ParseVersion = table.Column<int>(type: "integer", nullable: true),
                    ResetAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApiErrorRecoveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ApiErrorRecoveries_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RemoteControlModalEpisodes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FirstObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ChildPid = table.Column<int>(type: "integer", nullable: true),
                    BeforeOutputSequence = table.Column<long>(type: "bigint", nullable: true),
                    AfterOutputSequence = table.Column<long>(type: "bigint", nullable: true),
                    TranscriptCatchUpWatermark = table.Column<long>(type: "bigint", nullable: true),
                    TranscriptWorking = table.Column<bool>(type: "boolean", nullable: true),
                    RelatedMaintenanceQueueId = table.Column<Guid>(type: "uuid", nullable: true),
                    DismissalIntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DismissalSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DismissalVerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DismissalResult = table.Column<int>(type: "integer", nullable: true),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Resolution = table.Column<int>(type: "integer", nullable: true),
                    LastTransition = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    LastIncidentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ChannelBound = table.Column<bool>(type: "boolean", nullable: false),
                    ObservedEnqueueSequence = table.Column<long>(type: "bigint", nullable: true),
                    ObservedDrainSequence = table.Column<long>(type: "bigint", nullable: true),
                    ObservedPromptSequence = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RemoteControlModalEpisodes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RemoteControlModalEpisodes_AgentSessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SessionQueuedMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CanceledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    ConversationKey = table.Column<string>(type: "text", nullable: true),
                    DeliveryAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LastDeliveryBaselineSequence = table.Column<long>(type: "bigint", nullable: true),
                    LastDeliveryStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ChannelReplySettledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ContentDigest = table.Column<string>(type: "text", nullable: true),
                    NoteHeader = table.Column<string>(type: "text", nullable: true),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceScheduleId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeliveryVerdict = table.Column<int>(type: "integer", nullable: true),
                    DeliveryVerdictAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HoldUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RulesAcknowledgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RulesBoundarySequence = table.Column<long>(type: "bigint", nullable: true),
                    RulesChainId = table.Column<Guid>(type: "uuid", nullable: true),
                    RulesCoveredByMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    RulesDeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RulesFailure = table.Column<string>(type: "text", nullable: true),
                    RulesFollowOnCount = table.Column<int>(type: "integer", nullable: false),
                    RulesPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    RulesReceiptJson = table.Column<string>(type: "jsonb", nullable: true),
                    RulesRefreshKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    RulesTurnEndSequence = table.Column<long>(type: "bigint", nullable: true),
                    ExecutionDeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExecutionTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CapacityRecoveryActionKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    CapacityWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    CapacityWaitVersion = table.Column<int>(type: "integer", nullable: true),
                    SpecialistInputPolicyJson = table.Column<string>(type: "text", nullable: true),
                    SourceLandNotificationId = table.Column<Guid>(type: "uuid", nullable: true),
                    PinRefreshKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    PinRequestedHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PinRequestedLocationGeneration = table.Column<int>(type: "integer", nullable: true),
                    PinRequestedRevision = table.Column<int>(type: "integer", nullable: true),
                    DeferredFromRunAttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    MaintenanceAcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MaintenanceEvidence = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    MaintenanceKind = table.Column<int>(type: "integer", nullable: false),
                    MaintenanceResult = table.Column<int>(type: "integer", nullable: true),
                    MaintenanceResultAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MaintenanceSlotActive = table.Column<bool>(type: "boolean", nullable: false),
                    SubmissionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastDeliveryGeneration = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RemoteSpillBody = table.Column<string>(type: "text", nullable: true),
                    RemoteSpillRelativePath = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    SourceChannelInboundId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChannelOutboundDeliveryId = table.Column<Guid>(type: "uuid", nullable: true),
                    ChannelReplyDiscoveryClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReviewReplyConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReviewThreadId = table.Column<Guid>(type: "uuid", nullable: true),
                    RuntimeActionKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    DirectReplyConversationId = table.Column<string>(type: "text", nullable: true),
                    DirectReplyHandle = table.Column<string>(type: "text", nullable: true),
                    DirectReplyPendingThroughSequence = table.Column<long>(type: "bigint", nullable: true),
                    DirectReplyPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    DirectReplyProvider = table.Column<string>(type: "text", nullable: true),
                    DirectReplyTailClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DirectReplyThroughSequence = table.Column<long>(type: "bigint", nullable: true),
                    FirstWithheldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastWithheldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastWithholdReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    WithholdCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SourceTaskSupervisionNoticeId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionQueuedMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SessionQueuedMessages_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SessionQueuedMessages_ChannelOutboundDeliveries_ChannelOutb~",
                        column: x => x.ChannelOutboundDeliveryId,
                        principalTable: "ChannelOutboundDeliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SessionTranscriptSummaries",
                columns: table => new
                {
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    Valid = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    NextBackfillAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Count = table.Column<long>(type: "bigint", nullable: false),
                    NewestEffectiveTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSequence = table.Column<long>(type: "bigint", nullable: false),
                    LastEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    LastTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndSequence = table.Column<long>(type: "bigint", nullable: true),
                    EndTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HasActivity = table.Column<bool>(type: "boolean", nullable: false),
                    HasNullTimestampActivity = table.Column<bool>(type: "boolean", nullable: false),
                    ActivityTimestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastTurnEndSequence = table.Column<long>(type: "bigint", nullable: true),
                    LastTurnTitleSequence = table.Column<long>(type: "bigint", nullable: true),
                    LastUserPromptSequence = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionTranscriptSummaries", x => x.AgentSessionId);
                    table.ForeignKey(
                        name: "FK_SessionTranscriptSummaries_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TranscriptEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Uuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ParentUuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Timestamp = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Role = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    Text = table.Column<string>(type: "text", nullable: true),
                    ToolName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ToolInput = table.Column<string>(type: "text", nullable: true),
                    ToolUseId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ToolIsError = table.Column<bool>(type: "boolean", nullable: true),
                    StopReason = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ApiCallId = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    InputTokens = table.Column<int>(type: "integer", nullable: true),
                    OutputTokens = table.Column<int>(type: "integer", nullable: true),
                    CacheReadTokens = table.Column<int>(type: "integer", nullable: true),
                    CacheCreationTokens = table.Column<int>(type: "integer", nullable: true),
                    ApiErrorClass = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    ApiErrorStatus = table.Column<int>(type: "integer", nullable: true),
                    IsApiError = table.Column<bool>(type: "boolean", nullable: true),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ModelCalls = table.Column<int>(type: "integer", nullable: true),
                    ApiErrorTimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TranscriptEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TranscriptEntries_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SessionRuntimeActions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    TranscriptEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    AcceptedGeneration = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Sequence = table.Column<long>(type: "bigint", nullable: false),
                    ProducerSequence = table.Column<long>(type: "bigint", nullable: false),
                    TriggerKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    TurnBoundary = table.Column<bool>(type: "boolean", nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    FailureReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UiProjectionVersion = table.Column<int>(type: "integer", nullable: false),
                    UiProjectionDelta = table.Column<byte[]>(type: "bytea", nullable: false),
                    LateConfirmedChannelMessageIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    ManualCompactBoundary = table.Column<bool>(type: "boolean", nullable: false),
                    AcceptedTaskAttempt = table.Column<int>(type: "integer", nullable: true),
                    AcceptedTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConversationKey = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionRuntimeActions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SessionRuntimeActions_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SessionRuntimeActions_TranscriptEntries_TranscriptEntryId",
                        column: x => x.TranscriptEntryId,
                        principalTable: "TranscriptEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskDecisionQuestions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    CanonicalPayloadJson = table.Column<string>(type: "text", nullable: false),
                    PayloadHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PolicyVersion = table.Column<int>(type: "integer", nullable: true),
                    PolicyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    GrantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Disposition = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Answer = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskDecisionQuestions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTaskDecisionQuestions_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskDispatchWarningIntents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DispatchEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    WarningKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NotificationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReplyTo = table.Column<int>(type: "integer", nullable: false),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Detail = table.Column<string>(type: "text", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    ContentDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InitialState = table.Column<int>(type: "integer", nullable: false),
                    MaterializedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MaterializationAttempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastErrorCode = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    LastErrorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskDispatchWarningIntents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    ModelLevel = table.Column<int>(type: "integer", nullable: true),
                    Detail = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LandingCleanup = table.Column<int>(type: "integer", nullable: true),
                    LandingMode = table.Column<int>(type: "integer", nullable: true),
                    LandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    LandingPublication = table.Column<int>(type: "integer", nullable: true),
                    IsLandTerminal = table.Column<bool>(type: "boolean", nullable: false),
                    LandRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    InputBody = table.Column<string>(type: "text", nullable: true),
                    LoadAttempt = table.Column<int>(type: "integer", nullable: true),
                    LoadDispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LoadQueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LoadRunnerId = table.Column<string>(type: "text", nullable: true),
                    LoadSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    LoadStatus = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskLandings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    Publication = table.Column<int>(type: "integer", nullable: false),
                    Cleanup = table.Column<int>(type: "integer", nullable: false),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    RepositoryPath = table.Column<string>(type: "text", nullable: false),
                    CommonDirectory = table.Column<string>(type: "text", nullable: false),
                    WorktreePath = table.Column<string>(type: "text", nullable: false),
                    GitDirectory = table.Column<string>(type: "text", nullable: true),
                    SourceFullRef = table.Column<string>(type: "text", nullable: false),
                    OriginalSourceSha = table.Column<string>(type: "text", nullable: false),
                    RebasedSourceSha = table.Column<string>(type: "text", nullable: true),
                    VerifiedSourceSha = table.Column<string>(type: "text", nullable: true),
                    VerificationCommand = table.Column<string>(type: "text", nullable: true),
                    VerificationFilter = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    VerificationPassed = table.Column<bool>(type: "boolean", nullable: false),
                    VerificationSkipReason = table.Column<string>(type: "text", nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TargetFullRef = table.Column<string>(type: "text", nullable: false),
                    TargetBeforeSha = table.Column<string>(type: "text", nullable: false),
                    LocalTargetAfterSha = table.Column<string>(type: "text", nullable: true),
                    RemoteName = table.Column<string>(type: "text", nullable: false),
                    DestinationFullRef = table.Column<string>(type: "text", nullable: false),
                    RemoteFingerprint = table.Column<string>(type: "text", nullable: false),
                    RemoteBeforeSha = table.Column<string>(type: "text", nullable: true),
                    ObservedRemoteTargetSha = table.Column<string>(type: "text", nullable: true),
                    RemoteConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmationMethod = table.Column<string>(type: "text", nullable: true),
                    PushStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PushExitCode = table.Column<int>(type: "integer", nullable: true),
                    RecoveryRefPrefix = table.Column<string>(type: "text", nullable: false),
                    SourcePinned = table.Column<bool>(type: "boolean", nullable: false),
                    TargetPinned = table.Column<bool>(type: "boolean", nullable: false),
                    PreparedPinned = table.Column<bool>(type: "boolean", nullable: false),
                    CleanupStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpectedDeletionSha = table.Column<string>(type: "text", nullable: true),
                    DirectoryRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    RegistrationRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    BranchRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    ChildProcessId = table.Column<int>(type: "integer", nullable: true),
                    ChildProcessStartTicks = table.Column<long>(type: "bigint", nullable: true),
                    ChildOperation = table.Column<string>(type: "text", nullable: true),
                    CleanupCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PreparedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RebaseStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TargetCheckoutPath = table.Column<string>(type: "text", nullable: true),
                    TargetCheckoutRecorded = table.Column<bool>(type: "boolean", nullable: false),
                    VerificationStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ApprovalKind = table.Column<int>(type: "integer", nullable: false),
                    ApprovalLandRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApprovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PreparationInputSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PreviousPreparationOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewEvidenceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReviewedSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceRemoteFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceRemoteObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceRemoteRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    SourceRemoteSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CanonicalAdvanceReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    CanonicalAdvanceStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CanonicalAdvancedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LandWorkspaceReadyAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LandWorktreePath = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    LocalTargetBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SourceLocalSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryLocalBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryMode = table.Column<int>(type: "integer", nullable: false),
                    RecoveryOwnerRemoteAfterSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryOwnerRemoteBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryOwnerStatus = table.Column<int>(type: "integer", nullable: true),
                    RecoveryRelationship = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    RecoverySourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    RecoverySourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveryStartBaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SupersedesRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveryPatchesContained = table.Column<bool>(type: "boolean", nullable: true),
                    RecoveryUncontainedPatches = table.Column<string>(type: "text", nullable: true),
                    BranchDeletionAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BranchDeletionDetail = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    BranchDeletionReason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    BranchDeletionState = table.Column<int>(type: "integer", nullable: false),
                    RunnerRefsDeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceDesktopWorkspaceKind = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SourceTaskRefWorkspaceBindingId = table.Column<Guid>(type: "uuid", nullable: true),
                    DesktopCleanupDisposition = table.Column<int>(type: "integer", nullable: false),
                    VerificationFailingProjects = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    VerificationFailureOutput = table.Column<string>(type: "text", nullable: true),
                    VerificationFailureStep = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskLandings", x => x.Id);
                    table.CheckConstraint("CK_AgentTaskLandings_OidShape", "(\"OriginalSourceSha\" = '' OR ((length(\"OriginalSourceSha\") = 40 OR length(\"OriginalSourceSha\") = 64) AND \"OriginalSourceSha\" ~ '^[0-9a-f]+$')) AND (\"ReviewedSourceSha\" IS NULL OR ((length(\"ReviewedSourceSha\") = 40 OR length(\"ReviewedSourceSha\") = 64) AND \"ReviewedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"PreparationInputSha\" IS NULL OR ((length(\"PreparationInputSha\") = 40 OR length(\"PreparationInputSha\") = 64) AND \"PreparationInputSha\" ~ '^[0-9a-f]+$')) AND (\"SourceRemoteSha\" IS NULL OR ((length(\"SourceRemoteSha\") = 40 OR length(\"SourceRemoteSha\") = 64) AND \"SourceRemoteSha\" ~ '^[0-9a-f]+$'))");
                    table.CheckConstraint("CK_AgentTaskLandings_V2Approval", "\"SchemaVersion\" <> 2 OR (\"ApprovalLandRequestId\" IS NOT NULL AND \"ReviewedSourceSha\" IS NOT NULL)");
                    table.CheckConstraint("CK_AgentTaskLandings_V2ApprovalEquality", "\"SchemaVersion\" <> 2 OR \"ReviewedSourceSha\" = \"OriginalSourceSha\"");
                });

            migrationBuilder.CreateTable(
                name: "CardCompletionShadowEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProposedClose = table.Column<bool>(type: "boolean", nullable: false),
                    ExpectedClose = table.Column<bool>(type: "boolean", nullable: true),
                    Adjudicator = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AdjudicatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Actor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardCompletionShadowEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardCompletionShadowEvents_AgentTaskLandings_OperationId",
                        column: x => x.OperationId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardCompletionShadowEvents_CardCompletionAcceptances_Accept~",
                        column: x => x.AcceptanceId,
                        principalTable: "CardCompletionAcceptances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskLandNotifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    LandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceEventId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ReplyTo = table.Column<int>(type: "integer", nullable: false),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Body = table.Column<string>(type: "text", nullable: false),
                    ContentDigest = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EnqueueAttempts = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    LastErrorCode = table.Column<string>(type: "text", nullable: true),
                    LastErrorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    QueueMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    EnqueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfirmingPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    ErrorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WarningAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IsLegacy = table.Column<bool>(type: "boolean", nullable: false),
                    CompletionDeliveryJson = table.Column<string>(type: "text", nullable: true),
                    CompletionSnapshotJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskLandNotifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTaskLandNotifications_AgentTaskEvents_SourceEventId",
                        column: x => x.SourceEventId,
                        principalTable: "AgentTaskEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AgentTaskLandRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    VerifyFilter = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    ReplyTo = table.Column<int>(type: "integer", nullable: false),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    IsPending = table.Column<bool>(type: "boolean", nullable: false),
                    LandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    TerminalEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastEvaluatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastProgressAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HighestProgress = table.Column<int>(type: "integer", nullable: false),
                    HoldReasonCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    HoldDetail = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    HoldingTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    HoldingTaskStatus = table.Column<int>(type: "integer", nullable: true),
                    HeldSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HoldEpisode = table.Column<int>(type: "integer", nullable: false),
                    WarningAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReconciliationError = table.Column<string>(type: "text", nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    ApprovalKind = table.Column<int>(type: "integer", nullable: false),
                    ApprovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CandidateSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExpectedSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LocalBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RemoteSourceFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RemoteSourceRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    RemoteSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RepositoryPathSnapshot = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ResolvedSourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReviewEvidenceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    SourceAdvanceChildOperation = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceAdvanceChildProcessId = table.Column<int>(type: "integer", nullable: true),
                    SourceAdvanceChildStartTicks = table.Column<long>(type: "bigint", nullable: true),
                    SourceCommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SourceFullRefSnapshot = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    SourceGitDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SourceObservationRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    SourceObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SourceRefusalReason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceRelationship = table.Column<int>(type: "integer", nullable: false),
                    SourceResolutionState = table.Column<int>(type: "integer", nullable: false),
                    SourceWorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    TargetFullRefSnapshot = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    WorktreePathSnapshot = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FailureDiagnosticId = table.Column<Guid>(type: "uuid", nullable: true),
                    FailureExceptionType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceDiagnosticCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    SourceDiagnosticCommand = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    SourceDiagnosticExceptionType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    SourceDiagnosticExitCode = table.Column<int>(type: "integer", nullable: true),
                    TerminalFailureCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CleanupOnly = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Origin = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RequiredLandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    SweepRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    HoldNotificationOwnerKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RecoveryAdoptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RecoveryLocalBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryMode = table.Column<int>(type: "integer", nullable: false),
                    RecoveryOwnerRemoteAfterSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryOwnerRemoteBeforeSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoveryOwnerStatus = table.Column<int>(type: "integer", nullable: true),
                    RecoveryRelationship = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    RecoverySourceFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RecoverySourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    RecoverySourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveryStartBaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SupersedesRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveryPatchesContained = table.Column<bool>(type: "boolean", nullable: true),
                    RecoveryUncontainedPatches = table.Column<string>(type: "text", nullable: true),
                    LastWriterAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastWriterOperation = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    LastWriterToken = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveryWitnessRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceDesktopWorkspaceKindSnapshot = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    SourceTaskRefWorkspaceBindingIdSnapshot = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTaskLandRequests", x => x.Id);
                    table.CheckConstraint("CK_AgentTaskLandRequests_OidShape", "(\"ExpectedSourceSha\" IS NULL OR ((length(\"ExpectedSourceSha\") = 40 OR length(\"ExpectedSourceSha\") = 64) AND \"ExpectedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"ResolvedSourceSha\" IS NULL OR ((length(\"ResolvedSourceSha\") = 40 OR length(\"ResolvedSourceSha\") = 64) AND \"ResolvedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"LocalBeforeSha\" IS NULL OR ((length(\"LocalBeforeSha\") = 40 OR length(\"LocalBeforeSha\") = 64) AND \"LocalBeforeSha\" ~ '^[0-9a-f]+$')) AND (\"RemoteSourceSha\" IS NULL OR ((length(\"RemoteSourceSha\") = 40 OR length(\"RemoteSourceSha\") = 64) AND \"RemoteSourceSha\" ~ '^[0-9a-f]+$')) AND (\"CandidateSourceSha\" IS NULL OR ((length(\"CandidateSourceSha\") = 40 OR length(\"CandidateSourceSha\") = 64) AND \"CandidateSourceSha\" ~ '^[0-9a-f]+$'))");
                    table.CheckConstraint("CK_AgentTaskLandRequests_V2Approval", "\"SchemaVersion\" <> 2 OR (\"ExpectedSourceSha\" IS NOT NULL AND (length(\"ExpectedSourceSha\") = 40 OR length(\"ExpectedSourceSha\") = 64) AND \"ExpectedSourceSha\" ~ '^[0-9a-f]+$')");
                });

            migrationBuilder.CreateTable(
                name: "AgentTasks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RootTaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    ParentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Depth = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Goal = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false),
                    ModelLevel = table.Column<int>(type: "integer", nullable: false),
                    EscalatedFrom = table.Column<int>(type: "integer", nullable: true),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: false),
                    Workspace = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    WorkingDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    RepoPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    WorktreeId = table.Column<Guid>(type: "uuid", nullable: true),
                    MergeTargetRef = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Scope = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Ephemeral = table.Column<bool>(type: "boolean", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ReplyTo = table.Column<int>(type: "integer", nullable: false),
                    Result = table.Column<string>(type: "text", nullable: true),
                    ResultFilePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TokensIn = table.Column<long>(type: "bigint", nullable: false),
                    TokensOut = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    AgentName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    WorktreeBranch = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DenyDirectEdits = table.Column<bool>(type: "boolean", nullable: true),
                    CacheCreationTokens = table.Column<long>(type: "bigint", nullable: false),
                    CacheReadTokens = table.Column<long>(type: "bigint", nullable: false),
                    CostPricingVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CheckCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ExpectedDurationMinutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    NextCheckAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AgentKind = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    RecoveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastPolledResultAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastPolledResultHash = table.Column<string>(type: "text", nullable: true),
                    LaunchEnvOverrideJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    DeliverablePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DeliverableRef = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    ObservedScope = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportEvidence = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ReportNudgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WorktreeBaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    InheritedLaunchEnvJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    FailureCode = table.Column<int>(type: "integer", nullable: true),
                    ReportNudgeMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportNudgedSequence = table.Column<long>(type: "bigint", nullable: true),
                    BootWedgeRelaunchCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Complexity = table.Column<int>(type: "integer", nullable: true),
                    FollowUpOfTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Stage = table.Column<int>(type: "integer", nullable: true),
                    LandAttempt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LandRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LandStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LandVerifyFilter = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    DeliverableBundleDir = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DeliverableDeliveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DeliverableFileCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    DeliverablePdfPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DeliverableRenderError = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    StandingAuthority = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    AutoContinueOnWait = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    AutoContinuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RepliedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RepliedAtSequence = table.Column<long>(type: "bigint", nullable: true),
                    NextHandoff = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    NextStage = table.Column<int>(type: "integer", nullable: true),
                    DistilledResult = table.Column<string>(type: "text", nullable: true),
                    RoutingPinId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExplicitAgentKind = table.Column<int>(type: "integer", nullable: true),
                    ExplicitModelLevel = table.Column<int>(type: "integer", nullable: true),
                    ExecutionDeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CapacityWaitId = table.Column<Guid>(type: "uuid", nullable: true),
                    CapacityWaitReason = table.Column<string>(type: "text", nullable: true),
                    CapacityWaitRetained = table.Column<bool>(type: "boolean", nullable: false),
                    ActiveLandingId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpecialistEffectiveModelId = table.Column<string>(type: "text", nullable: true),
                    SpecialistModelAlias = table.Column<string>(type: "text", nullable: true),
                    SpecialistModelId = table.Column<string>(type: "text", nullable: true),
                    SpecialistProfileRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpecialistSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpecialistSessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SpecialistInputPolicyJson = table.Column<string>(type: "text", nullable: true),
                    CurrentLandRequestId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceLandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceLandingSha = table.Column<string>(type: "text", nullable: true),
                    VerificationBranchRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    VerificationCleanupResidue = table.Column<string>(type: "text", nullable: true),
                    VerificationCleanupSealJson = table.Column<string>(type: "text", nullable: true),
                    VerificationCleanupStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    VerificationCreationJson = table.Column<string>(type: "text", nullable: true),
                    VerificationCustodyContractVersion = table.Column<int>(type: "integer", nullable: true),
                    VerificationDirectoryRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    VerificationExecutionRevision = table.Column<long>(type: "bigint", nullable: false),
                    VerificationRegistrationRemoved = table.Column<bool>(type: "boolean", nullable: false),
                    CompletionNoteDigest = table.Column<string>(type: "text", nullable: true),
                    CompletionNoteQueuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletionProgressEvidenceJson = table.Column<string>(type: "text", nullable: true),
                    ProgressBaselineJson = table.Column<string>(type: "text", nullable: true),
                    RepairSourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    InternalDecisionAuditBaselineJson = table.Column<string>(type: "text", nullable: true),
                    InternalDecisionPolicyHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    InternalDecisionPolicyJson = table.Column<string>(type: "text", nullable: true),
                    WorktreeBaseRef = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    WorktreeBaseRequestedRef = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    WorktreeBaseSource = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    WorktreeBaseTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CommitBaselineSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CommitOnSettle = table.Column<string>(type: "text", nullable: true),
                    CommitUpstreamBaselineJson = table.Column<string>(type: "text", nullable: true),
                    RequiresFinalVerificationReview = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    VerificationAdmissionJson = table.Column<string>(type: "text", nullable: true),
                    VerificationBaselineOutcomeId = table.Column<Guid>(type: "uuid", nullable: true),
                    VerificationProfileVersion = table.Column<int>(type: "integer", nullable: true),
                    VerificationRound = table.Column<int>(type: "integer", nullable: true),
                    VerificationSubjectTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    RemoteWorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RemoteWorktreeResidue = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    RunnerId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DispatchNotBeforeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RemotePrepFailures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ObservedPlatform = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PlacementReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    RequiredPlatform = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RequirementSource = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RunnerDefaultsRevision = table.Column<long>(type: "bigint", nullable: true),
                    RunnerSelectionSource = table.Column<int>(type: "integer", nullable: true),
                    CardWorkflowStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedWorktreeBaseMode = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RequestedWorktreeBaseTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorktreeBaseBranch = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    WorktreeBasePreviewJson = table.Column<string>(type: "text", nullable: true),
                    OutboundDeliveryId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorkspaceSource = table.Column<string>(type: "text", nullable: true),
                    ReleasedSeatAnswer = table.Column<string>(type: "text", nullable: true),
                    ReleasedSeatAnswerAcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReleasedSeatAnswerId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedSeatAnswerReleaseId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedSeatAnswerRoundId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReleasedSeatAnswerTargetAttempt = table.Column<int>(type: "integer", nullable: true),
                    CeilingAcknowledgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CeilingHeldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CeilingHoldAttempt = table.Column<int>(type: "integer", nullable: true),
                    CeilingHoldDispatchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CeilingHoldEpisodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    CeilingHoldSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CeilingHoldSessionStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CeilingOperatorExtended = table.Column<bool>(type: "boolean", nullable: false),
                    NextCeilingMinutes = table.Column<double>(type: "double precision", nullable: true),
                    RequestedCeilingMinutes = table.Column<int>(type: "integer", nullable: true),
                    RequestedCeilingReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ResolvedCeilingMinutes = table.Column<int>(type: "integer", nullable: true),
                    ResolvedCeilingSource = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    RemoteWorkspaceSlotGeneration = table.Column<int>(type: "integer", nullable: true),
                    RemoteWorkspaceSlotId = table.Column<string>(type: "text", nullable: true),
                    RemoteWorkspaceSlotReleasedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WorkspaceColdReset = table.Column<bool>(type: "boolean", nullable: false),
                    DesktopWorkspaceKind = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    TaskRefWorkspaceBindingId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestedModelAlias = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    ReceivedReportCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReceivedReportPromptSequence = table.Column<long>(type: "bigint", nullable: true),
                    ReceivedReportSessionId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTasks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTasks_AgentTaskLandings_ActiveLandingId",
                        column: x => x.ActiveLandingId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AgentTasks_AgentTaskLandings_SourceLandingOperationId",
                        column: x => x.SourceLandingOperationId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AgentTasks_AgentTasks_ParentTaskId",
                        column: x => x.ParentTaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AgentTasks_ChannelOutboundDeliveries_OutboundDeliveryId",
                        column: x => x.OutboundDeliveryId,
                        principalTable: "ChannelOutboundDeliveries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OutputDistillations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    DistillTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    QueuedMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    BundleStamp = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    RawChars = table.Column<int>(type: "integer", nullable: false),
                    DistilledChars = table.Column<int>(type: "integer", nullable: false),
                    WaitMs = table.Column<int>(type: "integer", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    MissingAnchors = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Feedback = table.Column<int>(type: "integer", nullable: false),
                    FeedbackNote = table.Column<string>(type: "text", nullable: true),
                    FeedbackBy = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    FeedbackAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FullReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AvailabilityAlias = table.Column<string>(type: "text", nullable: true),
                    AvailabilityKind = table.Column<int>(type: "integer", nullable: true),
                    AvailabilityObservedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CleanupMs = table.Column<int>(type: "integer", nullable: true),
                    DeadlineAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DequeuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiryPhase = table.Column<string>(type: "text", nullable: true),
                    QueueWaitMs = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RunCreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SpecialistWaitMs = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutputDistillations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OutputDistillations_AgentTasks_DistillTaskId",
                        column: x => x.DistillTaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_OutputDistillations_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TaskRefWorkspaceBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    IdentityPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Branch = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    FullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SelectedBaseSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SelectedBaseRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SelectedBaseSource = table.Column<int>(type: "integer", nullable: false),
                    SelectedBaseTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    PreparationState = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRefWorkspaceBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskRefWorkspaceBindings_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TaskWorktreeMirrorBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    PreparationId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RunnerStoreId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BindingId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryIdentity = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    GitDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    CreationBaselineSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskWorktreeMirrorBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskWorktreeMirrorBindings_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskWorktreeRetirements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskAttempt = table.Column<int>(type: "integer", nullable: false),
                    TerminalStatus = table.Column<int>(type: "integer", nullable: false),
                    TaskCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReportDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    MissingReportReviewed = table.Column<bool>(type: "boolean", nullable: false),
                    ReleasedTaskRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    CallerSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CallerTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CallerIdentity = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ReleaseReason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ReleasedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    HandoffDispositionJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "[]"),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    GitDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TargetFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    RemoteName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    DestinationFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    RemoteFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ObservedTargetSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ResultPreservationPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    DeliverablePreservationPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ClaimedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ClaimAttemptId = table.Column<Guid>(type: "uuid", nullable: true),
                    CommandStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CommandIntentId = table.Column<Guid>(type: "uuid", nullable: true),
                    DirectoryRemovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RegistrationRemovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BranchRemovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RetirementCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastReason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskWorktreeRetirements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskWorktreeRetirements_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "VerificationExecutions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceLandingOperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    AcceptedStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    BindingJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RunnerCallIntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HostIdentityJson = table.Column<string>(type: "text", nullable: true),
                    ReceiptBytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    ReceiptDigest = table.Column<string>(type: "text", nullable: true),
                    ReceiptImportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CustodyReason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VerificationExecutions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VerificationExecutions_AgentTaskLandings_SourceLandingOpera~",
                        column: x => x.SourceLandingOperationId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VerificationExecutions_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorktreeCleanupAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SchemaVersion = table.Column<int>(type: "integer", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    GitDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    TargetFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TargetSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    InitialCommandId = table.Column<Guid>(type: "uuid", nullable: true),
                    InitialIntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    InitialCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RetryCommandId = table.Column<Guid>(type: "uuid", nullable: true),
                    RetryIntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RetryCompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FirstGitFailureJson = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    LastGitOutcomeJson = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    CaptureState = table.Column<int>(type: "integer", nullable: false),
                    CaptureAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CaptureJson = table.Column<string>(type: "text", nullable: true),
                    Summary = table.Column<string>(type: "character varying(600)", maxLength: 600, nullable: true),
                    RetryReason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    FinalizedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TerminalEventId = table.Column<Guid>(type: "uuid", nullable: true),
                    DirectoryGone = table.Column<bool>(type: "boolean", nullable: false),
                    Unregistered = table.Column<bool>(type: "boolean", nullable: false),
                    BranchDeleted = table.Column<bool>(type: "boolean", nullable: false),
                    Residue = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorktreeCleanupAttempts", x => x.Id);
                    table.CheckConstraint("CK_WorktreeCleanupAttempts_CaptureBytes", "\"CaptureJson\" IS NULL OR octet_length(\"CaptureJson\") <= 32768");
                    table.ForeignKey(
                        name: "FK_WorktreeCleanupAttempts_AgentTaskEvents_TerminalEventId",
                        column: x => x.TerminalEventId,
                        principalTable: "AgentTaskEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WorktreeCleanupAttempts_AgentTaskLandRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "AgentTaskLandRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WorktreeCleanupAttempts_AgentTaskLandings_OperationId",
                        column: x => x.OperationId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WorktreeCleanupAttempts_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorktreeHealthFindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RepoPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Branch = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Shape = table.Column<int>(type: "integer", nullable: false),
                    Detail = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    FirstSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClearedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorktreeHealthFindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorktreeHealthFindings_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "TaskWorktreeRetirementAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RetirementId = table.Column<Guid>(type: "uuid", nullable: false),
                    SweepRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotBefore = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReleasedTaskRevision = table.Column<Guid>(type: "uuid", nullable: false),
                    CommandIntentId = table.Column<Guid>(type: "uuid", nullable: true),
                    CommandIntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CommandResult = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    DirectoryRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    RegistrationRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    BranchRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    Residue = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskWorktreeRetirementAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskWorktreeRetirementAttempts_TaskWorktreeRetirements_Reti~",
                        column: x => x.RetirementId,
                        principalTable: "TaskWorktreeRetirements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TaskWorktreeRetirementAttempts_WorktreeResidueRuns_SweepRun~",
                        column: x => x.SweepRunId,
                        principalTable: "WorktreeResidueRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "AgentTuiModels",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Identifier = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Family = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    Availability = table.Column<int>(type: "integer", nullable: false),
                    DiscoveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RunnerVersion = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    IsSuggestedDefault = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTuiModels", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentTuiProfileRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    Executable = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    ArgumentsJson = table.Column<string>(type: "jsonb", nullable: false),
                    DiscoveryArgumentsJson = table.Column<string>(type: "jsonb", nullable: false),
                    VersionArgumentsJson = table.Column<string>(type: "jsonb", nullable: false),
                    WorkingDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    AuthenticationMode = table.Column<int>(type: "integer", nullable: false),
                    NonSecretEnvironmentJson = table.Column<string>(type: "jsonb", nullable: false),
                    SecretEnvironmentNamesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ModelArgumentName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Guidance = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTuiProfileRevisions", x => x.Id);
                    table.UniqueConstraint("AK_AgentTuiProfileRevisions_ProfileId_Id", x => new { x.ProfileId, x.Id });
                    table.CheckConstraint("CK_AgentTuiProfileRevisions_AuthenticationMode_Valid", "\"AuthenticationMode\" IN (0, 1)");
                    table.CheckConstraint("CK_AgentTuiProfileRevisions_RevisionNumber_Positive", "\"RevisionNumber\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "AgentTuiProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    IsDefault = table.Column<bool>(type: "boolean", nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    SourceDefinitionName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ActiveRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTuiProfiles", x => x.Id);
                    table.CheckConstraint("CK_AgentTuiProfiles_Kind_Valid", "\"Kind\" IN (0, 1, 2, 3, 4)");
                    table.ForeignKey(
                        name: "FK_AgentTuiProfiles_AgentTuiProfileRevisions_Id_ActiveRevision~",
                        columns: x => new { x.Id, x.ActiveRevisionId },
                        principalTable: "AgentTuiProfileRevisions",
                        principalColumns: new[] { "ProfileId", "Id" });
                });

            migrationBuilder.CreateTable(
                name: "AgentTuiSecrets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Ciphertext = table.Column<string>(type: "text", nullable: false),
                    ProtectionVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTuiSecrets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTuiSecrets_AgentTuiProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "AgentTuiProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentTuiValidationRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ResultsJson = table.Column<string>(type: "jsonb", nullable: false),
                    CapabilitiesJson = table.Column<string>(type: "jsonb", nullable: false),
                    RunnerVersion = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Summary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTuiValidationRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTuiValidationRuns_AgentTuiProfileRevisions_ProfileId_P~",
                        columns: x => new { x.ProfileId, x.ProfileRevisionId },
                        principalTable: "AgentTuiProfileRevisions",
                        principalColumns: new[] { "ProfileId", "Id" });
                    table.ForeignKey(
                        name: "FK_AgentTuiValidationRuns_AgentTuiProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "AgentTuiProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ApiKeys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    Ciphertext = table.Column<string>(type: "text", nullable: false),
                    ProtectionVersion = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApiKeys", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ArtifactSectionReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StageExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                    SectionPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ArtifactSectionReviews", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AuditRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uuid", nullable: true),
                    StageId = table.Column<Guid>(type: "uuid", nullable: true),
                    StageExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    EventType = table.Column<int>(type: "integer", nullable: false),
                    ModelName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    TokensIn = table.Column<long>(type: "bigint", nullable: false),
                    TokensOut = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    ClientIp = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    GitTagName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Summary = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    FullContent = table.Column<string>(type: "jsonb", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AuditRecords_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "BoardColumns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    StateKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ColumnOrder = table.Column<int>(type: "integer", nullable: false),
                    CardStatus = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    IsTerminal = table.Column<bool>(type: "boolean", nullable: false),
                    MaxConcurrentSessions = table.Column<int>(type: "integer", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BoardColumns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Boards",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    TrackerKind = table.Column<int>(type: "integer", nullable: false),
                    MaxConcurrentSessions = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    TrackerActivatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TrackerCommentsPulledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ArchivedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ArchivedReason = table.Column<string>(type: "text", nullable: true),
                    CardFilesDirectorySlug = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    CardFilesRepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    SyncCardFiles = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    PipelineDefinitionId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Boards", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BoardWorkflowDefinitions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BoardWorkflowDefinitions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BoardWorkflowDefinitions_Boards_BoardId",
                        column: x => x.BoardId,
                        principalTable: "Boards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardComments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    Body = table.Column<string>(type: "text", nullable: false),
                    Author = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    ExternalCommentId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ExternalUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardComments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ExpectationNudges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DirectiveId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    EpisodeIdsJson = table.Column<string>(type: "text", nullable: false),
                    EvidenceSnapshot = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Body = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                    BodyDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DestinationSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    DestinationGeneration = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    BaselineSequence = table.Column<long>(type: "bigint", nullable: true),
                    AttemptState = table.Column<int>(type: "integer", nullable: false),
                    ReceiptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AnsweredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorOutboxState = table.Column<int>(type: "integer", nullable: false),
                    OperatorChannelId = table.Column<Guid>(type: "uuid", nullable: true),
                    OperatorPublishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorAttemptCount = table.Column<int>(type: "integer", nullable: false),
                    OperatorNextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorLastError = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    AuditCommentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckEventIdsJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    AnswerDueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AnsweredSequence = table.Column<long>(type: "bigint", nullable: true),
                    AttemptStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConfigDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: ""),
                    OperatorClaimExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorClaimToken = table.Column<Guid>(type: "uuid", nullable: true),
                    OperatorFirstDueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorLastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OperatorPageBody = table.Column<string>(type: "text", nullable: true),
                    OperatorPageConversationId = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    OperatorPageDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OperatorPageProvider = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    OperatorPublicationOrdinal = table.Column<int>(type: "integer", nullable: false),
                    ReceiptSequence = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExpectationNudges", x => x.Id);
                    table.CheckConstraint("CK_ExpectationNudges_Body", "length(btrim(\"Body\")) > 0 AND length(\"BodyDigest\") = 64");
                    table.CheckConstraint("CK_ExpectationNudges_Ordinal", "\"Ordinal\" >= 1");
                    table.ForeignKey(
                        name: "FK_ExpectationNudges_CardComments_AuditCommentId",
                        column: x => x.AuditCommentId,
                        principalTable: "CardComments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CardRelationships",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    RelatedCardId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardRelationships", x => x.Id);
                    table.CheckConstraint("CK_CardRelationships_NotSelf", "\"CardId\" <> \"RelatedCardId\"");
                });

            migrationBuilder.CreateTable(
                name: "CardRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    Description = table.Column<string>(type: "text", nullable: true),
                    Importance = table.Column<int>(type: "integer", nullable: true),
                    LabelsJson = table.Column<string>(type: "jsonb", nullable: true),
                    FromColumnId = table.Column<Guid>(type: "uuid", nullable: true),
                    ToColumnId = table.Column<Guid>(type: "uuid", nullable: true),
                    FromStatus = table.Column<int>(type: "integer", nullable: true),
                    ToStatus = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    EditedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TerminalReason = table.Column<string>(type: "text", nullable: true),
                    Urgency = table.Column<int>(type: "integer", nullable: true),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Position = table.Column<int>(type: "integer", nullable: true),
                    Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CardFileVisibility = table.Column<string>(type: "text", nullable: true),
                    PrivateNotes = table.Column<string>(type: "text", nullable: true),
                    CodeVerificationPolicy = table.Column<int>(type: "integer", nullable: true),
                    ReviewVerificationPolicy = table.Column<int>(type: "integer", nullable: true),
                    RequiredPlatform = table.Column<int>(type: "integer", nullable: true),
                    RelatedCardId = table.Column<Guid>(type: "uuid", nullable: true),
                    RelatedCardIdentifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    RelationshipKind = table.Column<int>(type: "integer", nullable: true),
                    EstimateDays = table.Column<decimal>(type: "numeric(6,2)", precision: 6, scale: 2, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardRevisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Cards",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: false),
                    BoardColumnId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    CurrentWorktreeId = table.Column<Guid>(type: "uuid", nullable: true),
                    Identifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Importance = table.Column<int>(type: "integer", nullable: false),
                    LabelsJson = table.Column<string>(type: "jsonb", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    TerminalReason = table.Column<string>(type: "text", nullable: true),
                    ActiveWorkflowRunId = table.Column<Guid>(type: "uuid", nullable: true),
                    AgentQueuePosition = table.Column<int>(type: "integer", nullable: true),
                    AssignedAgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ArchivedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ArchivedReason = table.Column<string>(type: "text", nullable: true),
                    RevisionCount = table.Column<int>(type: "integer", nullable: false),
                    AutoDispatchHeldAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecisionNotifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Urgency = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UrgentSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ImportanceProvenance = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Position = table.Column<int>(type: "integer", nullable: true),
                    Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CardFileVisibility = table.Column<string>(type: "text", nullable: false, defaultValue: "Inherit"),
                    PrivateNotes = table.Column<string>(type: "text", nullable: false, defaultValue: ""),
                    CodeVerificationPolicy = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ReviewVerificationPolicy = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    RequiredPlatform = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    EstimateDays = table.Column<decimal>(type: "numeric(6,2)", precision: 6, scale: 2, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Cards", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Cards_AgentSessions_OwnerSessionId",
                        column: x => x.OwnerSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Cards_Agents_AssignedAgentId",
                        column: x => x.AssignedAgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Cards_BoardColumns_BoardColumnId",
                        column: x => x.BoardColumnId,
                        principalTable: "BoardColumns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Cards_Boards_BoardId",
                        column: x => x.BoardId,
                        principalTable: "Boards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardWorktreeCleanups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    DoneRevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    DoneAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastDiscoveredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardWorktreeCleanups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanups_CardRevisions_DoneRevisionId",
                        column: x => x.DoneRevisionId,
                        principalTable: "CardRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanups_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Diagnoses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    DiagnoseTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Answer = table.Column<string>(type: "text", nullable: true),
                    Applied = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    BundleStamp = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    WaitMs = table.Column<int>(type: "integer", nullable: false),
                    Forced = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Diagnoses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Diagnoses_AgentTasks_DiagnoseTaskId",
                        column: x => x.DiagnoseTaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Diagnoses_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Diagnoses_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ExternalIssueRefs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    TrackerKind = table.Column<int>(type: "integer", nullable: false),
                    ExternalId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ExternalKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Url = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    RawPayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    LastSyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Origin = table.Column<int>(type: "integer", nullable: false),
                    LastKnownExternalState = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    LastRevisionSynced = table.Column<int>(type: "integer", nullable: false),
                    LastOutboundSyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Author = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AuthorIsOperator = table.Column<bool>(type: "boolean", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalIssueRefs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExternalIssueRefs_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RetrySchedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: false),
                    NextRetryAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RetrySchedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RetrySchedules_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RoutingPins",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    Role = table.Column<int>(type: "integer", nullable: false),
                    Provenance = table.Column<int>(type: "integer", nullable: false),
                    Strength = table.Column<int>(type: "integer", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    ForbiddenAliases = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    NotBefore = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotAfter = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Reason = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SourceTaskId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClearedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CandidatesJson = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RoutingPins", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RoutingPins_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Schedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Repeat = table.Column<int>(type: "integer", nullable: false),
                    TimeZoneId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NextFireAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    MissedGraceMinutes = table.Column<int>(type: "integer", nullable: true),
                    FireCount = table.Column<int>(type: "integer", nullable: false),
                    LastFiredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastOutcome = table.Column<int>(type: "integer", nullable: true),
                    LastOutcomeDetail = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PromptText = table.Column<string>(type: "text", nullable: true),
                    WhenTargetDown = table.Column<int>(type: "integer", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: true),
                    TargetStatus = table.Column<int>(type: "integer", nullable: true),
                    Start = table.Column<int>(type: "integer", nullable: false),
                    SpendAcceptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SpendAcceptedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    FireAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EveryMinutes = table.Column<int>(type: "integer", nullable: true),
                    AnchorAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AtLocal = table.Column<string>(type: "character varying(5)", maxLength: 5, nullable: true),
                    DaysOfWeek = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Schedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Schedules_Agents_AgentId",
                        column: x => x.AgentId,
                        principalTable: "Agents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Schedules_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Worktrees",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    RepoPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Branch = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BaseRef = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastTouchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RemovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Worktrees", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Worktrees_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardWorktreeCleanupTargets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CleanupId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskAttempt = table.Column<int>(type: "integer", nullable: false),
                    WorkspaceIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    RetirementId = table.Column<Guid>(type: "uuid", nullable: true),
                    LandingOperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExclusionReason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DesktopCleanupDisposition = table.Column<int>(type: "integer", nullable: false),
                    DesktopWorkspaceKind = table.Column<int>(type: "integer", nullable: false),
                    TaskRefWorkspaceBindingId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardWorktreeCleanupTargets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupTargets_AgentTaskLandings_LandingOperati~",
                        column: x => x.LandingOperationId,
                        principalTable: "AgentTaskLandings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupTargets_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupTargets_CardWorktreeCleanups_CleanupId",
                        column: x => x.CleanupId,
                        principalTable: "CardWorktreeCleanups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupTargets_TaskWorktreeRetirements_Retireme~",
                        column: x => x.RetirementId,
                        principalTable: "TaskWorktreeRetirements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleFires",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ScheduleId = table.Column<Guid>(type: "uuid", nullable: false),
                    FireNumber = table.Column<int>(type: "integer", nullable: false),
                    DueAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClaimedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Detail = table.Column<string>(type: "text", nullable: true),
                    QueuedMessageId = table.Column<Guid>(type: "uuid", nullable: true),
                    SpawnedSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Manual = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleFires", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ScheduleFires_Schedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RunAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    AgentSessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    WorktreeId = table.Column<Guid>(type: "uuid", nullable: true),
                    BoardWorkflowDefinitionId = table.Column<Guid>(type: "uuid", nullable: true),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastEventAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PhaseStartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PhaseDurationsJson = table.Column<string>(type: "jsonb", nullable: false),
                    Prompt = table.Column<string>(type: "text", nullable: false),
                    ErrorDetails = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    ExitCode = table.Column<int>(type: "integer", nullable: true),
                    ExitSignal = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RunAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RunAttempts_AgentSessions_AgentSessionId",
                        column: x => x.AgentSessionId,
                        principalTable: "AgentSessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_RunAttempts_BoardWorkflowDefinitions_BoardWorkflowDefinitio~",
                        column: x => x.BoardWorkflowDefinitionId,
                        principalTable: "BoardWorkflowDefinitions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_RunAttempts_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RunAttempts_Worktrees_WorktreeId",
                        column: x => x.WorktreeId,
                        principalTable: "Worktrees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "CardWorktreeCleanupEndpoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    EndpointIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RunnerId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RunnerStoreId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    WorktreePath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SourceFullRef = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    SourceSha = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CommonDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    GitDirectory = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ReportDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: true),
                    RequestDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IntentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Retryable = table.Column<bool>(type: "boolean", nullable: false),
                    DirectoryRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    RegistrationRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    BranchRemoved = table.Column<bool>(type: "boolean", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConcurrencyToken = table.Column<Guid>(type: "uuid", nullable: false),
                    ImmutableRequest = table.Column<byte[]>(type: "bytea", nullable: true),
                    ImportedReceipt = table.Column<byte[]>(type: "bytea", nullable: true),
                    MirrorBindingId = table.Column<Guid>(type: "uuid", nullable: true),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardWorktreeCleanupEndpoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupEndpoints_CardWorktreeCleanupTargets_Tar~",
                        column: x => x.TargetId,
                        principalTable: "CardWorktreeCleanupTargets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CardWorktreeCleanupEndpoints_TaskWorktreeMirrorBindings_Mir~",
                        column: x => x.MirrorBindingId,
                        principalTable: "TaskWorktreeMirrorBindings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TokenUsages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RunAttemptId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokensIn = table.Column<long>(type: "bigint", nullable: false),
                    TokensOut = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    ModelName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TokenUsages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TokenUsages_RunAttempts_RunAttemptId",
                        column: x => x.RunAttemptId,
                        principalTable: "RunAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardWorkflowRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CurrentStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PipelineDefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PipelineDefinitionRevisionId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardWorkflowRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardWorkflowRuns_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CardWorkflowStages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CardWorkflowRunId = table.Column<Guid>(type: "uuid", nullable: false),
                    StageOrder = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ResultSummary = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    FailureReason = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AllowedNextJson = table.Column<string>(type: "jsonb", nullable: false),
                    BundleKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Role = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardWorkflowStages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardWorkflowStages_CardWorkflowRuns_CardWorkflowRunId",
                        column: x => x.CardWorkflowRunId,
                        principalTable: "CardWorkflowRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CostLedgerEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                    StageId = table.Column<Guid>(type: "uuid", nullable: false),
                    StageExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                    AuditRecordId = table.Column<Guid>(type: "uuid", nullable: true),
                    ModelName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TokensIn = table.Column<long>(type: "bigint", nullable: false),
                    TokensOut = table.Column<long>(type: "bigint", nullable: false),
                    CostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    DurationMs = table.Column<long>(type: "bigint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CostLedgerEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CostLedgerEntries_AuditRecords_AuditRecordId",
                        column: x => x.AuditRecordId,
                        principalTable: "AuditRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "DelegationCapabilities",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RootsJson = table.Column<string>(type: "jsonb", nullable: false),
                    BoardId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RotatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationCapabilities", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DelegationCapabilities_Boards_BoardId",
                        column: x => x.BoardId,
                        principalTable: "Boards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "DelegationCapabilityEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CapabilityId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    Detail = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DelegationCapabilityEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DelegationCapabilityEvents_DelegationCapabilities_Capabilit~",
                        column: x => x.CapabilityId,
                        principalTable: "DelegationCapabilities",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GateDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StageId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<int>(type: "integer", nullable: false),
                    Feedback = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    DecidedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GateDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GateDecisions_Users_DecidedBy",
                        column: x => x.DecidedBy,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PipelineDefinitionRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DefinitionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionNumber = table.Column<int>(type: "integer", nullable: false),
                    StagesJson = table.Column<string>(type: "jsonb", nullable: false),
                    ContentHash = table.Column<string>(type: "character(8)", fixedLength: true, maxLength: 8, nullable: false),
                    ChangeNote = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PipelineDefinitionRevisions", x => x.Id);
                    table.UniqueConstraint("AK_PipelineDefinitionRevisions_DefinitionId_Id", x => new { x.DefinitionId, x.Id });
                    table.CheckConstraint("CK_PipelineDefinitionRevisions_RevisionNumber_Positive", "\"RevisionNumber\" > 0");
                });

            migrationBuilder.CreateTable(
                name: "PipelineDefinitions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    ActiveRevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ArchivedReason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ArchivedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PipelineDefinitions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PipelineDefinitions_PipelineDefinitionRevisions_Id_ActiveRe~",
                        columns: x => new { x.Id, x.ActiveRevisionId },
                        principalTable: "PipelineDefinitionRevisions",
                        principalColumns: new[] { "DefinitionId", "Id" });
                });

            migrationBuilder.CreateTable(
                name: "Projects",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    GitRepositoryUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ConstitutionPath = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false, defaultValue: "AGENTS.md;CLAUDE.md;README.md"),
                    GitHubIntegrationEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    NotificationsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LocalRepositoryPath = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    BaseBranch = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false, defaultValue: "master"),
                    DefaultLaunchEnvJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}"),
                    ArchivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ArchivedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ArchivedReason = table.Column<string>(type: "text", nullable: true),
                    OrchestratorWorkspaceAcknowledgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RepositoryVisibility = table.Column<string>(type: "text", nullable: false, defaultValue: "Unknown"),
                    CommitOnSettle = table.Column<bool>(type: "boolean", nullable: true),
                    DefaultPipelineDefinitionId = table.Column<Guid>(type: "uuid", nullable: true),
                    DefaultWorkerWorkspace = table.Column<string>(type: "text", nullable: true),
                    ProviderEndpointsJson = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Projects", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Projects_PipelineDefinitions_DefaultPipelineDefinitionId",
                        column: x => x.DefaultPipelineDefinitionId,
                        principalTable: "PipelineDefinitions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StageExecutions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StageId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorDetails = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    GitTagName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TokensIn = table.Column<long>(type: "bigint", nullable: false),
                    TokensOut = table.Column<long>(type: "bigint", nullable: false),
                    EstimatedCostUsd = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: false),
                    OutputContent = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StageExecutions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Stages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    StageOrder = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ExecutorType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ModelName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    GateRequired = table.Column<bool>(type: "boolean", nullable: false),
                    CurrentVersion = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Stages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Workflows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    TemplateId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CurrentStageId = table.Column<Guid>(type: "uuid", nullable: true),
                    InitialContext = table.Column<string>(type: "text", nullable: false),
                    GitBranchName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FeatureName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Workflows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Workflows_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Workflows_Stages_CurrentStageId",
                        column: x => x.CurrentStageId,
                        principalTable: "Stages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Workflows_WorkflowTemplates_TemplateId",
                        column: x => x.TemplateId,
                        principalTable: "WorkflowTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "Users",
                columns: new[] { "Id", "CreatedAt", "Email", "IsAdmin", "UserName" },
                values: new object[] { new Guid("a0000000-0000-0000-0000-000000000001"), new DateTime(2026, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), "admin@antiphon.local", true, "admin" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentIncidents_AgentId_CreatedAt",
                table: "AgentIncidents",
                columns: new[] { "AgentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinCleanupRecords_OriginalAgentId",
                table: "AgentPinCleanupRecords",
                column: "OriginalAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinnedInstructions_ActiveSource",
                table: "AgentPinnedInstructions",
                columns: new[] { "AgentId", "SourceNamespace", "SourceKey" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL AND \"SourceNamespace\" IS NOT NULL AND \"SourceKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinnedInstructions_AgentId",
                table: "AgentPinnedInstructions",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinOperations_AgentId_RequestId",
                table: "AgentPinOperations",
                columns: new[] { "AgentId", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinProjections_AgentHostCwd",
                table: "AgentPinProjections",
                columns: new[] { "AgentId", "CanonicalHost", "CanonicalCwd" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentPinProjections_HostTarget",
                table: "AgentPinProjections",
                columns: new[] { "CanonicalHost", "TargetAbsolutePath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentReviewCheckpoints_AgentId_CreatedAt",
                table: "AgentReviewCheckpoints",
                columns: new[] { "AgentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Agents_BoardId",
                table: "Agents",
                column: "BoardId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_CurrentCardId",
                table: "Agents",
                column: "CurrentCardId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_DefaultWorkflowTemplateId",
                table: "Agents",
                column: "DefaultWorkflowTemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_RunnerId",
                table: "Agents",
                column: "RunnerId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_Slug",
                table: "Agents",
                column: "Slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Agents_StandingSpecialistOwnerId",
                table: "Agents",
                column: "StandingSpecialistOwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_Status",
                table: "Agents",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_Agents_TuiProfileId",
                table: "Agents",
                column: "TuiProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_CardId",
                table: "AgentSessions",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_CardId_Status",
                table: "AgentSessions",
                columns: new[] { "CardId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_DelegationTokenHash",
                table: "AgentSessions",
                column: "DelegationTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_RunnerId",
                table: "AgentSessions",
                column: "RunnerId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_StandingAgentId_CreatedAt",
                table: "AgentSessions",
                columns: new[] { "StandingAgentId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_TuiProfileRevisionId",
                table: "AgentSessions",
                column: "TuiProfileRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentSessions_WorktreeId",
                table: "AgentSessions",
                column: "WorktreeId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDecisionQuestions_AgentSessionId",
                table: "AgentTaskDecisionQuestions",
                column: "AgentSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDecisionQuestions_AgentTaskId_Attempt_RequestId",
                table: "AgentTaskDecisionQuestions",
                columns: new[] { "AgentTaskId", "Attempt", "RequestId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDecisionQuestions_AgentTaskId_CreatedAt",
                table: "AgentTaskDecisionQuestions",
                columns: new[] { "AgentTaskId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDispatchWarningIntents_DispatchEventId_WarningKey",
                table: "AgentTaskDispatchWarningIntents",
                columns: new[] { "DispatchEventId", "WarningKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDispatchWarningIntents_MaterializedAt_NextAttemptA~",
                table: "AgentTaskDispatchWarningIntents",
                columns: new[] { "MaterializedAt", "NextAttemptAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDispatchWarningIntents_NotificationId",
                table: "AgentTaskDispatchWarningIntents",
                column: "NotificationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskDispatchWarningIntents_TaskId",
                table: "AgentTaskDispatchWarningIntents",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskEvents_AgentTaskId_At",
                table: "AgentTaskEvents",
                columns: new[] { "AgentTaskId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskEvents_LandRequestId",
                table: "AgentTaskEvents",
                column: "LandRequestId",
                unique: true,
                filter: "\"IsLandTerminal\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskEvents_LoadObservation",
                table: "AgentTaskEvents",
                columns: new[] { "At", "Id" },
                filter: "\"LoadAttempt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandings_TargetBuildFailure",
                table: "AgentTaskLandings",
                columns: new[] { "TargetBeforeSha", "UpdatedAt" },
                filter: "\"VerificationFailureStep\" = 'build'");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandings_TaskId",
                table: "AgentTaskLandings",
                column: "TaskId",
                unique: true,
                filter: "\"Active\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandNotifications_RequestId",
                table: "AgentTaskLandNotifications",
                column: "RequestId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandNotifications_SourceEventId",
                table: "AgentTaskLandNotifications",
                column: "SourceEventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandNotifications_State_NextAttemptAt_Id",
                table: "AgentTaskLandNotifications",
                columns: new[] { "State", "NextAttemptAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandRequests_IsPending_LastProgressAt",
                table: "AgentTaskLandRequests",
                columns: new[] { "IsPending", "LastProgressAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLandRequests_TaskId",
                table: "AgentTaskLandRequests",
                column: "TaskId",
                unique: true,
                filter: "\"IsPending\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLoadWindows_EndedAt",
                table: "AgentTaskLoadWindows",
                column: "EndedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLoadWindows_PhysicalHostKey_StartedAt_EndedAt",
                table: "AgentTaskLoadWindows",
                columns: new[] { "PhysicalHostKey", "StartedAt", "EndedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskLoadWindows_TaskId_Attempt_PhysicalHostKey_RunnerB~",
                table: "AgentTaskLoadWindows",
                columns: new[] { "TaskId", "Attempt", "PhysicalHostKey", "RunnerBootId", "WindowOrdinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_AgentId",
                table: "AgentTaskParks",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_PublicationReceiptId",
                table: "AgentTaskParks",
                column: "PublicationReceiptId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_RunnerSeatReleaseId",
                table: "AgentTaskParks",
                column: "RunnerSeatReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_State_NextAttemptAt",
                table: "AgentTaskParks",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_SyncState_SyncNextAttemptAt",
                table: "AgentTaskParks",
                columns: new[] { "SyncState", "SyncNextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskParks_TaskId_Attempt_BlockEventId",
                table: "AgentTaskParks",
                columns: new[] { "TaskId", "Attempt", "BlockEventId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ActiveLandingId",
                table: "AgentTasks",
                column: "ActiveLandingId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_AgentSessionId",
                table: "AgentTasks",
                column: "AgentSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_CardId",
                table: "AgentTasks",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_CardId_Role_CreatedAt",
                table: "AgentTasks",
                columns: new[] { "CardId", "Role", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_CardWorkflowStageId",
                table: "AgentTasks",
                column: "CardWorkflowStageId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_LandRequestedAt",
                table: "AgentTasks",
                column: "LandRequestedAt",
                filter: "\"LandRequestedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_MissingCompletionNote",
                table: "AgentTasks",
                column: "Id",
                filter: "\"CompletionNoteQueuedAt\" IS NULL AND \"SourceLandingOperationId\" IS NOT NULL AND \"ParentSessionId\" IS NOT NULL AND \"ReplyTo\" = 1 AND \"Result\" IS NOT NULL AND \"Status\" IN (4, 5, 6)");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_OutboundDeliveryId",
                table: "AgentTasks",
                column: "OutboundDeliveryId",
                unique: true,
                filter: "\"OutboundDeliveryId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ParentTaskId",
                table: "AgentTasks",
                column: "ParentTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ProjectId",
                table: "AgentTasks",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ProjectId_Status",
                table: "AgentTasks",
                columns: new[] { "ProjectId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_RootTaskId_CreatedAt",
                table: "AgentTasks",
                columns: new[] { "RootTaskId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_RunnerId",
                table: "AgentTasks",
                column: "RunnerId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_SourceLandingOperationId",
                table: "AgentTasks",
                column: "SourceLandingOperationId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_Status",
                table: "AgentTasks",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_TokenHash",
                table: "AgentTasks",
                column: "TokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskSyncDebts_State_NextAttemptAt",
                table: "AgentTaskSyncDebts",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTaskSyncDebts_TaskId_Attempt",
                table: "AgentTaskSyncDebts",
                columns: new[] { "TaskId", "Attempt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiModels_ProfileId_Identifier",
                table: "AgentTuiModels",
                columns: new[] { "ProfileId", "Identifier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiProfileRevisions_ProfileId_RevisionNumber",
                table: "AgentTuiProfileRevisions",
                columns: new[] { "ProfileId", "RevisionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiProfiles_DisplayName",
                table: "AgentTuiProfiles",
                column: "DisplayName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiProfiles_Id_ActiveRevisionId",
                table: "AgentTuiProfiles",
                columns: new[] { "Id", "ActiveRevisionId" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiSecrets_ProfileId_Name",
                table: "AgentTuiSecrets",
                columns: new[] { "ProfileId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiValidationRuns_ProfileId_CreatedAt",
                table: "AgentTuiValidationRuns",
                columns: new[] { "ProfileId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTuiValidationRuns_ProfileId_ProfileRevisionId",
                table: "AgentTuiValidationRuns",
                columns: new[] { "ProfileId", "ProfileRevisionId" });

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_CreatedAt",
                table: "Alerts",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Alerts_DedupKey_CreatedAt",
                table: "Alerts",
                columns: new[] { "DedupKey", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ApiErrorRecoveries_AgentSessionId_StubSequence",
                table: "ApiErrorRecoveries",
                columns: new[] { "AgentSessionId", "StubSequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ApiErrorRecoveries_NextAttemptAt",
                table: "ApiErrorRecoveries",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_ApiKeys_Name_Global",
                table: "ApiKeys",
                column: "Name",
                unique: true,
                filter: "\"ProjectId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ApiKeys_ProjectId_Name",
                table: "ApiKeys",
                columns: new[] { "ProjectId", "Name" },
                unique: true,
                filter: "\"ProjectId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ArtifactSectionReviews_StageExecutionId",
                table: "ArtifactSectionReviews",
                column: "StageExecutionId");

            migrationBuilder.CreateIndex(
                name: "IX_ArtifactSectionReviews_StageExecutionId_SectionPath",
                table: "ArtifactSectionReviews",
                columns: new[] { "StageExecutionId", "SectionPath" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_CreatedAt",
                table: "AuditRecords",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_EventType",
                table: "AuditRecords",
                column: "EventType");

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_StageExecutionId",
                table: "AuditRecords",
                column: "StageExecutionId");

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_StageId",
                table: "AuditRecords",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_UserId",
                table: "AuditRecords",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_AuditRecords_WorkflowId",
                table: "AuditRecords",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "IX_BoardColumns_BoardId_ColumnOrder",
                table: "BoardColumns",
                columns: new[] { "BoardId", "ColumnOrder" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BoardColumns_BoardId_StateKey",
                table: "BoardColumns",
                columns: new[] { "BoardId", "StateKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Boards_PipelineDefinitionId",
                table: "Boards",
                column: "PipelineDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_Boards_ProjectId",
                table: "Boards",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_Boards_ProjectId_Name",
                table: "Boards",
                columns: new[] { "ProjectId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_BoardWorkflowDefinitions_BoardId_IsActive",
                table: "BoardWorkflowDefinitions",
                columns: new[] { "BoardId", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_BoardWorkflowDefinitions_BoardId_Version",
                table: "BoardWorkflowDefinitions",
                columns: new[] { "BoardId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CapacityRecoveryWaitHolds_HoldId",
                table: "CapacityRecoveryWaitHolds",
                column: "HoldId");

            migrationBuilder.CreateIndex(
                name: "IX_CapacityRecoveryWaits_ConsumerKey_Active",
                table: "CapacityRecoveryWaits",
                column: "ConsumerKey",
                unique: true,
                filter: "\"State\" NOT IN (7, 9, 10, 12)");

            migrationBuilder.CreateIndex(
                name: "IX_CapacityRecoveryWaits_DueAt",
                table: "CapacityRecoveryWaits",
                column: "DueAt");

            migrationBuilder.CreateIndex(
                name: "IX_CapacityRecoveryWaits_Kind_BlockedAt",
                table: "CapacityRecoveryWaits",
                columns: new[] { "ExecutionKind", "BlockedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_CardComments_CardId_CreatedAt",
                table: "CardComments",
                columns: new[] { "CardId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CardComments_ExternalCommentId",
                table: "CardComments",
                column: "ExternalCommentId",
                unique: true,
                filter: "\"ExternalCommentId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionAcceptances_CardId_Revision",
                table: "CardCompletionAcceptances",
                columns: new[] { "CardId", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionReceipts_AcceptanceId",
                table: "CardCompletionReceipts",
                column: "AcceptanceId");

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionReceipts_Card_Operation_Acceptance",
                table: "CardCompletionReceipts",
                columns: new[] { "CardId", "OperationId", "AcceptanceRevision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionShadowEvents_AcceptanceId",
                table: "CardCompletionShadowEvents",
                column: "AcceptanceId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionShadowEvents_CardId",
                table: "CardCompletionShadowEvents",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_CardCompletionShadowEvents_OperationId",
                table: "CardCompletionShadowEvents",
                column: "OperationId");

            migrationBuilder.CreateIndex(
                name: "IX_CardRelationships_CardId_RelatedCardId_Kind",
                table: "CardRelationships",
                columns: new[] { "CardId", "RelatedCardId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardRelationships_RelatedCardId",
                table: "CardRelationships",
                column: "RelatedCardId");

            migrationBuilder.CreateIndex(
                name: "IX_CardRevisions_CardId_RevisionNumber",
                table: "CardRevisions",
                columns: new[] { "CardId", "RevisionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Cards_ActiveWorkflowRunId",
                table: "Cards",
                column: "ActiveWorkflowRunId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Cards_AssignedAgentId",
                table: "Cards",
                column: "AssignedAgentId");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_AssignedAgentId_AgentQueuePosition",
                table: "Cards",
                columns: new[] { "AssignedAgentId", "AgentQueuePosition" });

            migrationBuilder.CreateIndex(
                name: "IX_Cards_BoardColumnId",
                table: "Cards",
                column: "BoardColumnId");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_BoardId",
                table: "Cards",
                column: "BoardId");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_BoardId_Identifier",
                table: "Cards",
                columns: new[] { "BoardId", "Identifier" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Cards_BoardId_Status",
                table: "Cards",
                columns: new[] { "BoardId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Cards_CurrentWorktreeId",
                table: "Cards",
                column: "CurrentWorktreeId");

            migrationBuilder.CreateIndex(
                name: "IX_Cards_OwnerSessionId",
                table: "Cards",
                column: "OwnerSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_CardId_Id",
                table: "CardWorkflowRuns",
                columns: new[] { "CardId", "Id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_CardId_Open",
                table: "CardWorkflowRuns",
                column: "CardId",
                unique: true,
                filter: "\"Status\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_CardId_Status",
                table: "CardWorkflowRuns",
                columns: new[] { "CardId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_CurrentStageId",
                table: "CardWorkflowRuns",
                column: "CurrentStageId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_PipelineDefinitionId",
                table: "CardWorkflowRuns",
                column: "PipelineDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowRuns_PipelineDefinitionRevisionId",
                table: "CardWorkflowRuns",
                column: "PipelineDefinitionRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowStages_RunId_Id",
                table: "CardWorkflowStages",
                columns: new[] { "CardWorkflowRunId", "Id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowStages_RunId_Role",
                table: "CardWorkflowStages",
                columns: new[] { "CardWorkflowRunId", "Role" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorkflowStages_RunId_StageOrder",
                table: "CardWorkflowStages",
                columns: new[] { "CardWorkflowRunId", "StageOrder" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupEndpoints_MirrorBindingId",
                table: "CardWorktreeCleanupEndpoints",
                column: "MirrorBindingId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupEndpoints_OperationId",
                table: "CardWorktreeCleanupEndpoints",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupEndpoints_TargetId_EndpointIdentity",
                table: "CardWorktreeCleanupEndpoints",
                columns: new[] { "TargetId", "EndpointIdentity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanups_CardId_DoneRevisionId",
                table: "CardWorktreeCleanups",
                columns: new[] { "CardId", "DoneRevisionId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanups_DoneRevisionId",
                table: "CardWorktreeCleanups",
                column: "DoneRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupTargets_CleanupId_TaskId_TaskAttempt_Wor~",
                table: "CardWorktreeCleanupTargets",
                columns: new[] { "CleanupId", "TaskId", "TaskAttempt", "WorkspaceIdentity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupTargets_LandingOperationId",
                table: "CardWorktreeCleanupTargets",
                column: "LandingOperationId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupTargets_RetirementId",
                table: "CardWorktreeCleanupTargets",
                column: "RetirementId");

            migrationBuilder.CreateIndex(
                name: "IX_CardWorktreeCleanupTargets_TaskId",
                table: "CardWorktreeCleanupTargets",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelInbounds_AgentId_QueueMessageId_AcceptanceSequence",
                table: "ChannelInbounds",
                columns: new[] { "AgentId", "QueueMessageId", "AcceptanceSequence" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelInbounds_Provider_ConversationId_NativeMessageId",
                table: "ChannelInbounds",
                columns: new[] { "Provider", "ConversationId", "NativeMessageId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChannelInbounds_QueueMessageId",
                table: "ChannelInbounds",
                column: "QueueMessageId");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelIngressIncidents_DetectedAt",
                table: "ChannelIngressIncidents",
                column: "DetectedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelIngressIncidents_Topic_Partition_Offset",
                table: "ChannelIngressIncidents",
                columns: new[] { "Topic", "Partition", "Offset" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_ChannelId_CreatedAt",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "ChannelId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_MetadataRepair",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "PublishedAt", "Id" },
                filter: "\"State\" = 4 AND \"MetadataAppliedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_RootIdentity",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "SourceSessionId", "PromptSequence", "ChannelId" },
                unique: true,
                filter: "\"CaptureJson\" IS NOT NULL AND \"RootDeliveryId\" IS NULL AND \"SendKind\" IN ('main', 'machine')");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_RootLookup",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "SourceSessionId", "PromptSequence", "ChannelId" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_SourceKey",
                table: "ChannelOutboundDeliveries",
                column: "SourceKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_State_LeaseUntil",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "State", "LeaseUntil" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_State_NextAttemptAt",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOutboundDeliveries_TailStart",
                table: "ChannelOutboundDeliveries",
                columns: new[] { "RootDeliveryId", "FirstTextSequence" },
                unique: true,
                filter: "\"RootDeliveryId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ChatChannels_AgentId",
                table: "ChatChannels",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_ChatChannels_Provider_ExternalId",
                table: "ChatChannels",
                columns: new[] { "Provider", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CheckCompactionRecoveries_Agent_State",
                table: "CheckCompactionRecoveries",
                columns: new[] { "PhysicalAgentId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_CheckCompactionRecoveries_Episode",
                table: "CheckCompactionRecoveries",
                columns: new[] { "PhysicalAgentId", "SessionId", "AcceptedStartedAt", "BoundaryIdentity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ComplexityChains_Role_Complexity_Active",
                table: "ComplexityChains",
                columns: new[] { "Role", "Complexity" },
                unique: true,
                filter: "\"ClearedAt\" IS NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_CostLedgerEntries_AuditRecordId",
                table: "CostLedgerEntries",
                column: "AuditRecordId");

            migrationBuilder.CreateIndex(
                name: "IX_CostLedgerEntries_CreatedAt",
                table: "CostLedgerEntries",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_CostLedgerEntries_StageExecutionId",
                table: "CostLedgerEntries",
                column: "StageExecutionId");

            migrationBuilder.CreateIndex(
                name: "IX_CostLedgerEntries_StageId",
                table: "CostLedgerEntries",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_CostLedgerEntries_WorkflowId",
                table: "CostLedgerEntries",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationCapabilities_BoardId",
                table: "DelegationCapabilities",
                column: "BoardId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationCapabilities_Name_Active",
                table: "DelegationCapabilities",
                column: "Name",
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationCapabilities_ProjectId",
                table: "DelegationCapabilities",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_DelegationCapabilities_TokenHash",
                table: "DelegationCapabilities",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DelegationCapabilityEvents_CapabilityId_At",
                table: "DelegationCapabilityEvents",
                columns: new[] { "CapabilityId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_Diagnoses_CardId_CreatedAt",
                table: "Diagnoses",
                columns: new[] { "CardId", "CreatedAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_Diagnoses_CreatedAt",
                table: "Diagnoses",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Diagnoses_DiagnoseTaskId",
                table: "Diagnoses",
                column: "DiagnoseTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_Diagnoses_TaskId",
                table: "Diagnoses",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_DispatchConcurrencyRevisions_SettingsId_Revision",
                table: "DispatchConcurrencyRevisions",
                columns: new[] { "SettingsId", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DispatchConcurrencySettings_ScopeKey",
                table: "DispatchConcurrencySettings",
                column: "ScopeKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationEpisodes_Directive_Resolved",
                table: "ExpectationEpisodes",
                columns: new[] { "DirectiveId", "ResolvedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationEpisodes_Open",
                table: "ExpectationEpisodes",
                columns: new[] { "DirectiveId", "Kind", "SubjectKey" },
                unique: true,
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationNudges_AuditCommentId",
                table: "ExpectationNudges",
                column: "AuditCommentId");

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationNudges_Directive_Ordinal",
                table: "ExpectationNudges",
                columns: new[] { "DirectiveId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationNudges_PendingDelivery",
                table: "ExpectationNudges",
                columns: new[] { "OperatorOutboxState", "OperatorNextAttemptAt" },
                filter: "\"OperatorOutboxState\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_ExpectationWatchStates_DirectiveId",
                table: "ExpectationWatchStates",
                column: "DirectiveId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExternalIssueRefs_CardId",
                table: "ExternalIssueRefs",
                column: "CardId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExternalIssueRefs_TrackerKind_ExternalId",
                table: "ExternalIssueRefs",
                columns: new[] { "TrackerKind", "ExternalId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FileReviewStates_AgentId_Path",
                table: "FileReviewStates",
                columns: new[] { "AgentId", "Path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FileSectionReviews_AgentId_Path_SectionKey",
                table: "FileSectionReviews",
                columns: new[] { "AgentId", "Path", "SectionKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GateDecisions_DecidedBy",
                table: "GateDecisions",
                column: "DecidedBy");

            migrationBuilder.CreateIndex(
                name: "IX_GateDecisions_StageId",
                table: "GateDecisions",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_GateDecisions_WorkflowId",
                table: "GateDecisions",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "IX_HostCleanupCandidates_RunId_Ordinal",
                table: "HostCleanupCandidates",
                columns: new[] { "RunId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HostCleanupHolds_BoardId_StorageId_DisposedAt",
                table: "HostCleanupHolds",
                columns: new[] { "BoardId", "StorageId", "DisposedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_HostCleanupRuns_BoardId_HostId_PlannedAt",
                table: "HostCleanupRuns",
                columns: new[] { "BoardId", "HostId", "PlannedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_HostCleanupRuns_StorageId_LocalDate",
                table: "HostCleanupRuns",
                columns: new[] { "StorageId", "LocalDate" },
                unique: true,
                filter: "\"Daily\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadHourlyRollups_Age",
                table: "HostLoadHourlyRollups",
                columns: new[] { "HourUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadHourlyRollups_PhysicalHostKey_HourUtc_Id",
                table: "HostLoadHourlyRollups",
                columns: new[] { "PhysicalHostKey", "HourUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadHourlyRollups_PhysicalHostKey_SourceEpoch_HourUtc_M~",
                table: "HostLoadHourlyRollups",
                columns: new[] { "PhysicalHostKey", "SourceEpoch", "HourUtc", "Metric" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadObservedEvents_ObservedAt",
                table: "HostLoadObservedEvents",
                column: "ObservedAt");

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadSampleIdentities_IngestedAt",
                table: "HostLoadSampleIdentities",
                column: "IngestedAt");

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadSamples_DerivedAge",
                table: "HostLoadSamples",
                columns: new[] { "SampledAt", "Id" },
                filter: "\"DerivedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadSamples_PendingDerived",
                table: "HostLoadSamples",
                column: "Id",
                filter: "\"DerivedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadSamples_PhysicalHostKey_SampledAt_Id",
                table: "HostLoadSamples",
                columns: new[] { "PhysicalHostKey", "SampledAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_HostLoadSamples_RunnerStoreId_BootId_Sequence",
                table: "HostLoadSamples",
                columns: new[] { "RunnerStoreId", "BootId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HostOccupancySamples_HostId_SampledAt",
                table: "HostOccupancySamples",
                columns: new[] { "HostId", "SampledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_LegacyCheckNotePublications_Check",
                table: "LegacyCheckNotePublications",
                columns: new[] { "CheckedTaskId", "CheckedTaskAttempt", "CheckedTaskDispatchedAt", "CheckNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LegacyCheckNotePublications_Event",
                table: "LegacyCheckNotePublications",
                column: "SourceEventId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LegacyCheckNotePublications_Notification",
                table: "LegacyCheckNotePublications",
                column: "NotificationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LegacyCheckNotePublications_RecoveryId",
                table: "LegacyCheckNotePublications",
                column: "RecoveryId");

            migrationBuilder.CreateIndex(
                name: "IX_LegacyCheckNotePublications_Run",
                table: "LegacyCheckNotePublications",
                column: "InterpretationTaskId",
                unique: true,
                filter: "\"InterpretationTaskId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LlmProviders_Name",
                table: "LlmProviders",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ModelAvailabilityHolds_Kind_ModelAlias_Active",
                table: "ModelAvailabilityHolds",
                columns: new[] { "Kind", "ModelAlias" },
                unique: true,
                filter: "\"ClearedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ModelAvailabilityHolds_ReleasePending",
                table: "ModelAvailabilityHolds",
                column: "ReleasePendingAt",
                filter: "\"ReleasePendingAt\" IS NOT NULL AND \"ReleaseConsumedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ModelRoutings_ProviderId",
                table: "ModelRoutings",
                column: "ProviderId");

            migrationBuilder.CreateIndex(
                name: "IX_ModelRoutings_WorkflowTemplateId_StageName",
                table: "ModelRoutings",
                columns: new[] { "WorkflowTemplateId", "StageName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutputDistillations_CreatedAt",
                table: "OutputDistillations",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_OutputDistillations_DistillTaskId",
                table: "OutputDistillations",
                column: "DistillTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_OutputDistillations_Outcome_CreatedAt",
                table: "OutputDistillations",
                columns: new[] { "Outcome", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OutputDistillations_TaskId",
                table: "OutputDistillations",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_PipelineDefinitionRevisions_DefinitionId_RevisionNumber",
                table: "PipelineDefinitionRevisions",
                columns: new[] { "DefinitionId", "RevisionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PipelineDefinitions_Id_ActiveRevisionId",
                table: "PipelineDefinitions",
                columns: new[] { "Id", "ActiveRevisionId" });

            migrationBuilder.CreateIndex(
                name: "IX_PipelineDefinitions_Name",
                table: "PipelineDefinitions",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PipelineHandoffActions_ChildTaskId",
                table: "PipelineHandoffActions",
                column: "ChildTaskId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PipelineHandoffActions_Identity",
                table: "PipelineHandoffActions",
                columns: new[] { "PredecessorTaskId", "Attempt", "SettlementEventId", "NextStage", "WorkflowRunId", "PipelineDefinitionRevisionId", "CurrentStageId", "WorkflowUpdatedAt" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_PipelineHandoffObservations_ActionId_Sequence",
                table: "PipelineHandoffObservations",
                columns: new[] { "ActionId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_DefaultPipelineDefinitionId",
                table: "Projects",
                column: "DefaultPipelineDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_Projects_Name",
                table: "Projects",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RemoteControlModalEpisodes_OpenGeneration",
                table: "RemoteControlModalEpisodes",
                columns: new[] { "SessionId", "AcceptedStartedAt" },
                unique: true,
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RemoteControlModalEpisodes_ResolvedAt",
                table: "RemoteControlModalEpisodes",
                column: "ResolvedAt");

            migrationBuilder.CreateIndex(
                name: "IX_RetrySchedules_CardId",
                table: "RetrySchedules",
                column: "CardId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RetrySchedules_NextRetryAt",
                table: "RetrySchedules",
                column: "NextRetryAt");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewComments_ThreadId_CreatedAt",
                table: "ReviewComments",
                columns: new[] { "ThreadId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewContextPacks_RunId_Iteration_GroupKey",
                table: "ReviewContextPacks",
                columns: new[] { "RunId", "Iteration", "GroupKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewEvidenceCorrections_Predecessor_Bundle",
                table: "ReviewEvidenceCorrections",
                columns: new[] { "PredecessorOutcomeId", "CanonicalBundleDigest" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindingEvents_FindingId_CreatedAt",
                table: "ReviewFindingEvents",
                columns: new[] { "FindingId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_RunId_Key",
                table: "ReviewFindings",
                columns: new[] { "RunId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewFindings_RunId_Status",
                table: "ReviewFindings",
                columns: new[] { "RunId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewGatePasses_GateId_At",
                table: "ReviewGatePasses",
                columns: new[] { "GateId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewGates_RunId",
                table: "ReviewGates",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewGates_Status_OpenedAt",
                table: "ReviewGates",
                columns: new[] { "Status", "OpenedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewIterations_RunId_Iteration",
                table: "ReviewIterations",
                columns: new[] { "RunId", "Iteration" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewNodeExecutions_RunId_Iteration",
                table: "ReviewNodeExecutions",
                columns: new[] { "RunId", "Iteration" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPackLedgerEntries_RunId_Iteration",
                table: "ReviewPackLedgerEntries",
                columns: new[] { "RunId", "Iteration" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_Status_UpdatedAt",
                table: "ReviewRuns",
                columns: new[] { "Status", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_SubjectId",
                table: "ReviewRuns",
                column: "SubjectId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewRuns_WorkflowRevisionId",
                table: "ReviewRuns",
                column: "WorkflowRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewSubjects_Host_Repo_PrNumber",
                table: "ReviewSubjects",
                columns: new[] { "Host", "Repo", "PrNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewThreads_AgentId_Path",
                table: "ReviewThreads",
                columns: new[] { "AgentId", "Path" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewThreads_AgentId_Status",
                table: "ReviewThreads",
                columns: new[] { "AgentId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewWorkflowRevisions_Hash",
                table: "ReviewWorkflowRevisions",
                column: "Hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RoutingPins_CardId_Role_Active",
                table: "RoutingPins",
                columns: new[] { "CardId", "Role" },
                unique: true,
                filter: "\"CardId\" IS NOT NULL AND \"ClearedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RoutingPins_Role_Stage_Active",
                table: "RoutingPins",
                column: "Role",
                unique: true,
                filter: "\"CardId\" IS NULL AND \"ClearedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RunAttempts_AgentSessionId",
                table: "RunAttempts",
                column: "AgentSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_RunAttempts_BoardWorkflowDefinitionId",
                table: "RunAttempts",
                column: "BoardWorkflowDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_RunAttempts_CardId",
                table: "RunAttempts",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_RunAttempts_CardId_AttemptNumber",
                table: "RunAttempts",
                columns: new[] { "CardId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunAttempts_WorktreeId",
                table: "RunAttempts",
                column: "WorktreeId");

            migrationBuilder.CreateIndex(
                name: "IX_RunnerKindDefaults_SettingsId_AgentKind",
                table: "RunnerKindDefaults",
                columns: new[] { "SettingsId", "AgentKind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunnerRoutingRevisions_SettingsId_Revision",
                table: "RunnerRoutingRevisions",
                columns: new[] { "SettingsId", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunnerSeatReleases_ActionId",
                table: "RunnerSeatReleases",
                column: "ActionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunnerSeatReleases_RunnerId_RunnerStoreId_SessionId_Accepte~",
                table: "RunnerSeatReleases",
                columns: new[] { "RunnerId", "RunnerStoreId", "SessionId", "AcceptedStartedAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RunnerSeatReleases_State_UpdatedAt",
                table: "RunnerSeatReleases",
                columns: new[] { "State", "UpdatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_RunnerSeatReleases_TaskId_Attempt",
                table: "RunnerSeatReleases",
                columns: new[] { "TaskId", "Attempt" });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleFires_ScheduleId_FireNumber",
                table: "ScheduleFires",
                columns: new[] { "ScheduleId", "FireNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_AgentId",
                table: "Schedules",
                column: "AgentId");

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_CardId",
                table: "Schedules",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_Enabled_NextFireAt",
                table: "Schedules",
                columns: new[] { "Enabled", "NextFireAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_ActiveAutomaticArm",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "MaintenanceAcceptedStartedAt" },
                unique: true,
                filter: "\"MaintenanceSlotActive\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgedChannelWithhold",
                table: "SessionQueuedMessages",
                columns: new[] { "FirstWithheldAt", "Id" },
                filter: "\"Origin\" = 1 AND \"Status\" = 0 AND \"DeliveryAttempts\" = 0 AND \"LastDeliveryStartedAt\" IS NULL AND \"LastDeliveryBaselineSequence\" IS NULL AND \"DeliveryVerdict\" IS NULL AND \"WithholdCount\" > 0 AND \"FirstWithheldAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgentSessionId_PinRefreshKey",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "PinRefreshKey" },
                unique: true,
                filter: "\"PinRefreshKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgentSessionId_ReviewThreadId",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "ReviewThreadId" },
                filter: "\"ReviewThreadId\" IS NOT NULL AND \"ReviewReplyConsumedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgentSessionId_RulesRefreshKey",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "RulesRefreshKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgentSessionId_RuntimeActionKey",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "RuntimeActionKey" },
                unique: true,
                filter: "\"RuntimeActionKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_AgentSessionId_Status_Sequence",
                table: "SessionQueuedMessages",
                columns: new[] { "AgentSessionId", "Status", "Sequence" });

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_CapacityRecoveryActionKey",
                table: "SessionQueuedMessages",
                column: "CapacityRecoveryActionKey",
                unique: true,
                filter: "\"CapacityRecoveryActionKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_ChannelOutboundDeliveryId",
                table: "SessionQueuedMessages",
                column: "ChannelOutboundDeliveryId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_CompletionWakeup",
                table: "SessionQueuedMessages",
                column: "Id",
                filter: "\"Status\" = 0 AND \"DeliveryAttempts\" = 0 AND \"SourceTaskId\" IS NOT NULL AND \"ContentDigest\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_DeferredFromRunAttemptId",
                table: "SessionQueuedMessages",
                column: "DeferredFromRunAttemptId",
                unique: true,
                filter: "\"DeferredFromRunAttemptId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_OpenChannelCorrelations",
                table: "SessionQueuedMessages",
                columns: new[] { "Origin", "Status" },
                filter: "\"ChannelReplySettledAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_SourceChannelInboundId",
                table: "SessionQueuedMessages",
                column: "SourceChannelInboundId",
                unique: true,
                filter: "\"SourceChannelInboundId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_SourceLandNotificationId",
                table: "SessionQueuedMessages",
                column: "SourceLandNotificationId",
                unique: true,
                filter: "\"SourceLandNotificationId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_SourceScheduleId",
                table: "SessionQueuedMessages",
                column: "SourceScheduleId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionQueuedMessages_SourceTaskSupervisionNoticeId",
                table: "SessionQueuedMessages",
                column: "SourceTaskSupervisionNoticeId",
                unique: true,
                filter: "\"SourceTaskSupervisionNoticeId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_SessionRuntimeActions_AgentSessionId_Sequence_TriggerKind",
                table: "SessionRuntimeActions",
                columns: new[] { "AgentSessionId", "Sequence", "TriggerKind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SessionRuntimeActions_DueAt_AgentSessionId",
                table: "SessionRuntimeActions",
                columns: new[] { "DueAt", "AgentSessionId" });

            migrationBuilder.CreateIndex(
                name: "IX_SessionRuntimeActions_TranscriptEntryId",
                table: "SessionRuntimeActions",
                column: "TranscriptEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_SessionTranscriptSummaries_Incomplete",
                table: "SessionTranscriptSummaries",
                columns: new[] { "NextBackfillAttemptAt", "AgentSessionId" },
                filter: "NOT \"Valid\" OR \"SchemaVersion\" <> 1");

            migrationBuilder.CreateIndex(
                name: "IX_SpecialistAttempts_RequestId_Ordinal",
                table: "SpecialistAttempts",
                columns: new[] { "RequestId", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SpecialistAttempts_TaskId",
                table: "SpecialistAttempts",
                column: "TaskId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SpecialistRequests_CheckedTaskId_CheckNumber",
                table: "SpecialistRequests",
                columns: new[] { "CheckedTaskId", "CheckNumber" },
                unique: true,
                filter: "\"CheckedTaskId\" IS NOT NULL AND \"Purpose\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_SpecialistRequests_QualificationCandidateId_QualificationAu~",
                table: "SpecialistRequests",
                columns: new[] { "QualificationCandidateId", "QualificationAuthorization" },
                unique: true,
                filter: "\"QualificationCandidateId\" IS NOT NULL AND \"Purpose\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_StageExecutions_StageId",
                table: "StageExecutions",
                column: "StageId");

            migrationBuilder.CreateIndex(
                name: "IX_StageExecutions_StageId_Version",
                table: "StageExecutions",
                columns: new[] { "StageId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StageExecutions_WorkflowId",
                table: "StageExecutions",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "IX_StageOutcomes_CardId",
                table: "StageOutcomes",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_StageOutcomes_RecordedAt",
                table: "StageOutcomes",
                column: "RecordedAt");

            migrationBuilder.CreateIndex(
                name: "IX_StageOutcomes_Stage_RecordedAt",
                table: "StageOutcomes",
                columns: new[] { "Stage", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StageOutcomes_StageTaskId",
                table: "StageOutcomes",
                column: "StageTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_StageOutcomes_SubjectTaskId",
                table: "StageOutcomes",
                column: "SubjectTaskId");

            migrationBuilder.CreateIndex(
                name: "IX_Stages_WorkflowId",
                table: "Stages",
                column: "WorkflowId");

            migrationBuilder.CreateIndex(
                name: "IX_Stages_WorkflowId_StageOrder",
                table: "Stages",
                columns: new[] { "WorkflowId", "StageOrder" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StandingSpecialistCandidateStates_AgentId_AgentKind_ModelLe~",
                table: "StandingSpecialistCandidateStates",
                columns: new[] { "AgentId", "AgentKind", "ModelLevel" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StandingSpecialistCandidateStates_PhysicalAgentId",
                table: "StandingSpecialistCandidateStates",
                column: "PhysicalAgentId",
                unique: true,
                filter: "\"PhysicalAgentId\" IS NOT NULL AND \"Enabled\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_StandingSpecialistRoutings_AgentId",
                table: "StandingSpecialistRoutings",
                column: "AgentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SubscriptionUsageSamples_Provider_SubscriptionKey_ObservedAt",
                table: "SubscriptionUsageSamples",
                columns: new[] { "Provider", "SubscriptionKey", "ObservedAt" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRefWorkspaceBindings_RepositoryPath_FullRef",
                table: "TaskRefWorkspaceBindings",
                columns: new[] { "RepositoryPath", "FullRef" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskRefWorkspaceBindings_TaskId",
                table: "TaskRefWorkspaceBindings",
                column: "TaskId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskSupervisionNotices_NextAttemptAt_Id",
                table: "TaskSupervisionNotices",
                columns: new[] { "NextAttemptAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskSupervisionNotices_NextReportScanAt_Id",
                table: "TaskSupervisionNotices",
                columns: new[] { "NextReportScanAt", "Id" },
                filter: "\"Purpose\" = 1 AND \"ReportWatchClosedAt\" IS NULL AND \"ReportForwardedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskSupervisionNotices_PurposeIdentity",
                table: "TaskSupervisionNotices",
                columns: new[] { "TaskId", "Attempt", "SourceEventId", "Purpose" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskSupervisionNotices_RecipientSessionId",
                table: "TaskSupervisionNotices",
                column: "RecipientSessionId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskSupervisionNotices_SessionId",
                table: "TaskSupervisionNotices",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskWorktreeMirrorBindings_PreparationId",
                table: "TaskWorktreeMirrorBindings",
                column: "PreparationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskWorktreeMirrorBindings_Task_Attempt_Store_Binding",
                table: "TaskWorktreeMirrorBindings",
                columns: new[] { "TaskId", "Attempt", "RunnerStoreId", "BindingId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskWorktreeRetirementAttempts_Retirement_Attempt",
                table: "TaskWorktreeRetirementAttempts",
                columns: new[] { "RetirementId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskWorktreeRetirementAttempts_SweepRunId",
                table: "TaskWorktreeRetirementAttempts",
                column: "SweepRunId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskWorktreeRetirements_TaskId_Attempt_Active",
                table: "TaskWorktreeRetirements",
                columns: new[] { "TaskId", "TaskAttempt" },
                unique: true,
                filter: "\"Active\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_TemplateGroups_Name",
                table: "TemplateGroups",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TokenUsages_RunAttemptId",
                table: "TokenUsages",
                column: "RunAttemptId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_AgentSessionId_Kind_Sequence",
                table: "TranscriptEntries",
                columns: new[] { "AgentSessionId", "Kind", "Sequence" })
                .Annotation("Npgsql:CreatedConcurrently", true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_AgentSessionId_Sequence",
                table: "TranscriptEntries",
                columns: new[] { "AgentSessionId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_AgentSessionId_Uuid",
                table: "TranscriptEntries",
                columns: new[] { "AgentSessionId", "Uuid" },
                filter: "\"Uuid\" IS NOT NULL")
                .Annotation("Npgsql:CreatedConcurrently", true)
                .Annotation("Npgsql:IndexInclude", new[] { "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_End_AgentSessionId_Sequence",
                table: "TranscriptEntries",
                columns: new[] { "AgentSessionId", "Sequence" },
                filter: "\"Kind\" IN ('TurnEnd', 'SessionRestartBoundary')\nOR (\"Kind\" = 'CompactBoundary' AND \"Text\" IS NOT NULL AND strpos(\"Text\", '(manual)') > 0)\nOR (\"Kind\" = 'UserPrompt' AND \"Text\" IS NOT NULL AND \"Text\" LIKE '[Request interrupted%')")
                .Annotation("Npgsql:CreatedConcurrently", true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_End_AgentSessionId_Timestamp",
                table: "TranscriptEntries",
                columns: new[] { "AgentSessionId", "Timestamp" },
                filter: "(\"Kind\" IN ('TurnEnd', 'SessionRestartBoundary')\nOR (\"Kind\" = 'CompactBoundary' AND \"Text\" IS NOT NULL AND strpos(\"Text\", '(manual)') > 0)\nOR (\"Kind\" = 'UserPrompt' AND \"Text\" IS NOT NULL AND \"Text\" LIKE '[Request interrupted%')) AND \"Timestamp\" IS NOT NULL")
                .Annotation("Npgsql:CreatedConcurrently", true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptEntries_IsApiError",
                table: "TranscriptEntries",
                column: "IsApiError",
                filter: "\"IsApiError\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_Users_Email",
                table: "Users",
                column: "Email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_UserName",
                table: "Users",
                column: "UserName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VerificationExecutions_SourceLandingOperationId",
                table: "VerificationExecutions",
                column: "SourceLandingOperationId");

            migrationBuilder.CreateIndex(
                name: "IX_VerificationExecutions_TaskId_SessionId_AcceptedStartedAt",
                table: "VerificationExecutions",
                columns: new[] { "TaskId", "SessionId", "AcceptedStartedAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Workflows_CurrentStageId",
                table: "Workflows",
                column: "CurrentStageId");

            migrationBuilder.CreateIndex(
                name: "IX_Workflows_ProjectId",
                table: "Workflows",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_Workflows_ProjectId_FeatureName",
                table: "Workflows",
                columns: new[] { "ProjectId", "FeatureName" });

            migrationBuilder.CreateIndex(
                name: "IX_Workflows_Status",
                table: "Workflows",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_Workflows_TemplateId",
                table: "Workflows",
                column: "TemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowTemplates_Name",
                table: "WorkflowTemplates",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowTemplates_TemplateGroupId",
                table: "WorkflowTemplates",
                column: "TemplateGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceUseReservations_Path_Ref_Kind_Active",
                table: "WorkspaceUseReservations",
                columns: new[] { "CanonicalPath", "SourceFullRef", "Kind" },
                filter: "\"Active\" = TRUE");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeCleanupAttempts_OperationId_CreatedAt",
                table: "WorktreeCleanupAttempts",
                columns: new[] { "OperationId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeCleanupAttempts_RequestId",
                table: "WorktreeCleanupAttempts",
                column: "RequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeCleanupAttempts_TaskId",
                table: "WorktreeCleanupAttempts",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeCleanupAttempts_TerminalEventId",
                table: "WorktreeCleanupAttempts",
                column: "TerminalEventId");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeHealthFindings_RepoPath_Branch_Shape_Uncleared",
                table: "WorktreeHealthFindings",
                columns: new[] { "RepoPath", "Branch", "Shape" },
                unique: true,
                filter: "\"ClearedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeHealthFindings_TaskId",
                table: "WorktreeHealthFindings",
                column: "TaskId");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeResidueCandidateCursors_CandidateKey",
                table: "WorktreeResidueCandidateCursors",
                column: "CandidateKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeResidueRunCandidates_RunId",
                table: "WorktreeResidueRunCandidates",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeResidueRunCandidates_RunId_ActionKey",
                table: "WorktreeResidueRunCandidates",
                columns: new[] { "RunId", "ActionKey" },
                unique: true,
                filter: "\"ActionKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorktreeResidueRuns_StartedAt",
                table: "WorktreeResidueRuns",
                column: "StartedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Worktrees_Branch",
                table: "Worktrees",
                column: "Branch");

            migrationBuilder.CreateIndex(
                name: "IX_Worktrees_CardId",
                table: "Worktrees",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_Worktrees_Path",
                table: "Worktrees",
                column: "Path",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Worktrees_Status_LastTouchedAt",
                table: "Worktrees",
                columns: new[] { "Status", "LastTouchedAt" });

            migrationBuilder.AddForeignKey(
                name: "FK_AgentBundleAttachments_Agents_AgentId",
                table: "AgentBundleAttachments",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentIncidents_Agents_AgentId",
                table: "AgentIncidents",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentPinnedInstructions_Agents_AgentId",
                table: "AgentPinnedInstructions",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentPinnedInstructionStates_Agents_AgentId",
                table: "AgentPinnedInstructionStates",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentPinOperations_Agents_AgentId",
                table: "AgentPinOperations",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentPinProjections_Agents_AgentId",
                table: "AgentPinProjections",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentPinReconciliations_Agents_AgentId",
                table: "AgentPinReconciliations",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentReviewCheckpoints_Agents_AgentId",
                table: "AgentReviewCheckpoints",
                column: "AgentId",
                principalTable: "Agents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_AgentTuiProfiles_TuiProfileId",
                table: "Agents",
                column: "TuiProfileId",
                principalTable: "AgentTuiProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_Boards_BoardId",
                table: "Agents",
                column: "BoardId",
                principalTable: "Boards",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Agents_Cards_CurrentCardId",
                table: "Agents",
                column: "CurrentCardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentSessions_AgentTuiProfileRevisions_TuiProfileRevisionId",
                table: "AgentSessions",
                column: "TuiProfileRevisionId",
                principalTable: "AgentTuiProfileRevisions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentSessions_Cards_CardId",
                table: "AgentSessions",
                column: "CardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentSessions_Worktrees_WorktreeId",
                table: "AgentSessions",
                column: "WorktreeId",
                principalTable: "Worktrees",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskDecisionQuestions_AgentTasks_AgentTaskId",
                table: "AgentTaskDecisionQuestions",
                column: "AgentTaskId",
                principalTable: "AgentTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskDispatchWarningIntents_AgentTaskEvents_DispatchEve~",
                table: "AgentTaskDispatchWarningIntents",
                column: "DispatchEventId",
                principalTable: "AgentTaskEvents",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskDispatchWarningIntents_AgentTasks_TaskId",
                table: "AgentTaskDispatchWarningIntents",
                column: "TaskId",
                principalTable: "AgentTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskEvents_AgentTasks_AgentTaskId",
                table: "AgentTaskEvents",
                column: "AgentTaskId",
                principalTable: "AgentTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskLandings_AgentTasks_TaskId",
                table: "AgentTaskLandings",
                column: "TaskId",
                principalTable: "AgentTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskLandNotifications_AgentTaskLandRequests_RequestId",
                table: "AgentTaskLandNotifications",
                column: "RequestId",
                principalTable: "AgentTaskLandRequests",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTaskLandRequests_AgentTasks_TaskId",
                table: "AgentTaskLandRequests",
                column: "TaskId",
                principalTable: "AgentTasks",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_CardWorkflowStages_CardWorkflowStageId",
                table: "AgentTasks",
                column: "CardWorkflowStageId",
                principalTable: "CardWorkflowStages",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_Cards_CardId",
                table: "AgentTasks",
                column: "CardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_Projects_ProjectId",
                table: "AgentTasks",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTuiModels_AgentTuiProfiles_ProfileId",
                table: "AgentTuiModels",
                column: "ProfileId",
                principalTable: "AgentTuiProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTuiProfileRevisions_AgentTuiProfiles_ProfileId",
                table: "AgentTuiProfileRevisions",
                column: "ProfileId",
                principalTable: "AgentTuiProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ApiKeys_Projects_ProjectId",
                table: "ApiKeys",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ArtifactSectionReviews_StageExecutions_StageExecutionId",
                table: "ArtifactSectionReviews",
                column: "StageExecutionId",
                principalTable: "StageExecutions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_AuditRecords_StageExecutions_StageExecutionId",
                table: "AuditRecords",
                column: "StageExecutionId",
                principalTable: "StageExecutions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AuditRecords_Stages_StageId",
                table: "AuditRecords",
                column: "StageId",
                principalTable: "Stages",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AuditRecords_Workflows_WorkflowId",
                table: "AuditRecords",
                column: "WorkflowId",
                principalTable: "Workflows",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_BoardColumns_Boards_BoardId",
                table: "BoardColumns",
                column: "BoardId",
                principalTable: "Boards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Boards_PipelineDefinitions_PipelineDefinitionId",
                table: "Boards",
                column: "PipelineDefinitionId",
                principalTable: "PipelineDefinitions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Boards_Projects_ProjectId",
                table: "Boards",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CardComments_Cards_CardId",
                table: "CardComments",
                column: "CardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_CardRelationships_Cards_CardId",
                table: "CardRelationships",
                column: "CardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_CardRelationships_Cards_RelatedCardId",
                table: "CardRelationships",
                column: "RelatedCardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_CardRevisions_Cards_CardId",
                table: "CardRevisions",
                column: "CardId",
                principalTable: "Cards",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Cards_CardWorkflowRuns_ActiveWorkflowRunId",
                table: "Cards",
                column: "ActiveWorkflowRunId",
                principalTable: "CardWorkflowRuns",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Cards_Worktrees_CurrentWorktreeId",
                table: "Cards",
                column: "CurrentWorktreeId",
                principalTable: "Worktrees",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_CardWorkflowRuns_CardWorkflowStages_CurrentStageId",
                table: "CardWorkflowRuns",
                column: "CurrentStageId",
                principalTable: "CardWorkflowStages",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_CardWorkflowRuns_PipelineDefinitionRevisions_PipelineDefini~",
                table: "CardWorkflowRuns",
                column: "PipelineDefinitionRevisionId",
                principalTable: "PipelineDefinitionRevisions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CardWorkflowRuns_PipelineDefinitions_PipelineDefinitionId",
                table: "CardWorkflowRuns",
                column: "PipelineDefinitionId",
                principalTable: "PipelineDefinitions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CostLedgerEntries_StageExecutions_StageExecutionId",
                table: "CostLedgerEntries",
                column: "StageExecutionId",
                principalTable: "StageExecutions",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_CostLedgerEntries_Stages_StageId",
                table: "CostLedgerEntries",
                column: "StageId",
                principalTable: "Stages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CostLedgerEntries_Workflows_WorkflowId",
                table: "CostLedgerEntries",
                column: "WorkflowId",
                principalTable: "Workflows",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_DelegationCapabilities_Projects_ProjectId",
                table: "DelegationCapabilities",
                column: "ProjectId",
                principalTable: "Projects",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_GateDecisions_Stages_StageId",
                table: "GateDecisions",
                column: "StageId",
                principalTable: "Stages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_GateDecisions_Workflows_WorkflowId",
                table: "GateDecisions",
                column: "WorkflowId",
                principalTable: "Workflows",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_PipelineDefinitionRevisions_PipelineDefinitions_DefinitionId",
                table: "PipelineDefinitionRevisions",
                column: "DefinitionId",
                principalTable: "PipelineDefinitions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_StageExecutions_Stages_StageId",
                table: "StageExecutions",
                column: "StageId",
                principalTable: "Stages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_StageExecutions_Workflows_WorkflowId",
                table: "StageExecutions",
                column: "WorkflowId",
                principalTable: "Workflows",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_Stages_Workflows_WorkflowId",
                table: "Stages",
                column: "WorkflowId",
                principalTable: "Workflows",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            // 20260518102948_AgentQueuesFoundation
            // PostgreSQL can null only the optional component of each composite foreign key.
            migrationBuilder.Sql("""
                ALTER TABLE "Cards" ADD CONSTRAINT "FK_Cards_CardWorkflowRuns_Id_ActiveWorkflowRunId"
                    FOREIGN KEY ("Id", "ActiveWorkflowRunId") REFERENCES "CardWorkflowRuns" ("CardId", "Id")
                    ON DELETE SET NULL ("ActiveWorkflowRunId");
                ALTER TABLE "CardWorkflowRuns" ADD CONSTRAINT "FK_CardWorkflowRuns_CardWorkflowStages_Id_CurrentStageId"
                    FOREIGN KEY ("Id", "CurrentStageId") REFERENCES "CardWorkflowStages" ("CardWorkflowRunId", "Id")
                    ON DELETE SET NULL ("CurrentStageId");
                """);

            // Keep database defaults established by the legacy chain even when EF does not model them.
            // 20260316233039_AddProjectEntity
            migrationBuilder.Sql("""
                ALTER TABLE "Projects" ALTER COLUMN "ConstitutionPath" SET DEFAULT 'project-context.md'::character varying;
                """);

            // 20260720194858_AddAgentSupervision
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "AlwaysOn" SET DEFAULT false;
                ALTER TABLE "Agents" ALTER COLUMN "RemoteControlEnabled" SET DEFAULT false;
                """);

            // 20260722120000_AddQueuedMessageOrigin
            migrationBuilder.Sql("""
                ALTER TABLE "SessionQueuedMessages" ALTER COLUMN "Origin" SET DEFAULT 0;
                """);

            // 20260808033238_AddAgentPoolFields
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "IsPoolDelegate" SET DEFAULT false;
                """);

            // 20260810201117_AddAgentTaskCacheTokensAndPricingVersion
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTasks" ALTER COLUMN "CacheCreationTokens" SET DEFAULT 0;
                ALTER TABLE "AgentTasks" ALTER COLUMN "CacheReadTokens" SET DEFAULT 0;
                """);

            // 20260814152152_AddCardRevisionsAndArchive
            migrationBuilder.Sql("""
                ALTER TABLE "Cards" ALTER COLUMN "RevisionCount" SET DEFAULT 0;
                """);

            // 20260817080706_AddAgentReplyStyle
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "ReplyStyle" SET DEFAULT 0;
                """);

            // 20260823220000_AddSessionBackend
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "SessionBackend" SET DEFAULT 0;
                ALTER TABLE "AgentSessions" ALTER COLUMN "SessionBackend" SET DEFAULT 0;
                """);

            // 20260824120000_AddBidirectionalTrackerSync
            migrationBuilder.Sql("""
                ALTER TABLE "ExternalIssueRefs" ALTER COLUMN "LastRevisionSynced" SET DEFAULT 0;
                ALTER TABLE "ExternalIssueRefs" ALTER COLUMN "Origin" SET DEFAULT 0;
                """);

            // 20260902090625_AddCardImportanceUrgency
            migrationBuilder.Sql("""
                ALTER TABLE "Cards" ALTER COLUMN "Importance" SET DEFAULT 1;
                """);

            // 20260906133335_GrokRulesFileTransport
            migrationBuilder.Sql("""
                ALTER TABLE "AgentSessions" ALTER COLUMN "GrokRulesState" SET DEFAULT 0;
                ALTER TABLE "SessionQueuedMessages" ALTER COLUMN "RulesFollowOnCount" SET DEFAULT 0;
                """);

            // 20260907213845_Card0412CapacityRecovery
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTasks" ALTER COLUMN "CapacityWaitRetained" SET DEFAULT false;
                ALTER TABLE "ModelAvailabilityHolds" ALTER COLUMN "Revision" SET DEFAULT 0;
                """);

            // 20260908144442_AddLandingTargetAndStageTiming
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandings" ALTER COLUMN "TargetCheckoutRecorded" SET DEFAULT false;
                """);

            // 20260909204339_StandingSessionContinuity
            migrationBuilder.Sql("""
                ALTER TABLE "AgentSupervisionStates" ALTER COLUMN "RestartBackoffFailures" SET DEFAULT 0;
                """);

            // 20260910003242_AddDurableLandDelivery
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskEvents" ALTER COLUMN "IsLandTerminal" SET DEFAULT false;
                """);

            // 20260910010721_AddLandNotificationMonitoringConcurrency
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandNotifications" ALTER COLUMN "ConcurrencyToken" SET DEFAULT '00000000-0000-0000-0000-000000000000'::uuid;
                """);

            // 20260910014917_AttachUnambiguousLegacyLandEvidence
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandNotifications" ALTER COLUMN "IsLegacy" SET DEFAULT false;
                """);

            // 20260911073607_VerificationExecutionCustody
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTasks" ALTER COLUMN "VerificationBranchRemoved" SET DEFAULT false;
                ALTER TABLE "AgentTasks" ALTER COLUMN "VerificationDirectoryRemoved" SET DEFAULT false;
                ALTER TABLE "AgentTasks" ALTER COLUMN "VerificationExecutionRevision" SET DEFAULT 0;
                ALTER TABLE "AgentTasks" ALTER COLUMN "VerificationRegistrationRemoved" SET DEFAULT false;
                """);

            // 20260911215645_AddLandSourceFreshnessApproval
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandings" ALTER COLUMN "ApprovalKind" SET DEFAULT 0;
                ALTER TABLE "AgentTaskLandRequests" ALTER COLUMN "ApprovalKind" SET DEFAULT 0;
                ALTER TABLE "AgentTaskLandRequests" ALTER COLUMN "SourceRelationship" SET DEFAULT 0;
                ALTER TABLE "AgentTaskLandRequests" ALTER COLUMN "SourceResolutionState" SET DEFAULT 0;
                """);

            // 20260913121031_AddAgentPinnedInstructions
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "PinClaudeImportMode" SET DEFAULT 0;
                """);

            // 20260914120000_Card0514RemoteControlModal
            migrationBuilder.Sql("""
                ALTER TABLE "SessionQueuedMessages" ALTER COLUMN "MaintenanceKind" SET DEFAULT 0;
                ALTER TABLE "SessionQueuedMessages" ALTER COLUMN "MaintenanceSlotActive" SET DEFAULT false;
                """);

            // 20260921213709_CheckCompactionRecovery
            migrationBuilder.Sql("""
                ALTER TABLE "AgentSupervisionStates" ALTER COLUMN "CompactionRestartReceiptEligible" SET DEFAULT false;
                """);

            // 20260926143830_AddReviewedLandRecovery
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandings" ALTER COLUMN "RecoveryMode" SET DEFAULT 0;
                ALTER TABLE "AgentTaskLandRequests" ALTER COLUMN "RecoveryMode" SET DEFAULT 0;
                """);

            // 20260927161251_AddPipelineDefinitions
            migrationBuilder.Sql("""
                ALTER TABLE "CardWorkflowRuns" ALTER COLUMN "PipelineDefinitionId" SET DEFAULT '00000000-0000-0000-0000-000000000000'::uuid;
                ALTER TABLE "CardWorkflowRuns" ALTER COLUMN "PipelineDefinitionRevisionId" SET DEFAULT '00000000-0000-0000-0000-000000000000'::uuid;
                ALTER TABLE "CardWorkflowStages" ALTER COLUMN "AllowedNextJson" SET DEFAULT '[]'::jsonb;
                ALTER TABLE "CardWorkflowStages" ALTER COLUMN "BundleKey" SET DEFAULT ''::character varying;
                ALTER TABLE "CardWorkflowStages" ALTER COLUMN "Role" SET DEFAULT 0;
                """);

            // 20260928194025_ExtendExpectationWatchdog
            migrationBuilder.Sql("""
                ALTER TABLE "ExpectationNudges" ALTER COLUMN "OperatorPublicationOrdinal" SET DEFAULT 0;
                """);

            // 20261004231302_ExtendChannelOutboundRecovery
            migrationBuilder.Sql("""
                ALTER TABLE "ChannelOutboundDeliveries" ALTER COLUMN "FailureEpisode" SET DEFAULT 0;
                ALTER TABLE "ChannelOutboundDeliveries" ALTER COLUMN "FailureReportedEpisode" SET DEFAULT 0;
                ALTER TABLE "ChannelOutboundDeliveries" ALTER COLUMN "PreparationAttempts" SET DEFAULT 0;
                ALTER TABLE "ChannelOutboundDeliveries" ALTER COLUMN "PublicationAttemptBudgetBase" SET DEFAULT 0;
                """);

            // 20261015182600_DurableRuntimeReviewAuthority
            migrationBuilder.Sql("""
                ALTER TABLE "SessionRuntimeActions" ALTER COLUMN "LateConfirmedChannelMessageIds" SET DEFAULT ARRAY[]::uuid[];
                """);

            // 20261015190500_PreserveManualCompactionIntent
            migrationBuilder.Sql("""
                ALTER TABLE "SessionRuntimeActions" ALTER COLUMN "ManualCompactBoundary" SET DEFAULT false;
                """);

            // 20261022074212_AddProviderEndpoints
            migrationBuilder.Sql("""
                ALTER TABLE "Agents" ALTER COLUMN "ProviderEndpointMode" SET DEFAULT 0;
                """);

            // 20261030114738_AddTaskCeilingSupervision
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTasks" ALTER COLUMN "CeilingOperatorExtended" SET DEFAULT false;
                """);

            // 20261102070901_Card0824WorkspaceSlots
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTasks" ALTER COLUMN "WorkspaceColdReset" SET DEFAULT false;
                """);

            // 20261103210620_Card0824BranchDeletion
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandings" ALTER COLUMN "BranchDeletionState" SET DEFAULT 0;
                """);

            // 20261105121558_Card0824RefOnlyDesktopCleanup
            migrationBuilder.Sql("""
                ALTER TABLE "AgentTaskLandings" ALTER COLUMN "DesktopCleanupDisposition" SET DEFAULT 0;
                ALTER TABLE "CardWorktreeCleanupTargets" ALTER COLUMN "DesktopCleanupDisposition" SET DEFAULT 0;
                ALTER TABLE "CardWorktreeCleanupTargets" ALTER COLUMN "DesktopWorkspaceKind" SET DEFAULT 0;
                """);

            // 20260925120000_EnablePgStatStatements
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_stat_statements;");

            // 20261114063858_AddSessionTranscriptSummaries
            migrationBuilder.Sql("""
                -- PostgreSQL-only activation metadata, like the trigger functions below;
                -- application EF reads/writes do not map this control relation.
                CREATE TABLE "SessionTranscriptSummaryMaintenance" (
                    "Id" boolean PRIMARY KEY DEFAULT true CHECK ("Id"),
                    "Enabled" boolean NOT NULL DEFAULT false
                );
                INSERT INTO "SessionTranscriptSummaryMaintenance" DEFAULT VALUES;
                CREATE FUNCTION c1915_maintenance_transition() RETURNS trigger LANGUAGE plpgsql AS $gate$
                DECLARE configured_timeout interval;
                BEGIN
                    -- Respect a caller's shorter deadline. Never leave DDL admission unbounded.
                    configured_timeout := current_setting('lock_timeout')::interval;
                    IF configured_timeout = interval '0' OR configured_timeout > interval '5 seconds' THEN
                        PERFORM set_config('lock_timeout', '5s', true);
                    END IF;
                    -- Join appends first, then backfill writes. S5 must check Enabled after
                    -- acquiring its summary write/row lock and before reading/publishing.
                    LOCK TABLE "TranscriptEntries" IN SHARE ROW EXCLUSIVE MODE;
                    LOCK TABLE "SessionTranscriptSummaries" IN SHARE ROW EXCLUSIVE MODE;
                    UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL
                    WHERE "Valid" OR "NextBackfillAttemptAt" IS NOT NULL;
                    IF NEW."Enabled" THEN
                        IF NOT EXISTS (
                            SELECT 1 FROM pg_trigger WHERE tgrelid='"TranscriptEntries"'::regclass AND tgname='c1915_insert'
                        ) THEN
                            CREATE TRIGGER c1915_insert AFTER INSERT ON "TranscriptEntries"
                                REFERENCING NEW TABLE AS new_entries FOR EACH STATEMENT EXECUTE FUNCTION c1915_insert();
                        END IF;
                        ALTER TABLE "TranscriptEntries" ENABLE TRIGGER c1915_insert;
                    ELSE
                        DROP TRIGGER IF EXISTS c1915_insert ON "TranscriptEntries";
                    END IF;
                    RETURN NEW;
                END;
                $gate$;
                CREATE FUNCTION c1915_maintenance_row_only() RETURNS trigger LANGUAGE plpgsql AS $gate$
                BEGIN
                    RAISE EXCEPTION 'Update the singleton maintenance gate; removing or replacing it is unsupported.'
                        USING ERRCODE = '55000';
                END;
                $gate$;
                CREATE TRIGGER c1915_maintenance_transition BEFORE UPDATE OF "Enabled"
                    ON "SessionTranscriptSummaryMaintenance" FOR EACH ROW
                    EXECUTE FUNCTION c1915_maintenance_transition();
                CREATE TRIGGER c1915_maintenance_row_only BEFORE INSERT OR DELETE OR TRUNCATE
                    ON "SessionTranscriptSummaryMaintenance" FOR EACH STATEMENT
                    EXECUTE FUNCTION c1915_maintenance_row_only();
                CREATE FUNCTION c1915_insert() RETURNS trigger LANGUAGE plpgsql AS $body$
                DECLARE
                    session_id uuid;
                    previous_row "SessionTranscriptSummaries"%ROWTYPE;
                BEGIN
                    -- Statement order is arbitrary. Lock keys deterministically before folding each session.
                    FOR session_id IN SELECT DISTINCT "AgentSessionId" FROM new_entries ORDER BY 1 LOOP
                        INSERT INTO "SessionTranscriptSummaries"
                            ("AgentSessionId", "SchemaVersion", "Valid", "Count", "LastSequence", "HasActivity", "HasNullTimestampActivity")
                        SELECT s."Id", 1, false, 0, 0, false, false FROM "AgentSessions" s WHERE s."Id" = session_id
                        ON CONFLICT ("AgentSessionId") DO NOTHING;
                        SELECT * INTO previous_row FROM "SessionTranscriptSummaries"
                        WHERE "AgentSessionId" = session_id FOR UPDATE;
                        IF NOT FOUND THEN CONTINUE; END IF;
                        IF NOT previous_row."Valid" OR previous_row."SchemaVersion" <> 1 THEN
                            UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL
                            WHERE "AgentSessionId" = session_id AND ("Valid" OR "NextBackfillAttemptAt" IS NOT NULL);
                            CONTINUE;
                        END IF;
                        -- An empty summary has no sequence floor: bigint minimum is a legal first row.
                        IF previous_row."Count" > 0 AND EXISTS (
                            SELECT 1 FROM new_entries WHERE "AgentSessionId" = session_id AND "Sequence" <= previous_row."LastSequence"
                        ) THEN
                            UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL
                            WHERE "AgentSessionId" = session_id;
                            CONTINUE;
                        END IF;
                        -- Frozen post-CARD-1887 classification. Never consult mutable application constants.
                        WITH classified AS MATERIALIZED (
                            SELECT a.*,
                                ("Kind" IN ('TurnEnd', 'SessionRestartBoundary')
                                 OR ("Kind" = 'CompactBoundary' AND "Text" IS NOT NULL AND strpos("Text", '(manual)') > 0)
                                 OR ("Kind" = 'UserPrompt' AND "Text" IS NOT NULL AND "Text" LIKE '[Request interrupted%')) AS is_end,
                                (a."Kind" NOT IN ('TurnEnd', 'TurnTitle', 'SessionRestartBoundary', 'QueuedUserPrompt',
                                                 'QueueEnqueue', 'QueueDequeue', 'QueueRemove', 'CompactBoundary')
                                 AND (a."Kind" <> 'UserPrompt' OR a."Text" IS NULL OR
                                     (a."Text" NOT LIKE '<command-name>%'
                                      AND a."Text" NOT LIKE '<local-command-stdout>%'
                                      AND a."Text" NOT LIKE 'This session is being continued from a previous conversation%'
                                      AND a."Text" NOT LIKE '[Request interrupted%'))) AS is_activity
                            FROM new_entries a WHERE a."AgentSessionId" = session_id
                        ), folded AS (
                            SELECT count(*) AS inserted_count, max(COALESCE("Timestamp", "CreatedAt")) AS newest,
                                max("Sequence") FILTER (WHERE is_end) AS end_seq,
                                max("Timestamp") FILTER (WHERE is_end) AS end_time,
                                max("Sequence") FILTER (WHERE "Kind" = 'TurnEnd') AS turn_end,
                                max("Sequence") FILTER (WHERE "Kind" = 'TurnTitle') AS title,
                                max("Sequence") FILTER (WHERE "Kind" = 'UserPrompt') AS prompt
                            FROM classified
                        ), last_row AS (
                            SELECT * FROM classified ORDER BY "Sequence" DESC LIMIT 1
                        ), activity AS (
                            SELECT count(*) > 0 AS has_activity,
                                count(*) FILTER (WHERE c."Timestamp" IS NULL) > 0 AS has_null,
                                max(c."Timestamp") AS activity_time
                            FROM classified c CROSS JOIN folded f
                            WHERE c.is_activity AND (f.end_seq IS NULL OR c."Sequence" > f.end_seq)
                        )
                        UPDATE "SessionTranscriptSummaries" s SET
                            "Count" = s."Count" + f.inserted_count,
                            "NewestEffectiveTimestamp" = GREATEST(s."NewestEffectiveTimestamp", f.newest),
                            "LastSequence" = l."Sequence", "LastEntryId" = l."Id", "LastKind" = l."Kind",
                            "LastTimestamp" = l."Timestamp", "LastCreatedAt" = l."CreatedAt",
                            "EndSequence" = COALESCE(f.end_seq, s."EndSequence"),
                            "EndTimestamp" = GREATEST(s."EndTimestamp", f.end_time),
                            "HasActivity" = CASE WHEN f.end_seq IS NOT NULL THEN a.has_activity ELSE s."HasActivity" OR a.has_activity END,
                            "HasNullTimestampActivity" = CASE WHEN f.end_seq IS NOT NULL THEN a.has_null ELSE s."HasNullTimestampActivity" OR a.has_null END,
                            "ActivityTimestamp" = CASE WHEN f.end_seq IS NOT NULL THEN a.activity_time ELSE GREATEST(s."ActivityTimestamp", a.activity_time) END,
                            "LastTurnEndSequence" = GREATEST(s."LastTurnEndSequence", f.turn_end),
                            "LastTurnTitleSequence" = GREATEST(s."LastTurnTitleSequence", f.title),
                            "LastUserPromptSequence" = GREATEST(s."LastUserPromptSequence", f.prompt),
                            "NextBackfillAttemptAt" = NULL
                        FROM folded f CROSS JOIN last_row l CROSS JOIN activity a
                        WHERE s."AgentSessionId" = session_id;
                    END LOOP;
                    RETURN NULL;
                END;
                $body$;
                            CREATE FUNCTION c1915_update() RETURNS trigger LANGUAGE plpgsql AS $body$
                DECLARE session_id uuid;
                BEGIN
                    FOR session_id IN
                        SELECT "AgentSessionId" FROM old_entries UNION SELECT "AgentSessionId" FROM new_entries ORDER BY 1
                    LOOP
                        INSERT INTO "SessionTranscriptSummaries"
                            ("AgentSessionId", "SchemaVersion", "Valid", "Count", "LastSequence", "HasActivity", "HasNullTimestampActivity")
                        SELECT s."Id", 1, false, 0, 0, false, false FROM "AgentSessions" s WHERE s."Id" = session_id
                        ON CONFLICT ("AgentSessionId") DO NOTHING;
                        PERFORM 1 FROM "SessionTranscriptSummaries" WHERE "AgentSessionId" = session_id FOR UPDATE;
                        UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL
                        WHERE "AgentSessionId" = session_id;
                    END LOOP;
                    RETURN NULL;
                END;
                $body$;
                CREATE FUNCTION c1915_delete() RETURNS trigger LANGUAGE plpgsql AS $body$
                DECLARE session_id uuid;
                BEGIN
                    FOR session_id IN SELECT DISTINCT "AgentSessionId" FROM old_entries ORDER BY 1 LOOP
                        -- Never recreate a row while the parent session's cascade is deleting it.
                        UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL
                        WHERE "AgentSessionId" = session_id;
                    END LOOP;
                    RETURN NULL;
                END;
                $body$;
                CREATE FUNCTION c1915_truncate() RETURNS trigger LANGUAGE plpgsql AS $body$
                BEGIN
                    UPDATE "SessionTranscriptSummaries" SET "Valid" = false, "NextBackfillAttemptAt" = NULL;
                    RETURN NULL;
                END;
                $body$;
                CREATE TRIGGER c1915_update AFTER UPDATE ON "TranscriptEntries"
                    REFERENCING OLD TABLE AS old_entries NEW TABLE AS new_entries FOR EACH STATEMENT EXECUTE FUNCTION c1915_update();
                CREATE TRIGGER c1915_delete AFTER DELETE ON "TranscriptEntries"
                    REFERENCING OLD TABLE AS old_entries FOR EACH STATEMENT EXECUTE FUNCTION c1915_delete();
                CREATE TRIGGER c1915_truncate AFTER TRUNCATE ON "TranscriptEntries"
                    FOR EACH STATEMENT EXECUTE FUNCTION c1915_truncate();
                -- The append trigger is created only by activation: even a disabled transition
                -- trigger retained measurable append overhead. All non-append guards stay on.
                -- Reader disablement does not change this maintenance gate (D-7).
                """.ReplaceLineEndings("\n"));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("The baseline cannot be downgraded. Restore a pre-squash backup instead.");
        }
    }
}
