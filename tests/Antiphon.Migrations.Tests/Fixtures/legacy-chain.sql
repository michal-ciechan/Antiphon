CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;
INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260316224333_InitialCreate', '9.0.21');

CREATE TABLE "Users" (
    "Id" uuid NOT NULL,
    "UserName" character varying(100) NOT NULL,
    "Email" character varying(256) NOT NULL,
    "IsAdmin" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Users" PRIMARY KEY ("Id")
);

CREATE TABLE "WorkflowTemplates" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "YamlDefinition" text NOT NULL,
    "IsBuiltIn" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_WorkflowTemplates" PRIMARY KEY ("Id")
);

INSERT INTO "Users" ("Id", "CreatedAt", "Email", "IsAdmin", "UserName")
VALUES ('a0000000-0000-0000-0000-000000000001', TIMESTAMPTZ '2026-01-01T00:00:00Z', 'admin@antiphon.local', TRUE, 'admin');

CREATE UNIQUE INDEX "IX_Users_Email" ON "Users" ("Email");

CREATE UNIQUE INDEX "IX_Users_UserName" ON "Users" ("UserName");

CREATE UNIQUE INDEX "IX_WorkflowTemplates_Name" ON "WorkflowTemplates" ("Name");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260316231704_AddWorkflowTemplates', '9.0.21');

CREATE TABLE "LlmProviders" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "ProviderType" integer NOT NULL,
    "ApiKey" character varying(500) NOT NULL,
    "BaseUrl" character varying(500) NOT NULL,
    "IsEnabled" boolean NOT NULL,
    "DefaultModel" character varying(200) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_LlmProviders" PRIMARY KEY ("Id")
);

CREATE TABLE "ModelRoutings" (
    "Id" uuid NOT NULL,
    "StageName" character varying(200) NOT NULL,
    "ModelName" character varying(200) NOT NULL,
    "ProviderId" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ModelRoutings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ModelRoutings_LlmProviders_ProviderId" FOREIGN KEY ("ProviderId") REFERENCES "LlmProviders" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_LlmProviders_Name" ON "LlmProviders" ("Name");

CREATE INDEX "IX_ModelRoutings_ProviderId" ON "ModelRoutings" ("ProviderId");

CREATE UNIQUE INDEX "IX_ModelRoutings_StageName" ON "ModelRoutings" ("StageName");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260316232235_AddLlmProviderAndModelRouting', '9.0.21');

CREATE TABLE "Projects" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "GitRepositoryUrl" character varying(500) NOT NULL,
    "ConstitutionPath" character varying(500) NOT NULL DEFAULT 'project-context.md',
    "GitHubIntegrationEnabled" boolean NOT NULL,
    "NotificationsEnabled" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Projects" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_Projects_Name" ON "Projects" ("Name");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260316233039_AddProjectEntity', '9.0.21');

CREATE TABLE "GateDecisions" (
    "Id" uuid NOT NULL,
    "StageId" uuid NOT NULL,
    "WorkflowId" uuid NOT NULL,
    "Action" integer NOT NULL,
    "Feedback" character varying(4000),
    "DecidedBy" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_GateDecisions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_GateDecisions_Users_DecidedBy" FOREIGN KEY ("DecidedBy") REFERENCES "Users" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "StageExecutions" (
    "Id" uuid NOT NULL,
    "StageId" uuid NOT NULL,
    "WorkflowId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "Status" integer NOT NULL,
    "StartedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    "ErrorDetails" character varying(4000),
    "GitTagName" character varying(500),
    "TokensIn" bigint NOT NULL,
    "TokensOut" bigint NOT NULL,
    "EstimatedCostUsd" numeric(18,6) NOT NULL,
    CONSTRAINT "PK_StageExecutions" PRIMARY KEY ("Id")
);

CREATE TABLE "Stages" (
    "Id" uuid NOT NULL,
    "WorkflowId" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "StageOrder" integer NOT NULL,
    "Status" integer NOT NULL,
    "ExecutorType" character varying(100) NOT NULL,
    "ModelName" character varying(200),
    "GateRequired" boolean NOT NULL,
    "CurrentVersion" integer NOT NULL DEFAULT 1,
    "CreatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_Stages" PRIMARY KEY ("Id")
);

CREATE TABLE "Workflows" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "TemplateId" uuid NOT NULL,
    "ProjectId" uuid NOT NULL,
    "Status" integer NOT NULL,
    "CurrentStageId" uuid,
    "InitialContext" text NOT NULL,
    "GitBranchName" character varying(500) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_Workflows" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Workflows_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_Workflows_Stages_CurrentStageId" FOREIGN KEY ("CurrentStageId") REFERENCES "Stages" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_Workflows_WorkflowTemplates_TemplateId" FOREIGN KEY ("TemplateId") REFERENCES "WorkflowTemplates" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_GateDecisions_DecidedBy" ON "GateDecisions" ("DecidedBy");

CREATE INDEX "IX_GateDecisions_StageId" ON "GateDecisions" ("StageId");

CREATE INDEX "IX_GateDecisions_WorkflowId" ON "GateDecisions" ("WorkflowId");

CREATE INDEX "IX_StageExecutions_StageId" ON "StageExecutions" ("StageId");

CREATE UNIQUE INDEX "IX_StageExecutions_StageId_Version" ON "StageExecutions" ("StageId", "Version");

CREATE INDEX "IX_StageExecutions_WorkflowId" ON "StageExecutions" ("WorkflowId");

CREATE INDEX "IX_Stages_WorkflowId" ON "Stages" ("WorkflowId");

CREATE UNIQUE INDEX "IX_Stages_WorkflowId_StageOrder" ON "Stages" ("WorkflowId", "StageOrder");

CREATE INDEX "IX_Workflows_CurrentStageId" ON "Workflows" ("CurrentStageId");

CREATE INDEX "IX_Workflows_ProjectId" ON "Workflows" ("ProjectId");

CREATE INDEX "IX_Workflows_Status" ON "Workflows" ("Status");

CREATE INDEX "IX_Workflows_TemplateId" ON "Workflows" ("TemplateId");

ALTER TABLE "GateDecisions" ADD CONSTRAINT "FK_GateDecisions_Stages_StageId" FOREIGN KEY ("StageId") REFERENCES "Stages" ("Id") ON DELETE CASCADE;

ALTER TABLE "GateDecisions" ADD CONSTRAINT "FK_GateDecisions_Workflows_WorkflowId" FOREIGN KEY ("WorkflowId") REFERENCES "Workflows" ("Id");

ALTER TABLE "StageExecutions" ADD CONSTRAINT "FK_StageExecutions_Stages_StageId" FOREIGN KEY ("StageId") REFERENCES "Stages" ("Id") ON DELETE CASCADE;

ALTER TABLE "StageExecutions" ADD CONSTRAINT "FK_StageExecutions_Workflows_WorkflowId" FOREIGN KEY ("WorkflowId") REFERENCES "Workflows" ("Id");

ALTER TABLE "Stages" ADD CONSTRAINT "FK_Stages_Workflows_WorkflowId" FOREIGN KEY ("WorkflowId") REFERENCES "Workflows" ("Id") ON DELETE CASCADE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260316233900_AddWorkflowDomainEntities', '9.0.21');

CREATE TABLE "AuditRecords" (
    "Id" uuid NOT NULL,
    "WorkflowId" uuid,
    "StageId" uuid,
    "StageExecutionId" uuid,
    "EventType" integer NOT NULL,
    "ModelName" character varying(200),
    "TokensIn" bigint NOT NULL,
    "TokensOut" bigint NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "DurationMs" bigint NOT NULL,
    "ClientIp" character varying(100),
    "GitTagName" character varying(500),
    "UserId" uuid,
    "Summary" character varying(2000) NOT NULL,
    "FullContent" jsonb,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AuditRecords" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AuditRecords_StageExecutions_StageExecutionId" FOREIGN KEY ("StageExecutionId") REFERENCES "StageExecutions" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_AuditRecords_Stages_StageId" FOREIGN KEY ("StageId") REFERENCES "Stages" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_AuditRecords_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_AuditRecords_Workflows_WorkflowId" FOREIGN KEY ("WorkflowId") REFERENCES "Workflows" ("Id") ON DELETE SET NULL
);

CREATE TABLE "CostLedgerEntries" (
    "Id" uuid NOT NULL,
    "WorkflowId" uuid NOT NULL,
    "StageId" uuid NOT NULL,
    "StageExecutionId" uuid,
    "AuditRecordId" uuid,
    "ModelName" character varying(200) NOT NULL,
    "TokensIn" bigint NOT NULL,
    "TokensOut" bigint NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "DurationMs" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CostLedgerEntries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CostLedgerEntries_AuditRecords_AuditRecordId" FOREIGN KEY ("AuditRecordId") REFERENCES "AuditRecords" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_CostLedgerEntries_StageExecutions_StageExecutionId" FOREIGN KEY ("StageExecutionId") REFERENCES "StageExecutions" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_CostLedgerEntries_Stages_StageId" FOREIGN KEY ("StageId") REFERENCES "Stages" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CostLedgerEntries_Workflows_WorkflowId" FOREIGN KEY ("WorkflowId") REFERENCES "Workflows" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_AuditRecords_CreatedAt" ON "AuditRecords" ("CreatedAt");

CREATE INDEX "IX_AuditRecords_EventType" ON "AuditRecords" ("EventType");

CREATE INDEX "IX_AuditRecords_StageExecutionId" ON "AuditRecords" ("StageExecutionId");

CREATE INDEX "IX_AuditRecords_StageId" ON "AuditRecords" ("StageId");

CREATE INDEX "IX_AuditRecords_UserId" ON "AuditRecords" ("UserId");

CREATE INDEX "IX_AuditRecords_WorkflowId" ON "AuditRecords" ("WorkflowId");

CREATE INDEX "IX_CostLedgerEntries_AuditRecordId" ON "CostLedgerEntries" ("AuditRecordId");

CREATE INDEX "IX_CostLedgerEntries_CreatedAt" ON "CostLedgerEntries" ("CreatedAt");

CREATE INDEX "IX_CostLedgerEntries_StageExecutionId" ON "CostLedgerEntries" ("StageExecutionId");

CREATE INDEX "IX_CostLedgerEntries_StageId" ON "CostLedgerEntries" ("StageId");

CREATE INDEX "IX_CostLedgerEntries_WorkflowId" ON "CostLedgerEntries" ("WorkflowId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260317005025_AddAuditAndCostLedger', '9.0.21');

DROP INDEX "IX_ModelRoutings_StageName";

ALTER TABLE "ModelRoutings" ADD "WorkflowTemplateId" uuid;


                UPDATE "ModelRoutings" SET "WorkflowTemplateId" = 'b0000000-0000-0000-0000-000000000001'
                WHERE "Id" IN (
                    'd0000000-0000-0000-0000-000000000001',
                    'd0000000-0000-0000-0000-000000000002',
                    'd0000000-0000-0000-0000-000000000003',
                    'd0000000-0000-0000-0000-000000000004',
                    'd0000000-0000-0000-0000-000000000005',
                    'd0000000-0000-0000-0000-000000000006'
                );
                UPDATE "ModelRoutings" SET "WorkflowTemplateId" = 'b0000000-0000-0000-0000-000000000002'
                WHERE "Id" IN (
                    'd0000000-0000-0000-0000-000000000007',
                    'd0000000-0000-0000-0000-000000000008',
                    'd0000000-0000-0000-0000-000000000009'
                );


CREATE UNIQUE INDEX "IX_ModelRoutings_WorkflowTemplateId_StageName" ON "ModelRoutings" ("WorkflowTemplateId", "StageName");

ALTER TABLE "ModelRoutings" ADD CONSTRAINT "FK_ModelRoutings_WorkflowTemplates_WorkflowTemplateId" FOREIGN KEY ("WorkflowTemplateId") REFERENCES "WorkflowTemplates" ("Id") ON DELETE CASCADE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260404180414_AddTemplateModelRouting', '9.0.21');

ALTER TABLE "WorkflowTemplates" ADD "TemplateGroupId" uuid;

ALTER TABLE "Workflows" ADD "FeatureName" character varying(200);

CREATE TABLE "TemplateGroups" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "IsBuiltIn" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_TemplateGroups" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_WorkflowTemplates_TemplateGroupId" ON "WorkflowTemplates" ("TemplateGroupId");

CREATE INDEX "IX_Workflows_ProjectId_FeatureName" ON "Workflows" ("ProjectId", "FeatureName");

CREATE UNIQUE INDEX "IX_TemplateGroups_Name" ON "TemplateGroups" ("Name");

ALTER TABLE "WorkflowTemplates" ADD CONSTRAINT "FK_WorkflowTemplates_TemplateGroups_TemplateGroupId" FOREIGN KEY ("TemplateGroupId") REFERENCES "TemplateGroups" ("Id") ON DELETE SET NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260404215752_AddTemplateGroupsAndFeatureTracking', '9.0.21');

ALTER TABLE "Projects" ADD "LocalRepositoryPath" character varying(1000);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260405223619_AddProjectLocalRepositoryPath', '9.0.21');

ALTER TABLE "StageExecutions" ADD "OutputContent" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260406101057_AddStageExecutionOutputContent', '9.0.21');

ALTER TABLE "Projects" ADD "BaseBranch" character varying(200) NOT NULL DEFAULT 'master';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260406111328_AddProjectBaseBranch', '9.0.21');

CREATE TABLE "Boards" (
    "Id" uuid NOT NULL,
    "ProjectId" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "TrackerKind" integer NOT NULL,
    "MaxConcurrentSessions" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Boards" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Boards_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "BoardColumns" (
    "Id" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "StateKey" character varying(100) NOT NULL,
    "Name" character varying(200) NOT NULL,
    "ColumnOrder" integer NOT NULL,
    "CardStatus" integer NOT NULL,
    "IsActive" boolean NOT NULL,
    "IsTerminal" boolean NOT NULL,
    "MaxConcurrentSessions" integer,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_BoardColumns" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_BoardColumns_Boards_BoardId" FOREIGN KEY ("BoardId") REFERENCES "Boards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "BoardWorkflowDefinitions" (
    "Id" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "Version" integer NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Content" text NOT NULL,
    "IsActive" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_BoardWorkflowDefinitions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_BoardWorkflowDefinitions_Boards_BoardId" FOREIGN KEY ("BoardId") REFERENCES "Boards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentSessions" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "WorktreeId" uuid,
    "DefinitionName" character varying(100) NOT NULL,
    "AgentKind" integer NOT NULL,
    "Status" integer NOT NULL,
    "Cwd" character varying(1000) NOT NULL,
    "Cols" integer NOT NULL,
    "Rows" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone NOT NULL,
    "LastSeenAt" timestamp with time zone NOT NULL,
    "EndedAt" timestamp with time zone,
    "ExitCode" integer,
    "FailureReason" character varying(2000),
    CONSTRAINT "PK_AgentSessions" PRIMARY KEY ("Id")
);

CREATE TABLE "Cards" (
    "Id" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "BoardColumnId" uuid NOT NULL,
    "OwnerSessionId" uuid,
    "CurrentWorktreeId" uuid,
    "Identifier" character varying(100) NOT NULL,
    "Title" character varying(300) NOT NULL,
    "Description" character varying(4000) NOT NULL,
    "Priority" integer NOT NULL,
    "LabelsJson" jsonb NOT NULL,
    "Status" integer NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    "TerminalReason" character varying(1000),
    CONSTRAINT "PK_Cards" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Cards_AgentSessions_OwnerSessionId" FOREIGN KEY ("OwnerSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_Cards_BoardColumns_BoardColumnId" FOREIGN KEY ("BoardColumnId") REFERENCES "BoardColumns" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_Cards_Boards_BoardId" FOREIGN KEY ("BoardId") REFERENCES "Boards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ExternalIssueRefs" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "TrackerKind" integer NOT NULL,
    "ExternalId" character varying(200) NOT NULL,
    "ExternalKey" character varying(200) NOT NULL,
    "Url" character varying(1000) NOT NULL,
    "RawPayloadJson" jsonb NOT NULL,
    "LastSyncedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ExternalIssueRefs" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ExternalIssueRefs_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "RetrySchedules" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "AttemptCount" integer NOT NULL,
    "MaxAttempts" integer NOT NULL,
    "NextRetryAt" timestamp with time zone,
    "LastAttemptAt" timestamp with time zone,
    "LastError" character varying(4000),
    CONSTRAINT "PK_RetrySchedules" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RetrySchedules_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Worktrees" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "RepoPath" character varying(1000) NOT NULL,
    "Path" character varying(1000) NOT NULL,
    "Branch" character varying(500) NOT NULL,
    "BaseRef" character varying(500) NOT NULL,
    "Status" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "LastTouchedAt" timestamp with time zone NOT NULL,
    "RemovedAt" timestamp with time zone,
    CONSTRAINT "PK_Worktrees" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Worktrees_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "RunAttempts" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "AgentSessionId" uuid,
    "WorktreeId" uuid,
    "BoardWorkflowDefinitionId" uuid,
    "AttemptNumber" integer NOT NULL,
    "Phase" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone NOT NULL,
    "LastEventAt" timestamp with time zone NOT NULL,
    "PhaseStartedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    "PhaseDurationsJson" jsonb NOT NULL,
    "Prompt" text NOT NULL,
    "ErrorDetails" character varying(4000),
    "ExitCode" integer,
    CONSTRAINT "PK_RunAttempts" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RunAttempts_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_RunAttempts_BoardWorkflowDefinitions_BoardWorkflowDefinitio~" FOREIGN KEY ("BoardWorkflowDefinitionId") REFERENCES "BoardWorkflowDefinitions" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_RunAttempts_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_RunAttempts_Worktrees_WorktreeId" FOREIGN KEY ("WorktreeId") REFERENCES "Worktrees" ("Id") ON DELETE SET NULL
);

CREATE TABLE "TokenUsages" (
    "Id" uuid NOT NULL,
    "RunAttemptId" uuid NOT NULL,
    "TokensIn" bigint NOT NULL,
    "TokensOut" bigint NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "ModelName" character varying(200) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_TokenUsages" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TokenUsages_RunAttempts_RunAttemptId" FOREIGN KEY ("RunAttemptId") REFERENCES "RunAttempts" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentSessions_CardId" ON "AgentSessions" ("CardId");

CREATE INDEX "IX_AgentSessions_CardId_Status" ON "AgentSessions" ("CardId", "Status");

CREATE INDEX "IX_AgentSessions_WorktreeId" ON "AgentSessions" ("WorktreeId");

CREATE UNIQUE INDEX "IX_BoardColumns_BoardId_ColumnOrder" ON "BoardColumns" ("BoardId", "ColumnOrder");

CREATE UNIQUE INDEX "IX_BoardColumns_BoardId_StateKey" ON "BoardColumns" ("BoardId", "StateKey");

CREATE INDEX "IX_Boards_ProjectId" ON "Boards" ("ProjectId");

CREATE UNIQUE INDEX "IX_Boards_ProjectId_Name" ON "Boards" ("ProjectId", "Name");

CREATE INDEX "IX_BoardWorkflowDefinitions_BoardId_IsActive" ON "BoardWorkflowDefinitions" ("BoardId", "IsActive");

CREATE UNIQUE INDEX "IX_BoardWorkflowDefinitions_BoardId_Version" ON "BoardWorkflowDefinitions" ("BoardId", "Version");

CREATE INDEX "IX_Cards_BoardColumnId" ON "Cards" ("BoardColumnId");

CREATE INDEX "IX_Cards_BoardId" ON "Cards" ("BoardId");

CREATE UNIQUE INDEX "IX_Cards_BoardId_Identifier" ON "Cards" ("BoardId", "Identifier");

CREATE INDEX "IX_Cards_BoardId_Status" ON "Cards" ("BoardId", "Status");

CREATE INDEX "IX_Cards_CurrentWorktreeId" ON "Cards" ("CurrentWorktreeId");

CREATE INDEX "IX_Cards_OwnerSessionId" ON "Cards" ("OwnerSessionId");

CREATE UNIQUE INDEX "IX_ExternalIssueRefs_CardId" ON "ExternalIssueRefs" ("CardId");

CREATE UNIQUE INDEX "IX_ExternalIssueRefs_TrackerKind_ExternalId" ON "ExternalIssueRefs" ("TrackerKind", "ExternalId");

CREATE UNIQUE INDEX "IX_RetrySchedules_CardId" ON "RetrySchedules" ("CardId");

CREATE INDEX "IX_RetrySchedules_NextRetryAt" ON "RetrySchedules" ("NextRetryAt");

CREATE INDEX "IX_RunAttempts_AgentSessionId" ON "RunAttempts" ("AgentSessionId");

CREATE INDEX "IX_RunAttempts_BoardWorkflowDefinitionId" ON "RunAttempts" ("BoardWorkflowDefinitionId");

CREATE INDEX "IX_RunAttempts_CardId" ON "RunAttempts" ("CardId");

CREATE UNIQUE INDEX "IX_RunAttempts_CardId_AttemptNumber" ON "RunAttempts" ("CardId", "AttemptNumber");

CREATE INDEX "IX_RunAttempts_WorktreeId" ON "RunAttempts" ("WorktreeId");

CREATE UNIQUE INDEX "IX_TokenUsages_RunAttemptId" ON "TokenUsages" ("RunAttemptId");

CREATE INDEX "IX_Worktrees_Branch" ON "Worktrees" ("Branch");

CREATE INDEX "IX_Worktrees_CardId" ON "Worktrees" ("CardId");

CREATE UNIQUE INDEX "IX_Worktrees_Path" ON "Worktrees" ("Path");

CREATE INDEX "IX_Worktrees_Status_LastTouchedAt" ON "Worktrees" ("Status", "LastTouchedAt");

ALTER TABLE "AgentSessions" ADD CONSTRAINT "FK_AgentSessions_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE;

ALTER TABLE "AgentSessions" ADD CONSTRAINT "FK_AgentSessions_Worktrees_WorktreeId" FOREIGN KEY ("WorktreeId") REFERENCES "Worktrees" ("Id") ON DELETE SET NULL;

ALTER TABLE "Cards" ADD CONSTRAINT "FK_Cards_Worktrees_CurrentWorktreeId" FOREIGN KEY ("CurrentWorktreeId") REFERENCES "Worktrees" ("Id") ON DELETE SET NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260515221448_KanbanInitial', '9.0.21');

ALTER TABLE "Cards" ADD "ActiveWorkflowRunId" uuid;

ALTER TABLE "Cards" ADD "AgentQueuePosition" integer;

ALTER TABLE "Cards" ADD "AssignedAgentId" uuid;

CREATE TABLE "Agents" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Slug" character varying(120) NOT NULL,
    "WorkingDirectory" character varying(1000) NOT NULL,
    "Details" character varying(4000) NOT NULL,
    "DefaultWorkflowTemplateId" uuid,
    "AssignmentPolicy" integer NOT NULL,
    "Status" integer NOT NULL,
    "PersistentSessionId" character varying(200),
    "CurrentCardId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Agents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Agents_Cards_CurrentCardId" FOREIGN KEY ("CurrentCardId") REFERENCES "Cards" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_Agents_WorkflowTemplates_DefaultWorkflowTemplateId" FOREIGN KEY ("DefaultWorkflowTemplateId") REFERENCES "WorkflowTemplates" ("Id") ON DELETE SET NULL
);

CREATE TABLE "CardWorkflowRuns" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "WorkflowTemplateId" uuid,
    "WorkflowName" character varying(200) NOT NULL,
    "WorkflowDefinitionSnapshot" text NOT NULL,
    "Status" integer NOT NULL,
    "CurrentStageId" uuid,
    "FailureReason" character varying(4000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_CardWorkflowRuns" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardWorkflowRuns_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardWorkflowRuns_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_CardWorkflowRuns_WorkflowTemplates_WorkflowTemplateId" FOREIGN KEY ("WorkflowTemplateId") REFERENCES "WorkflowTemplates" ("Id") ON DELETE SET NULL
);

CREATE TABLE "CardWorkflowStages" (
    "Id" uuid NOT NULL,
    "CardWorkflowRunId" uuid NOT NULL,
    "StageOrder" integer NOT NULL,
    "Name" character varying(200) NOT NULL,
    "ExecutorType" character varying(100) NOT NULL,
    "ModelName" character varying(200),
    "GateRequired" boolean NOT NULL,
    "SystemPrompt" character varying(4000),
    "Status" integer NOT NULL,
    "ResultSummary" character varying(4000),
    "FailureReason" character varying(4000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_CardWorkflowStages" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardWorkflowStages_CardWorkflowRuns_CardWorkflowRunId" FOREIGN KEY ("CardWorkflowRunId") REFERENCES "CardWorkflowRuns" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_Cards_ActiveWorkflowRunId" ON "Cards" ("ActiveWorkflowRunId");

CREATE INDEX "IX_Cards_AssignedAgentId" ON "Cards" ("AssignedAgentId");

CREATE INDEX "IX_Cards_AssignedAgentId_AgentQueuePosition" ON "Cards" ("AssignedAgentId", "AgentQueuePosition");

CREATE INDEX "IX_Agents_CurrentCardId" ON "Agents" ("CurrentCardId");

CREATE INDEX "IX_Agents_DefaultWorkflowTemplateId" ON "Agents" ("DefaultWorkflowTemplateId");

CREATE UNIQUE INDEX "IX_Agents_Slug" ON "Agents" ("Slug");

CREATE INDEX "IX_Agents_Status" ON "Agents" ("Status");

CREATE INDEX "IX_CardWorkflowRuns_AgentId" ON "CardWorkflowRuns" ("AgentId");

CREATE INDEX "IX_CardWorkflowRuns_CardId" ON "CardWorkflowRuns" ("CardId");

CREATE UNIQUE INDEX "IX_CardWorkflowRuns_CardId_Id" ON "CardWorkflowRuns" ("CardId", "Id");

CREATE INDEX "IX_CardWorkflowRuns_CardId_Status" ON "CardWorkflowRuns" ("CardId", "Status");

CREATE INDEX "IX_CardWorkflowRuns_CurrentStageId" ON "CardWorkflowRuns" ("CurrentStageId");

CREATE INDEX "IX_CardWorkflowRuns_WorkflowTemplateId" ON "CardWorkflowRuns" ("WorkflowTemplateId");

CREATE UNIQUE INDEX "IX_CardWorkflowStages_RunId_Id" ON "CardWorkflowStages" ("CardWorkflowRunId", "Id");

CREATE UNIQUE INDEX "IX_CardWorkflowStages_RunId_StageOrder" ON "CardWorkflowStages" ("CardWorkflowRunId", "StageOrder");

ALTER TABLE "Cards" ADD CONSTRAINT "FK_Cards_Agents_AssignedAgentId" FOREIGN KEY ("AssignedAgentId") REFERENCES "Agents" ("Id") ON DELETE SET NULL;

ALTER TABLE "Cards" ADD CONSTRAINT "FK_Cards_CardWorkflowRuns_ActiveWorkflowRunId" FOREIGN KEY ("ActiveWorkflowRunId") REFERENCES "CardWorkflowRuns" ("Id") ON DELETE SET NULL;

ALTER TABLE "Cards"
ADD CONSTRAINT "FK_Cards_CardWorkflowRuns_Id_ActiveWorkflowRunId"
FOREIGN KEY ("Id", "ActiveWorkflowRunId")
REFERENCES "CardWorkflowRuns" ("CardId", "Id")
ON DELETE SET NULL ("ActiveWorkflowRunId");

ALTER TABLE "CardWorkflowRuns" ADD CONSTRAINT "FK_CardWorkflowRuns_CardWorkflowStages_CurrentStageId" FOREIGN KEY ("CurrentStageId") REFERENCES "CardWorkflowStages" ("Id") ON DELETE SET NULL;

ALTER TABLE "CardWorkflowRuns"
ADD CONSTRAINT "FK_CardWorkflowRuns_CardWorkflowStages_Id_CurrentStageId"
FOREIGN KEY ("Id", "CurrentStageId")
REFERENCES "CardWorkflowStages" ("CardWorkflowRunId", "Id")
ON DELETE SET NULL ("CurrentStageId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260518102948_AgentQueuesFoundation', '9.0.21');

CREATE TABLE "ArtifactSectionReviews" (
    "Id" uuid NOT NULL,
    "StageExecutionId" uuid NOT NULL,
    "SectionPath" character varying(1000) NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "ReviewedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ArtifactSectionReviews" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ArtifactSectionReviews_StageExecutions_StageExecutionId" FOREIGN KEY ("StageExecutionId") REFERENCES "StageExecutions" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_ArtifactSectionReviews_StageExecutionId" ON "ArtifactSectionReviews" ("StageExecutionId");

CREATE UNIQUE INDEX "IX_ArtifactSectionReviews_StageExecutionId_SectionPath" ON "ArtifactSectionReviews" ("StageExecutionId", "SectionPath");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260522220613_AddArtifactSectionReviews', '9.0.21');

ALTER TABLE "Agents" ADD "BoardId" uuid;

CREATE INDEX "IX_Agents_BoardId" ON "Agents" ("BoardId");

ALTER TABLE "Agents" ADD CONSTRAINT "FK_Agents_Boards_BoardId" FOREIGN KEY ("BoardId") REFERENCES "Boards" ("Id") ON DELETE SET NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260604205738_AddAgentBoard', '9.0.21');

ALTER TABLE "AgentSessions" ALTER COLUMN "CardId" DROP NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260610213735_MakeAgentSessionCardIdNullable', '9.0.21');

CREATE TABLE "TranscriptEntries" (
    "Id" uuid NOT NULL,
    "AgentSessionId" uuid NOT NULL,
    "Sequence" bigint NOT NULL,
    "Kind" character varying(40) NOT NULL,
    "Uuid" character varying(64),
    "ParentUuid" character varying(64),
    "Timestamp" timestamp with time zone,
    "Role" character varying(40),
    "Text" text,
    "ToolName" character varying(200),
    "ToolInput" text,
    "ToolUseId" character varying(120),
    "ToolIsError" boolean,
    "StopReason" character varying(60),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_TranscriptEntries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TranscriptEntries_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_TranscriptEntries_AgentSessionId_Sequence" ON "TranscriptEntries" ("AgentSessionId", "Sequence");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260612185721_AddTranscriptEntries', '9.0.21');

CREATE TABLE "SessionQueuedMessages" (
    "Id" uuid NOT NULL,
    "AgentSessionId" uuid NOT NULL,
    "Body" text NOT NULL,
    "Status" integer NOT NULL,
    "Sequence" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "SentAt" timestamp with time zone,
    "CanceledAt" timestamp with time zone,
    CONSTRAINT "PK_SessionQueuedMessages" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_SessionQueuedMessages_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_SessionQueuedMessages_AgentSessionId_Status_Sequence" ON "SessionQueuedMessages" ("AgentSessionId", "Status", "Sequence");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260619192234_AddSessionQueuedMessages', '9.0.21');

CREATE TABLE "ChatChannels" (
    "Id" uuid NOT NULL,
    "Provider" character varying(50) NOT NULL,
    "ExternalId" character varying(200) NOT NULL,
    "Kind" integer NOT NULL,
    "Title" character varying(500),
    "AgentId" uuid,
    "Enabled" boolean NOT NULL,
    "ReplyHandle" character varying(500),
    "LastChannelMessageId" text,
    "LastMessageAt" timestamp with time zone,
    "LastMessagePreview" character varying(500),
    "LastAuthor" character varying(200),
    "MessageCount" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ChatChannels" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ChatChannels_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE SET NULL
);

CREATE INDEX "IX_ChatChannels_AgentId" ON "ChatChannels" ("AgentId");

CREATE UNIQUE INDEX "IX_ChatChannels_Provider_ExternalId" ON "ChatChannels" ("Provider", "ExternalId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260705200302_AddChatChannels', '9.0.21');

ALTER TABLE "Agents" ADD "AlwaysOn" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "Agents" ADD "RemoteControlEnabled" boolean NOT NULL DEFAULT FALSE;

CREATE TABLE "AgentIncidents" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "SessionId" uuid,
    "Kind" integer NOT NULL,
    "Severity" integer NOT NULL,
    "Message" character varying(4000) NOT NULL,
    "ExitCode" integer,
    "FailureReason" character varying(4000),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentIncidents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentIncidents_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentSupervisionStates" (
    "AgentId" uuid NOT NULL,
    "Suspended" boolean NOT NULL,
    "ConsecutiveFailures" integer NOT NULL,
    "NextRestartAt" timestamp with time zone,
    "LastAttemptAt" timestamp with time zone,
    "LastEscalationTier" integer NOT NULL,
    "LastHealthyAt" timestamp with time zone,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentSupervisionStates" PRIMARY KEY ("AgentId"),
    CONSTRAINT "FK_AgentSupervisionStates_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentIncidents_AgentId_CreatedAt" ON "AgentIncidents" ("AgentId", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260720194858_AddAgentSupervision', '9.0.21');

ALTER TABLE "ChatChannels" ADD "AlertMinSeverity" integer;

CREATE TABLE "Alerts" (
    "Id" uuid NOT NULL,
    "Severity" integer NOT NULL,
    "Source" character varying(50) NOT NULL,
    "AgentId" uuid,
    "SessionId" uuid,
    "Title" character varying(500) NOT NULL,
    "Detail" character varying(4000),
    "DedupKey" character varying(500) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "RoutedAt" timestamp with time zone,
    "SuppressedCount" integer NOT NULL,
    CONSTRAINT "PK_Alerts" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_Alerts_CreatedAt" ON "Alerts" ("CreatedAt");

CREATE INDEX "IX_Alerts_DedupKey_CreatedAt" ON "Alerts" ("DedupKey", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260720202610_AddAlerting', '9.0.21');

ALTER TABLE "Agents" ADD "SystemPromptAppend" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260722100000_AddAgentSystemPromptAppend', '9.0.21');

ALTER TABLE "AgentSessions" ADD "CompactionRecoveryWatermark" bigint;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260722110000_AddCompactionRecoveryWatermark', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "Origin" integer NOT NULL DEFAULT 0;

ALTER TABLE "SessionQueuedMessages" ADD "ConversationKey" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260722120000_AddQueuedMessageOrigin', '9.0.21');

CREATE TABLE "FileReviewStates" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "Path" character varying(1024) NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "Level" integer NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_FileReviewStates" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_FileReviewStates_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewThreads" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "Path" character varying(1024) NOT NULL,
    "Line" integer NOT NULL,
    "Snippet" character varying(2000),
    "Status" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewThreads" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewThreads_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewComments" (
    "Id" uuid NOT NULL,
    "ThreadId" uuid NOT NULL,
    "Author" integer NOT NULL,
    "Body" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewComments" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewComments_ReviewThreads_ThreadId" FOREIGN KEY ("ThreadId") REFERENCES "ReviewThreads" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_FileReviewStates_AgentId_Path" ON "FileReviewStates" ("AgentId", "Path");

CREATE INDEX "IX_ReviewThreads_AgentId_Status" ON "ReviewThreads" ("AgentId", "Status");

CREATE INDEX "IX_ReviewThreads_AgentId_Path" ON "ReviewThreads" ("AgentId", "Path");

CREATE INDEX "IX_ReviewComments_ThreadId_CreatedAt" ON "ReviewComments" ("ThreadId", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260729120000_AddFileReviewAndThreads', '9.0.21');

ALTER TABLE "TranscriptEntries" ADD "ApiCallId" character varying(120);

ALTER TABLE "TranscriptEntries" ADD "InputTokens" integer;

ALTER TABLE "TranscriptEntries" ADD "OutputTokens" integer;

ALTER TABLE "TranscriptEntries" ADD "CacheReadTokens" integer;

ALTER TABLE "TranscriptEntries" ADD "CacheCreationTokens" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260730080000_AddTranscriptTokenUsage', '9.0.21');

ALTER TABLE "Agents" ADD "ModelFamily" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260731210000_AddAgentModelFamily', '9.0.21');

ALTER TABLE "Agents" RENAME COLUMN "ModelFamily" TO "ModelLevel";

UPDATE "Agents" SET "ModelLevel" = CASE "ModelLevel"
    WHEN 0 THEN 1  -- Opus   -> High
    WHEN 1 THEN 2  -- Sonnet -> Medium
    WHEN 2 THEN 0  -- Fable  -> Frontier
    WHEN 3 THEN 3  -- Haiku  -> Low
    ELSE 1 END;

ALTER TABLE "Agents" ALTER COLUMN "ModelLevel" TYPE integer;
ALTER TABLE "Agents" ALTER COLUMN "ModelLevel" SET DEFAULT 1;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260731220000_RenameModelFamilyToLevel', '9.0.21');

CREATE TABLE "AgentReviewCheckpoints" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "CommitSha" character varying(64),
    "Reason" character varying(500) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentReviewCheckpoints" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentReviewCheckpoints_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentReviewCheckpoints_AgentId_CreatedAt" ON "AgentReviewCheckpoints" ("AgentId", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260803153803_AddAgentReviewCheckpoints', '9.0.21');

CREATE TABLE "AgentTasks" (
    "Id" uuid NOT NULL,
    "RootTaskId" uuid NOT NULL,
    "ParentTaskId" uuid,
    "ParentSessionId" uuid,
    "Depth" integer NOT NULL,
    "Title" character varying(300) NOT NULL,
    "Goal" character varying(20000) NOT NULL,
    "Kind" integer NOT NULL,
    "Role" integer NOT NULL,
    "ModelLevel" integer NOT NULL,
    "EscalatedFrom" integer,
    "Attempt" integer NOT NULL,
    "MaxAttempts" integer NOT NULL,
    "Workspace" integer NOT NULL DEFAULT 0,
    "WorkingDirectory" character varying(1000) NOT NULL,
    "RepoPath" character varying(1000),
    "WorktreeId" uuid,
    "MergeTargetRef" character varying(300),
    "ScopeGlob" character varying(1000),
    "AgentId" uuid,
    "AgentSessionId" uuid,
    "Ephemeral" boolean NOT NULL,
    "Status" integer NOT NULL,
    "ReplyTo" integer NOT NULL,
    "Result" text,
    "ResultFilePath" character varying(1000),
    "FailureReason" character varying(4000),
    "ConcurrencyToken" uuid NOT NULL,
    "TokenHash" character varying(128),
    "CreatedAt" timestamp with time zone NOT NULL,
    "DispatchedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    "TokensIn" bigint NOT NULL,
    "TokensOut" bigint NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    CONSTRAINT "PK_AgentTasks" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTasks_AgentTasks_ParentTaskId" FOREIGN KEY ("ParentTaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "AgentTaskEvents" (
    "Id" uuid NOT NULL,
    "AgentTaskId" uuid NOT NULL,
    "Type" integer NOT NULL,
    "ModelLevel" integer,
    "Detail" character varying(4000) NOT NULL,
    "At" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTaskEvents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskEvents_AgentTasks_AgentTaskId" FOREIGN KEY ("AgentTaskId") REFERENCES "AgentTasks" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentTaskEvents_AgentTaskId_At" ON "AgentTaskEvents" ("AgentTaskId", "At");

CREATE INDEX "IX_AgentTasks_AgentSessionId" ON "AgentTasks" ("AgentSessionId");

CREATE INDEX "IX_AgentTasks_ParentTaskId" ON "AgentTasks" ("ParentTaskId");

CREATE INDEX "IX_AgentTasks_RootTaskId_CreatedAt" ON "AgentTasks" ("RootTaskId", "CreatedAt");

CREATE INDEX "IX_AgentTasks_Status" ON "AgentTasks" ("Status");

CREATE INDEX "IX_AgentTasks_TokenHash" ON "AgentTasks" ("TokenHash");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260806220756_AddAgentTasks', '9.0.21');

ALTER TABLE "AgentTasks" ADD "AgentName" character varying(200);

ALTER TABLE "AgentTasks" ADD "WorktreeBranch" character varying(300);

ALTER TABLE "AgentTasks" ADD "WorktreePath" character varying(1000);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260807204634_AddAgentTaskWorktreeAndAgentName', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DenyDirectEdits" boolean;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260808005313_AddAgentTaskDenyDirectEdits', '9.0.21');

ALTER TABLE "Agents" ADD "IsPoolDelegate" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "Agents" ADD "PoolIdleSince" timestamp with time zone;

ALTER TABLE "Agents" ADD "PoolReservedForRootTaskId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260808033238_AddAgentPoolFields', '9.0.21');

CREATE TABLE "FileSectionReviews" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "Path" character varying(1024) NOT NULL,
    "SectionKey" character varying(300) NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_FileSectionReviews" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_FileSectionReviews_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_FileSectionReviews_AgentId_Path_SectionKey" ON "FileSectionReviews" ("AgentId", "Path", "SectionKey");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260808053522_AddFileSectionReviews', '9.0.21');

ALTER TABLE "AgentSessions" ADD "DelegationTokenHash" character varying(64);

ALTER TABLE "Agents" ALTER COLUMN "ModelLevel" DROP DEFAULT;

CREATE INDEX "IX_AgentSessions_DelegationTokenHash" ON "AgentSessions" ("DelegationTokenHash");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260809214641_SessionDelegationTokenAndAgentModelLevelFix', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CacheCreationTokens" bigint NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "CacheReadTokens" bigint NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "CostPricingVersion" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260810201117_AddAgentTaskCacheTokensAndPricingVersion', '9.0.21');

ALTER TABLE "AgentSessions" ADD "EffectiveModelId" character varying(500);

ALTER TABLE "AgentSessions" ADD "TuiProfileRevisionId" uuid;

ALTER TABLE "Agents" ADD "ModelId" character varying(500);

ALTER TABLE "Agents" ADD "TuiProfileId" uuid;

CREATE TABLE "AgentTuiModels" (
    "Id" uuid NOT NULL,
    "ProfileId" uuid NOT NULL,
    "Identifier" character varying(500) NOT NULL,
    "DisplayName" character varying(200) NOT NULL,
    "Family" character varying(200),
    "Source" integer NOT NULL,
    "Availability" integer NOT NULL,
    "DiscoveredAt" timestamp with time zone,
    "RunnerVersion" character varying(200),
    "IsSuggestedDefault" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTuiModels" PRIMARY KEY ("Id")
);

CREATE TABLE "AgentTuiProfileRevisions" (
    "Id" uuid NOT NULL,
    "ProfileId" uuid NOT NULL,
    "RevisionNumber" integer NOT NULL,
    "Executable" character varying(2000) NOT NULL,
    "ArgumentsJson" jsonb NOT NULL,
    "DiscoveryArgumentsJson" jsonb NOT NULL,
    "VersionArgumentsJson" jsonb NOT NULL,
    "WorkingDirectory" character varying(1000),
    "AuthenticationMode" integer NOT NULL,
    "NonSecretEnvironmentJson" jsonb NOT NULL,
    "SecretEnvironmentNamesJson" jsonb NOT NULL,
    "ModelArgumentName" character varying(100),
    "Guidance" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTuiProfileRevisions" PRIMARY KEY ("Id"),
    CONSTRAINT "AK_AgentTuiProfileRevisions_ProfileId_Id" UNIQUE ("ProfileId", "Id"),
    CONSTRAINT "CK_AgentTuiProfileRevisions_RevisionNumber_Positive" CHECK ("RevisionNumber" > 0)
);

CREATE TABLE "AgentTuiProfiles" (
    "Id" uuid NOT NULL,
    "DisplayName" character varying(200) NOT NULL,
    "Kind" integer NOT NULL,
    "IsEnabled" boolean NOT NULL,
    "IsDefault" boolean NOT NULL,
    "Source" integer NOT NULL,
    "SourceDefinitionName" character varying(200),
    "ActiveRevisionId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTuiProfiles" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTuiProfiles_AgentTuiProfileRevisions_Id_ActiveRevision~" FOREIGN KEY ("Id", "ActiveRevisionId") REFERENCES "AgentTuiProfileRevisions" ("ProfileId", "Id")
);

CREATE TABLE "AgentTuiSecrets" (
    "Id" uuid NOT NULL,
    "ProfileId" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Ciphertext" text NOT NULL,
    "ProtectionVersion" character varying(100) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTuiSecrets" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTuiSecrets_AgentTuiProfiles_ProfileId" FOREIGN KEY ("ProfileId") REFERENCES "AgentTuiProfiles" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentTuiValidationRuns" (
    "Id" uuid NOT NULL,
    "ProfileId" uuid NOT NULL,
    "ProfileRevisionId" uuid NOT NULL,
    "Operation" character varying(50) NOT NULL,
    "Status" integer NOT NULL,
    "ResultsJson" jsonb NOT NULL,
    "CapabilitiesJson" jsonb NOT NULL,
    "RunnerVersion" character varying(200),
    "Summary" character varying(4000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_AgentTuiValidationRuns" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTuiValidationRuns_AgentTuiProfileRevisions_ProfileId_P~" FOREIGN KEY ("ProfileId", "ProfileRevisionId") REFERENCES "AgentTuiProfileRevisions" ("ProfileId", "Id"),
    CONSTRAINT "FK_AgentTuiValidationRuns_AgentTuiProfiles_ProfileId" FOREIGN KEY ("ProfileId") REFERENCES "AgentTuiProfiles" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentSessions_TuiProfileRevisionId" ON "AgentSessions" ("TuiProfileRevisionId");

CREATE INDEX "IX_Agents_TuiProfileId" ON "Agents" ("TuiProfileId");

CREATE UNIQUE INDEX "IX_AgentTuiModels_ProfileId_Identifier" ON "AgentTuiModels" ("ProfileId", "Identifier");

CREATE UNIQUE INDEX "IX_AgentTuiProfileRevisions_ProfileId_RevisionNumber" ON "AgentTuiProfileRevisions" ("ProfileId", "RevisionNumber");

CREATE UNIQUE INDEX "IX_AgentTuiProfiles_DisplayName" ON "AgentTuiProfiles" ("DisplayName");

CREATE INDEX "IX_AgentTuiProfiles_Id_ActiveRevisionId" ON "AgentTuiProfiles" ("Id", "ActiveRevisionId");

CREATE UNIQUE INDEX "IX_AgentTuiSecrets_ProfileId_Name" ON "AgentTuiSecrets" ("ProfileId", "Name");

CREATE INDEX "IX_AgentTuiValidationRuns_ProfileId_CreatedAt" ON "AgentTuiValidationRuns" ("ProfileId", "CreatedAt");

CREATE INDEX "IX_AgentTuiValidationRuns_ProfileId_ProfileRevisionId" ON "AgentTuiValidationRuns" ("ProfileId", "ProfileRevisionId");

ALTER TABLE "Agents" ADD CONSTRAINT "FK_Agents_AgentTuiProfiles_TuiProfileId" FOREIGN KEY ("TuiProfileId") REFERENCES "AgentTuiProfiles" ("Id") ON DELETE RESTRICT;

ALTER TABLE "AgentSessions" ADD CONSTRAINT "FK_AgentSessions_AgentTuiProfileRevisions_TuiProfileRevisionId" FOREIGN KEY ("TuiProfileRevisionId") REFERENCES "AgentTuiProfileRevisions" ("Id") ON DELETE RESTRICT;

ALTER TABLE "AgentTuiModels" ADD CONSTRAINT "FK_AgentTuiModels_AgentTuiProfiles_ProfileId" FOREIGN KEY ("ProfileId") REFERENCES "AgentTuiProfiles" ("Id") ON DELETE CASCADE;

ALTER TABLE "AgentTuiProfileRevisions" ADD CONSTRAINT "FK_AgentTuiProfileRevisions_AgentTuiProfiles_ProfileId" FOREIGN KEY ("ProfileId") REFERENCES "AgentTuiProfiles" ("Id") ON DELETE CASCADE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260812171740_AddAgentTuiProfiles', '9.0.21');

ALTER TABLE "AgentTuiProfileRevisions" ALTER COLUMN "Guidance" TYPE character varying(4000);

ALTER TABLE "AgentTuiProfiles" ADD CONSTRAINT "CK_AgentTuiProfiles_Kind_Valid" CHECK ("Kind" IN (0, 1, 2, 3));

ALTER TABLE "AgentTuiProfileRevisions" ADD CONSTRAINT "CK_AgentTuiProfileRevisions_AuthenticationMode_Valid" CHECK ("AuthenticationMode" IN (0, 1));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260812222215_EnforceAgentTuiProfileEnums', '9.0.21');

ALTER TABLE "Cards" ALTER COLUMN "TerminalReason" TYPE text;

ALTER TABLE "Cards" ALTER COLUMN "Description" TYPE text;

ALTER TABLE "Cards" ADD "ArchivedAt" timestamp with time zone;

ALTER TABLE "Cards" ADD "ArchivedBy" character varying(200);

ALTER TABLE "Cards" ADD "ArchivedReason" text;

ALTER TABLE "Cards" ADD "RevisionCount" integer NOT NULL DEFAULT 0;

CREATE TABLE "CardRevisions" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "RevisionNumber" integer NOT NULL,
    "Kind" integer NOT NULL,
    "Title" character varying(300),
    "Description" text,
    "Priority" integer,
    "LabelsJson" jsonb,
    "FromColumnId" uuid,
    "ToColumnId" uuid,
    "FromStatus" integer,
    "ToStatus" integer,
    "Reason" text,
    "EditedBy" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardRevisions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardRevisions_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_CardRevisions_CardId_RevisionNumber" ON "CardRevisions" ("CardId", "RevisionNumber");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260814152152_AddCardRevisionsAndArchive', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CheckCount" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "ExpectedDurationMinutes" integer NOT NULL DEFAULT 10;

ALTER TABLE "AgentTasks" ADD "NextCheckAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260816142301_AddAgentTaskCheckSchedule', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "DeliveryAttempts" integer NOT NULL DEFAULT 0;

ALTER TABLE "SessionQueuedMessages" ADD "LastDeliveryBaselineSequence" bigint;

ALTER TABLE "SessionQueuedMessages" ADD "LastDeliveryStartedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260816154614_AddQueuedMessageDeliveryAttempts', '9.0.21');

ALTER TABLE "Agents" ADD "ReplyStyle" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260817080706_AddAgentReplyStyle', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "ChannelReplySettledAt" timestamp with time zone;

UPDATE "SessionQueuedMessages"
SET "ChannelReplySettledAt" = "CreatedAt"
WHERE "Origin" = 1 AND "ChannelReplySettledAt" IS NULL;

CREATE INDEX "IX_SessionQueuedMessages_OpenChannelCorrelations" ON "SessionQueuedMessages" ("Origin", "Status") WHERE "ChannelReplySettledAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260817101850_AddChannelReplySettledAt', '9.0.21');

ALTER TABLE "AgentSessions" ADD "ComposedBundleStamp" character varying(2000);

CREATE TABLE "AgentBundleAttachments" (
    "AgentId" uuid NOT NULL,
    "BundleKey" character varying(100) NOT NULL,
    "Position" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentBundleAttachments" PRIMARY KEY ("AgentId", "BundleKey"),
    CONSTRAINT "FK_AgentBundleAttachments_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260817122747_AddAgentBundleAttachments', '9.0.21');

ALTER TABLE "TranscriptEntries" ADD "ApiErrorClass" character varying(60);

ALTER TABLE "TranscriptEntries" ADD "ApiErrorStatus" integer;

ALTER TABLE "TranscriptEntries" ADD "IsApiError" boolean;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260817181943_AddTranscriptApiErrorFields', '9.0.21');

ALTER TABLE "AgentTuiProfiles" DROP CONSTRAINT "CK_AgentTuiProfiles_Kind_Valid";

ALTER TABLE "AgentTuiProfiles" ADD CONSTRAINT "CK_AgentTuiProfiles_Kind_Valid" CHECK ("Kind" IN (0, 1, 2, 3, 4));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260817215500_AllowGrokAgentKind', '9.0.21');

ALTER TABLE "AgentTasks" ADD "AgentKind" integer NOT NULL DEFAULT 1;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260818114401_AddAgentTaskAgentKind', '9.0.21');

ALTER TABLE "Agents" ADD "Kind" integer NOT NULL DEFAULT 1;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260818122934_AddAgentKind', '9.0.21');

ALTER TABLE "CardRevisions" ADD "CompletedAt" timestamp with time zone;

ALTER TABLE "CardRevisions" ADD "TerminalReason" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260818205949_AddCardReopenRevisionFields', '9.0.21');

ALTER TABLE "Agents" ADD "AutoCompactContextPercent" integer;

ALTER TABLE "Agents" ADD "AutoCompactEnabled" boolean;

ALTER TABLE "Agents" ADD "AutoCompactIdleMinutes" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260819061029_AddAgentAutoCompactOverrides', '9.0.21');

ALTER TABLE "TranscriptEntries" ADD "Model" character varying(200);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260819120000_AddTranscriptModel', '9.0.21');

ALTER TABLE "Cards" ADD "AutoDispatchHeldAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260819193854_AddCardAutoDispatchHeldAt', '9.0.21');

CREATE TABLE "ApiErrorRecoveries" (
    "Id" uuid NOT NULL,
    "AgentSessionId" uuid NOT NULL,
    "StubSequence" bigint NOT NULL,
    "StubUuid" character varying(64),
    "Classification" integer NOT NULL,
    "ApiErrorClass" character varying(60),
    "ApiErrorStatus" integer,
    "DetectedAt" timestamp with time zone NOT NULL,
    "AttemptCount" integer NOT NULL,
    "NextAttemptAt" timestamp with time zone,
    "ResolvedAt" timestamp with time zone,
    "ResolvedReason" character varying(80),
    "LastEnqueuedAt" timestamp with time zone,
    CONSTRAINT "PK_ApiErrorRecoveries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ApiErrorRecoveries_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_TranscriptEntries_IsApiError" ON "TranscriptEntries" ("IsApiError") WHERE "IsApiError" = true;

CREATE UNIQUE INDEX "IX_ApiErrorRecoveries_AgentSessionId_StubSequence" ON "ApiErrorRecoveries" ("AgentSessionId", "StubSequence");

CREATE INDEX "IX_ApiErrorRecoveries_NextAttemptAt" ON "ApiErrorRecoveries" ("NextAttemptAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260820003720_AddApiErrorRecovery', '9.0.21');

CREATE TABLE "ApiKeys" (
    "Id" uuid NOT NULL,
    "Name" character varying(128) NOT NULL,
    "ProjectId" uuid,
    "Ciphertext" text NOT NULL,
    "ProtectionVersion" character varying(100) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ApiKeys" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ApiKeys_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_ApiKeys_Name_Global" ON "ApiKeys" ("Name") WHERE "ProjectId" IS NULL;

CREATE UNIQUE INDEX "IX_ApiKeys_ProjectId_Name" ON "ApiKeys" ("ProjectId", "Name") WHERE "ProjectId" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260820175717_AddApiKeys', '9.0.21');

ALTER TABLE "Agents" ADD "LaunchEnvJson" jsonb NOT NULL DEFAULT '{}';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260820181715_AddAgentLaunchEnv', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ProjectId" uuid;

CREATE INDEX "IX_AgentTasks_ProjectId" ON "AgentTasks" ("ProjectId");

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE SET NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260821182600_AddAgentTaskProjectScope', '9.0.21');

ALTER TABLE "AgentTasks" ADD "RecoveredAt" timestamp with time zone;

UPDATE "AgentTasks" SET "RecoveredAt" = "CompletedAt" WHERE "Result" LIKE 'Recovered from an unbound session%';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260821201401_AddAgentTaskRecoveredAt', '9.0.21');

ALTER TABLE "Agents" ADD "PoolProjectId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260821203226_AddAgentPoolProjectScope', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "ContentDigest" text;

ALTER TABLE "SessionQueuedMessages" ADD "NoteHeader" text;

ALTER TABLE "SessionQueuedMessages" ADD "SourceTaskId" uuid;

ALTER TABLE "AgentTasks" ADD "LastPolledResultAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "LastPolledResultHash" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260822021413_AddPolledCompletionNoteShrink', '9.0.21');

UPDATE "Agents" a
SET    "Kind" = p."Kind"
FROM   "AgentTuiProfiles" p
WHERE  p."Id" = a."TuiProfileId"
  AND  a."Kind" <> p."Kind"
  AND  NOT a."IsPoolDelegate";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260822191500_SyncAgentKindWithTuiProfile', '9.0.21');

CREATE TABLE "SubscriptionUsageSamples" (
    "Id" uuid NOT NULL,
    "Provider" integer NOT NULL,
    "SubscriptionKey" character varying(64) NOT NULL,
    "PlanLabel" character varying(100),
    "RemainingPercent" double precision,
    "ResetsAt" timestamp with time zone,
    "ResetsAtRaw" character varying(200),
    "ObservedAt" timestamp with time zone NOT NULL,
    "AgentId" uuid,
    "AgentSessionId" uuid NOT NULL,
    "SourceCommand" character varying(100) NOT NULL,
    "ParseStatus" integer NOT NULL,
    "RawExcerpt" character varying(500),
    CONSTRAINT "PK_SubscriptionUsageSamples" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_SubscriptionUsageSamples_Provider_SubscriptionKey_ObservedAt" ON "SubscriptionUsageSamples" ("Provider", "SubscriptionKey", "ObservedAt" DESC);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260822220000_AddSubscriptionUsageSamples', '9.0.21');

ALTER TABLE "TranscriptEntries" ADD "ModelCalls" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260823180000_AddTranscriptEntryModelCalls', '9.0.21');

ALTER TABLE "AgentTasks" ADD "LaunchEnvOverrideJson" jsonb NOT NULL DEFAULT '{}';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260823210000_AddAgentTaskLaunchEnvOverride', '9.0.21');

ALTER TABLE "Projects" ADD "DefaultLaunchEnvJson" jsonb NOT NULL DEFAULT '{}';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260823210100_AddProjectDefaultLaunchEnv', '9.0.21');

ALTER TABLE "Agents" ADD "SessionBackend" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentSessions" ADD "SessionBackend" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260823220000_AddSessionBackend', '9.0.21');

ALTER TABLE "Boards" ADD "TrackerActivatedAt" timestamp with time zone;

ALTER TABLE "Boards" ADD "TrackerCommentsPulledAt" timestamp with time zone;

ALTER TABLE "ExternalIssueRefs" ADD "Origin" integer NOT NULL DEFAULT 0;

ALTER TABLE "ExternalIssueRefs" ADD "LastKnownExternalState" character varying(40);

ALTER TABLE "ExternalIssueRefs" ADD "LastRevisionSynced" integer NOT NULL DEFAULT 0;

ALTER TABLE "ExternalIssueRefs" ADD "LastOutboundSyncedAt" timestamp with time zone;

UPDATE "ExternalIssueRefs" AS r
SET "LastRevisionSynced" = c."RevisionCount"
FROM "Cards" AS c
WHERE c."Id" = r."CardId";

CREATE TABLE "CardComments" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "Body" text NOT NULL,
    "Author" character varying(200),
    "Origin" integer NOT NULL,
    "ExternalCommentId" character varying(200),
    "ExternalUrl" character varying(1000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "SyncedAt" timestamp with time zone,
    CONSTRAINT "PK_CardComments" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardComments_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_CardComments_CardId_CreatedAt" ON "CardComments" ("CardId", "CreatedAt");

CREATE UNIQUE INDEX "IX_CardComments_ExternalCommentId" ON "CardComments" ("ExternalCommentId") WHERE "ExternalCommentId" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260824120000_AddBidirectionalTrackerSync', '9.0.21');

WITH to_rename AS (
    SELECT
        c."Id" AS "CardId",
        c."BoardId",
        ROW_NUMBER() OVER (
            PARTITION BY c."BoardId"
            ORDER BY
                c."CreatedAt",
                CASE
                    WHEN e."ExternalKey" ~ '^#[0-9]+$'
                        THEN CAST(substring(e."ExternalKey" FROM 2) AS integer)
                    WHEN e."ExternalKey" ~ '[0-9]+$'
                        THEN CAST((regexp_match(e."ExternalKey", '([0-9]+)$'))[1] AS integer)
                    ELSE 0
                END,
                c."Identifier"
        ) AS rn
    FROM "Cards" c
    INNER JOIN "ExternalIssueRefs" e ON e."CardId" = c."Id"
    WHERE c."Identifier" !~ '^CARD-[0-9]+$'
),
highest AS (
    SELECT
        "BoardId",
        COALESCE(
            MAX(
                CASE
                    WHEN substring("Identifier" FROM '[^-]*$') ~ '^[0-9]+$'
                        THEN CAST(substring("Identifier" FROM '[^-]*$') AS integer)
                    ELSE 0
                END
            ),
            0
        ) AS max_n
    FROM "Cards"
    GROUP BY "BoardId"
),
renamed AS (
    UPDATE "Cards" c
    SET
        "Identifier" = 'CARD-' || lpad((h.max_n + r.rn)::text, 4, '0'),
        "UpdatedAt" = NOW() AT TIME ZONE 'utc',
        "ConcurrencyToken" = gen_random_uuid()
    FROM to_rename r
    INNER JOIN highest h ON h."BoardId" = r."BoardId"
    WHERE c."Id" = r."CardId"
    RETURNING c."Id"
)
DELETE FROM "RetrySchedules" s
USING renamed r
WHERE s."CardId" = r."Id";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260824220000_RenameImportedCardIdentifiers', '9.0.21');

UPDATE "AgentTuiProfileRevisions" r
SET "ModelArgumentName" = '--model'
FROM "AgentTuiProfiles" p
WHERE p."Id" = r."ProfileId"
  AND r."ModelArgumentName" IS NULL
  AND p."Kind" <> 0;

DO $$
DECLARE
  rec record;
BEGIN
  FOR rec IN
    SELECT a."Name" AS agent_name, a."ModelId" AS model_id, p."DisplayName" AS profile_name
    FROM "Agents" a
    INNER JOIN "AgentTuiProfiles" p ON p."Id" = a."TuiProfileId"
    WHERE p."Kind" = 0
      AND a."ModelId" IS NOT NULL
      AND btrim(a."ModelId") <> ''
  LOOP
    RAISE NOTICE 'CARD-0182: Raw profile "%" agent "%" has ModelId "%"; next launch will 409 model_argument_unsupported',
      rec.profile_name, rec.agent_name, rec.model_id;
  END LOOP;
END $$;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260825120000_BackfillNonRawModelArgumentName', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DeliverablePath" character varying(1000);

ALTER TABLE "AgentTasks" ADD "DeliverableRef" character varying(300);

ALTER TABLE "AgentTasks" ADD "ReadAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260826160633_AddAgentTaskDeliverableRead', '9.0.21');

ALTER TABLE "ChatChannels" ADD "DigestEnabled" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "ChatChannels" ADD "DigestLastSentAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260826171237_AddAwayDigestChannels', '9.0.21');

ALTER TABLE "Cards" ADD "DecisionNotifiedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260827025429_AddDecisionNotifiedAtToCards', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CardId" uuid;

CREATE INDEX "IX_AgentTasks_CardId" ON "AgentTasks" ("CardId");

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE SET NULL;

DO $$
DECLARE bound integer;
BEGIN
    WITH candidates AS (
        SELECT
            t."Id" AS task_id,
            'CARD-' || lpad(
                substring(t."Title" FROM '^[[:space:]]*[Cc][Aa][Rr][Dd]-0*([0-9]{1,9})'),
                4, '0') AS ident,
            lower(replace(rtrim(COALESCE(NULLIF(t."RepoPath", ''), t."WorkingDirectory"), '/\'), '/', '\')) AS path
        FROM "AgentTasks" t
        WHERE t."CardId" IS NULL
          AND t."Role" <> 11
          AND t."Title" ~ '^[[:space:]]*[Cc][Aa][Rr][Dd]-[0-9]{1,9}'
    ),
    proj AS (
        SELECT
            p."Id" AS project_id,
            lower(replace(rtrim(p."LocalRepositoryPath", '/\'), '/', '\')) AS root
        FROM "Projects" p
        WHERE p."LocalRepositoryPath" IS NOT NULL AND p."LocalRepositoryPath" <> ''
    ),
    scope_b AS (
        SELECT DISTINCT c.task_id, ca."Id" AS card_id
        FROM candidates c
        JOIN proj ON c.path = proj.root OR starts_with(c.path, proj.root || '\')
        JOIN "Boards" b ON b."ProjectId" = proj.project_id
        JOIN "Cards" ca ON ca."BoardId" = b."Id" AND ca."Identifier" = c.ident
    ),
    b_pick AS (
        SELECT task_id, min(card_id::text)::uuid AS card_id
        FROM scope_b GROUP BY task_id HAVING count(*) = 1
    ),
    scope_c AS (
        SELECT DISTINCT c.task_id, ca."Id" AS card_id
        FROM candidates c
        JOIN "Cards" ca ON ca."Identifier" = c.ident
        WHERE NOT EXISTS (SELECT 1 FROM b_pick bp WHERE bp.task_id = c.task_id)
    ),
    c_pick AS (
        SELECT task_id, min(card_id::text)::uuid AS card_id
        FROM scope_c GROUP BY task_id HAVING count(*) = 1
    ),
    picks AS (
        SELECT * FROM b_pick
        UNION ALL
        SELECT * FROM c_pick
    )
    UPDATE "AgentTasks" t
    SET "CardId" = picks.card_id
    FROM picks
    WHERE t."Id" = picks.task_id;

    GET DIAGNOSTICS bound = ROW_COUNT;
    RAISE NOTICE 'CARD-0040 backfill: bound % task(s) to a card.', bound;
END $$;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260827061139_AddCardIdToAgentTasks', '9.0.21');

INSERT INTO "BoardColumns" (
    "Id", "BoardId", "StateKey", "Name", "ColumnOrder", "CardStatus",
    "IsActive", "IsTerminal", "CreatedAt", "UpdatedAt")
SELECT gen_random_uuid(), b."Id", 'needs-decision', 'Needs decision',
    COALESCE((SELECT MAX(c."ColumnOrder") FROM "BoardColumns" c WHERE c."BoardId" = b."Id"), -1) + 1,
    4, FALSE, FALSE, now(), now()
FROM "Boards" b
WHERE NOT EXISTS (
    SELECT 1 FROM "BoardColumns" c
    WHERE c."BoardId" = b."Id" AND c."CardStatus" = 4);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260827120000_AddNeedsDecisionColumnToEveryBoard', '9.0.21');

ALTER TABLE "AgentTasks" RENAME COLUMN "ScopeGlob" TO "Scope";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260827130000_RenameAgentTaskScopeGlobToScope', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ObservedScope" character varying(1000);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260827140000_AddObservedScopeToAgentTasks', '9.0.21');

ALTER TABLE "Projects" ADD "ArchivedAt" timestamp with time zone;

ALTER TABLE "Projects" ADD "ArchivedBy" character varying(200);

ALTER TABLE "Projects" ADD "ArchivedReason" text;

ALTER TABLE "Boards" ADD "ArchivedAt" timestamp with time zone;

ALTER TABLE "Boards" ADD "ArchivedBy" character varying(200);

ALTER TABLE "Boards" ADD "ArchivedReason" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260828122501_AddBoardAndProjectArchive', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ReportEvidence" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "ReportNudgedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "WorktreeBaseSha" character varying(64);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260830045645_AddAgentTaskReportEvidence', '9.0.21');

ALTER TABLE "AgentIncidents" DROP CONSTRAINT "FK_AgentIncidents_Agents_AgentId";

ALTER TABLE "AgentIncidents" ALTER COLUMN "AgentId" TYPE uuid;
ALTER TABLE "AgentIncidents" ALTER COLUMN "AgentId" DROP NOT NULL;

ALTER TABLE "AgentIncidents" ADD CONSTRAINT "FK_AgentIncidents_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260830180000_MakeAgentIncidentAgentIdNullable', '9.0.21');

CREATE TABLE "ChannelIngressIncidents" (
    "Id" uuid NOT NULL,
    "Provider" character varying(50) NOT NULL,
    "ConversationId" character varying(200) NOT NULL,
    "OriginalMessageId" character varying(200) NOT NULL,
    "Topic" character varying(200) NOT NULL,
    "Partition" integer NOT NULL,
    "Offset" bigint NOT NULL,
    "FirstSeenAt" timestamp with time zone NOT NULL,
    "DetectedAt" timestamp with time zone NOT NULL,
    "Acknowledged" boolean NOT NULL,
    "AcknowledgementError" character varying(1000),
    "AppHostHealth" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ChannelIngressIncidents" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_ChannelIngressIncidents_DetectedAt" ON "ChannelIngressIncidents" ("DetectedAt");

CREATE UNIQUE INDEX "IX_ChannelIngressIncidents_Topic_Partition_Offset" ON "ChannelIngressIncidents" ("Topic", "Partition", "Offset");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260830190000_AddChannelIngressIncidents', '9.0.21');

ALTER TABLE "AgentTasks" ADD "InheritedLaunchEnvJson" jsonb NOT NULL DEFAULT '{}';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260830210000_AddAgentTaskInheritedLaunchEnv', '9.0.21');

ALTER TABLE "AgentTasks" ADD "FailureCode" integer;

ALTER TABLE "AgentSessions" ADD "TerminationSource" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260830210805_AddSessionTerminationAndTaskFailureCode', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ReportNudgeMessageId" uuid;

ALTER TABLE "AgentTasks" ADD "ReportNudgedSequence" bigint;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260831124442_AddAgentTaskReportNudgeBoundary', '9.0.21');

CREATE INDEX "IX_AgentTasks_CardId_Role_CreatedAt" ON "AgentTasks" ("CardId", "Role", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260901142513_AddAgentTaskCardRoleCreatedAtIndex', '9.0.21');

CREATE TABLE "ModelAvailabilityHolds" (
    "Id" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "ModelAlias" character varying(64) NOT NULL,
    "Source" integer NOT NULL,
    "DisabledUntil" timestamp with time zone,
    "HitAt" timestamp with time zone NOT NULL,
    "ClearedAt" timestamp with time zone,
    "RawText" character varying(2000),
    "SourceSessionId" uuid,
    "SourceTaskId" uuid,
    "Reason" character varying(400) NOT NULL,
    CONSTRAINT "PK_ModelAvailabilityHolds" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_ModelAvailabilityHolds_Kind_ModelAlias_Active" ON "ModelAvailabilityHolds" ("Kind", "ModelAlias") WHERE "ClearedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260901180000_AddModelAvailabilityHolds', '9.0.21');

ALTER TABLE "AgentTasks" ADD "BootWedgeRelaunchCount" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260901182228_AddAgentTaskBootWedgeRelaunchCount', '9.0.21');

CREATE TABLE "RoutingPins" (
    "Id" uuid NOT NULL,
    "CardId" uuid,
    "Role" integer NOT NULL,
    "Provenance" integer NOT NULL,
    "Strength" integer NOT NULL,
    "AgentKind" integer,
    "ModelLevel" integer,
    "AgentId" uuid,
    "ForbiddenAliases" character varying(400),
    "NotBefore" timestamp with time zone,
    "NotAfter" timestamp with time zone,
    "Reason" character varying(400) NOT NULL,
    "SourceTaskId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ClearedAt" timestamp with time zone,
    CONSTRAINT "PK_RoutingPins" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RoutingPins_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_RoutingPins_CardId_Role_Active" ON "RoutingPins" ("CardId", "Role") WHERE "CardId" IS NOT NULL AND "ClearedAt" IS NULL;

CREATE UNIQUE INDEX "IX_RoutingPins_Role_Stage_Active" ON "RoutingPins" ("Role") WHERE "CardId" IS NULL AND "ClearedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260901200000_AddRoutingPins', '9.0.21');

ALTER TABLE "Cards" RENAME COLUMN "Priority" TO "Importance";

ALTER TABLE "Cards" ALTER COLUMN "Importance" SET DEFAULT 1;

ALTER TABLE "Cards" ADD "Urgency" integer NOT NULL DEFAULT 0;

ALTER TABLE "Cards" ADD "DueAt" timestamp with time zone;

ALTER TABLE "Cards" ADD "UrgentSince" timestamp with time zone;

ALTER TABLE "CardRevisions" RENAME COLUMN "Priority" TO "Importance";

ALTER TABLE "CardRevisions" ADD "Urgency" integer;

ALTER TABLE "CardRevisions" ADD "DueAt" timestamp with time zone;

INSERT INTO "CardRevisions" (
    "Id", "CardId", "RevisionNumber", "Kind",
    "Reason", "EditedBy", "CreatedAt")
SELECT
    gen_random_uuid(),
    c."Id",
    c."RevisionCount" + 1,
    0,
    'CARD-0039: importance derived from legacy priority ' || c."Importance"::text,
    'migration',
    NOW()
FROM "Cards" c
WHERE c."ArchivedAt" IS NULL
  AND c."Status" NOT IN (3, 5);

UPDATE "Cards" c
SET "RevisionCount" = "RevisionCount" + 1
WHERE c."ArchivedAt" IS NULL
  AND c."Status" NOT IN (3, 5);

UPDATE "Cards"
SET "Importance" = CASE "Importance"
    WHEN 0 THEN 1
    WHEN 1 THEN 2
    WHEN 2 THEN 1
    WHEN 3 THEN 0
    WHEN 4 THEN 0
    ELSE 1
END;

UPDATE "CardRevisions"
SET "Importance" = CASE "Importance"
    WHEN 0 THEN 1
    WHEN 1 THEN 2
    WHEN 2 THEN 1
    WHEN 3 THEN 0
    WHEN 4 THEN 0
    ELSE 1
END
WHERE "Importance" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902090625_AddCardImportanceUrgency', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "SourceScheduleId" uuid;

CREATE TABLE "Schedules" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Kind" integer NOT NULL,
    "Repeat" integer NOT NULL,
    "TimeZoneId" character varying(100) NOT NULL,
    "NextFireAt" timestamp with time zone,
    "Enabled" boolean NOT NULL,
    "MissedGraceMinutes" integer,
    "FireCount" integer NOT NULL,
    "LastFiredAt" timestamp with time zone,
    "LastOutcome" integer,
    "LastOutcomeDetail" character varying(2000),
    "CreatedBy" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "AgentId" uuid,
    "PromptText" text,
    "WhenTargetDown" integer NOT NULL,
    "CardId" uuid,
    "TargetStatus" integer,
    "Start" integer NOT NULL,
    "SpendAcceptedAt" timestamp with time zone,
    "SpendAcceptedBy" character varying(200),
    "FireAt" timestamp with time zone,
    "EveryMinutes" integer,
    "AnchorAt" timestamp with time zone,
    "AtLocal" character varying(5),
    "DaysOfWeek" integer NOT NULL,
    CONSTRAINT "PK_Schedules" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Schedules_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_Schedules_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ScheduleFires" (
    "Id" uuid NOT NULL,
    "ScheduleId" uuid NOT NULL,
    "FireNumber" integer NOT NULL,
    "DueAt" timestamp with time zone NOT NULL,
    "ClaimedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    "Outcome" integer NOT NULL,
    "Detail" text,
    "QueuedMessageId" uuid,
    "SpawnedSessionId" uuid,
    "Manual" boolean NOT NULL,
    CONSTRAINT "PK_ScheduleFires" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ScheduleFires_Schedules_ScheduleId" FOREIGN KEY ("ScheduleId") REFERENCES "Schedules" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_SessionQueuedMessages_SourceScheduleId" ON "SessionQueuedMessages" ("SourceScheduleId");

CREATE UNIQUE INDEX "IX_ScheduleFires_ScheduleId_FireNumber" ON "ScheduleFires" ("ScheduleId", "FireNumber");

CREATE INDEX "IX_Schedules_AgentId" ON "Schedules" ("AgentId");

CREATE INDEX "IX_Schedules_CardId" ON "Schedules" ("CardId");

CREATE INDEX "IX_Schedules_Enabled_NextFireAt" ON "Schedules" ("Enabled", "NextFireAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902120920_AddSchedules', '9.0.21');

ALTER TABLE "AgentTasks" ADD "Complexity" integer;

CREATE TABLE "ComplexityChains" (
    "Id" uuid NOT NULL,
    "Complexity" integer NOT NULL,
    "CandidatesJson" character varying(1000) NOT NULL,
    "Provenance" integer NOT NULL,
    "Reason" character varying(400) NOT NULL,
    "NotAfter" timestamp with time zone,
    "SourceTaskId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ClearedAt" timestamp with time zone,
    CONSTRAINT "PK_ComplexityChains" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_ComplexityChains_Complexity_Active" ON "ComplexityChains" ("Complexity") WHERE "ClearedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902140000_AddAgentTaskComplexityAndComplexityChains', '9.0.21');

ALTER TABLE "Cards" ADD "ImportanceProvenance" integer NOT NULL DEFAULT 0;

ALTER TABLE "ExternalIssueRefs" ADD "Author" character varying(200);

ALTER TABLE "ExternalIssueRefs" ADD "AuthorIsOperator" boolean;

UPDATE "ExternalIssueRefs"
SET "Author" = "RawPayloadJson"->'user'->>'login'
WHERE "TrackerKind" = 2 AND "Author" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902200000_AddCardImportanceProvenanceAndIssueAuthor', '9.0.21');

ALTER TABLE "AgentTasks" ADD "FollowUpOfTaskId" uuid;

ALTER TABLE "AgentTasks" ADD "Stage" integer;

CREATE TABLE "StageOutcomes" (
    "Id" uuid NOT NULL,
    "Stage" integer NOT NULL,
    "Outcome" integer NOT NULL,
    "Source" integer NOT NULL,
    "SubjectTaskId" uuid,
    "StageTaskId" uuid,
    "CardId" uuid,
    "CostUsd" numeric(18,6),
    "TokensIn" bigint,
    "TokensOut" bigint,
    "DurationSeconds" integer NOT NULL,
    "ResolutionTaskId" uuid,
    "ResolutionCostUsd" numeric(18,6),
    "Detail" character varying(1000) NOT NULL,
    "Ref" character varying(1000),
    "SupersedesId" uuid,
    "RecordedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_StageOutcomes" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_StageOutcomes_CardId" ON "StageOutcomes" ("CardId");

CREATE INDEX "IX_StageOutcomes_RecordedAt" ON "StageOutcomes" ("RecordedAt");

CREATE INDEX "IX_StageOutcomes_Stage_RecordedAt" ON "StageOutcomes" ("Stage", "RecordedAt");

CREATE INDEX "IX_StageOutcomes_StageTaskId" ON "StageOutcomes" ("StageTaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902210000_AddStageOutcomes', '9.0.21');

ALTER TABLE "AgentSessions" ADD "LaunchBlock" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260902230000_AddSessionLaunchBlock', '9.0.21');

ALTER TABLE "AgentTasks" ADD "LandAttempt" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "LandRequestedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "LandStartedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "LandVerifyFilter" character varying(400);

CREATE INDEX "IX_AgentTasks_LandRequestedAt" ON "AgentTasks" ("LandRequestedAt") WHERE "LandRequestedAt" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903120000_AddAgentTaskLandRequest', '9.0.21');

ALTER TABLE "Cards" ADD "Position" integer;

ALTER TABLE "CardRevisions" ADD "Position" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903140000_AddCardPosition', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DeliverableBundleDir" character varying(1000);

ALTER TABLE "AgentTasks" ADD "DeliverableDeliveredAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "DeliverableFileCount" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "DeliverablePdfPath" character varying(1000);

ALTER TABLE "AgentTasks" ADD "DeliverableRenderError" character varying(300);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903180000_AddAgentTaskDeliverableBundle', '9.0.21');

ALTER TABLE "AgentIncidents" ADD "HumanNotifiedAt" timestamp with time zone;

UPDATE "AgentIncidents" SET "HumanNotifiedAt" = "CreatedAt" WHERE "HumanNotifiedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903190000_AddAgentIncidentHumanNotifiedAt', '9.0.21');

ALTER TABLE "AgentSessions" ADD "LaunchResumedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903200000_AddAgentSessionLaunchResumedAt', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "DeliveryVerdict" integer;

ALTER TABLE "SessionQueuedMessages" ADD "DeliveryVerdictAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903210000_AddSessionQueuedMessageDeliveryVerdict', '9.0.21');

ALTER TABLE "AgentTasks" ADD "StandingAuthority" character varying(2000);

ALTER TABLE "AgentTasks" ADD "AutoContinueOnWait" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTasks" ADD "AutoContinuedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903220000_AddAgentTaskStandingAuthority', '9.0.21');

CREATE TABLE "Diagnoses" (
    "Id" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "TaskId" uuid,
    "CardId" uuid,
    "DiagnoseTaskId" uuid,
    "Outcome" integer NOT NULL,
    "Answer" text,
    "Applied" text,
    "Reason" text,
    "BundleStamp" character varying(80),
    "CostUsd" numeric(18,6) NOT NULL,
    "WaitMs" integer NOT NULL,
    "Forced" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_Diagnoses" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_Diagnoses_AgentTasks_DiagnoseTaskId" FOREIGN KEY ("DiagnoseTaskId") REFERENCES "AgentTasks" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_Diagnoses_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_Diagnoses_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_Diagnoses_CardId_CreatedAt" ON "Diagnoses" ("CardId", "CreatedAt" DESC);

CREATE INDEX "IX_Diagnoses_CreatedAt" ON "Diagnoses" ("CreatedAt");

CREATE INDEX "IX_Diagnoses_DiagnoseTaskId" ON "Diagnoses" ("DiagnoseTaskId");

CREATE INDEX "IX_Diagnoses_TaskId" ON "Diagnoses" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903220000_AddDiagnoses', '9.0.21');

ALTER TABLE "AgentTasks" ADD "RepliedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "RepliedAtSequence" bigint;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260903230000_AddAgentTaskRepliedAt', '9.0.21');

ALTER TABLE "AgentSessions" ADD "InstructionFileStamp" character varying(2000);

ALTER TABLE "AgentSessions" ADD "PolicyNotifiedStamp" character varying(4000);

ALTER TABLE "Agents" ADD "PolicyRefreshMode" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904010000_AddPolicyRefreshStamps', '9.0.21');

DROP INDEX "IX_ComplexityChains_Complexity_Active";

ALTER TABLE "ComplexityChains" ADD "Role" integer;

CREATE UNIQUE INDEX "IX_ComplexityChains_Role_Complexity_Active"
ON "ComplexityChains" ("Role", "Complexity")
NULLS NOT DISTINCT
WHERE "ClearedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904020000_AddComplexityChainRole', '9.0.21');

CREATE TABLE "WorktreeHealthFindings" (
    "Id" uuid NOT NULL,
    "RepoPath" character varying(1000) NOT NULL,
    "Branch" character varying(300) NOT NULL,
    "Path" character varying(1000) NOT NULL,
    "TaskId" uuid,
    "Shape" integer NOT NULL,
    "Detail" character varying(1000) NOT NULL,
    "FirstSeenAt" timestamp with time zone NOT NULL,
    "LastSeenAt" timestamp with time zone NOT NULL,
    "ClearedAt" timestamp with time zone,
    CONSTRAINT "PK_WorktreeHealthFindings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_WorktreeHealthFindings_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE SET NULL
);

CREATE UNIQUE INDEX "IX_WorktreeHealthFindings_RepoPath_Branch_Shape_Uncleared" ON "WorktreeHealthFindings" ("RepoPath", "Branch", "Shape") WHERE "ClearedAt" IS NULL;

CREATE INDEX "IX_WorktreeHealthFindings_TaskId" ON "WorktreeHealthFindings" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904030000_AddWorktreeHealthFindings', '9.0.21');

ALTER TABLE "AgentSessions" ADD "BootPromptSequence" bigint;

ALTER TABLE "AgentSessions" ADD "BootReplyDueAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "LivenessLatchedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904040000_AddBootReplyWatch', '9.0.21');

ALTER TABLE "ChatChannels" ADD "LastReplyAt" timestamp with time zone;

ALTER TABLE "ChatChannels" ADD "LastReplyPreview" character varying(500);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904050000_AddChatChannelLastReply', '9.0.21');

ALTER TABLE "AgentTasks" ADD "NextHandoff" character varying(400);

ALTER TABLE "AgentTasks" ADD "NextStage" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260904060000_AddAgentTaskNextStage', '9.0.21');

ALTER TABLE "Cards" ADD "Alias" character varying(64);

ALTER TABLE "CardRevisions" ADD "Alias" character varying(64);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260905010000_AddCardAlias', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DistilledResult" text;

ALTER TABLE "SessionQueuedMessages" ADD "HoldUntil" timestamp with time zone;

CREATE TABLE "OutputDistillations" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "DistillTaskId" uuid,
    "QueuedMessageId" uuid,
    "BundleStamp" character varying(80),
    "Mode" integer NOT NULL,
    "RawChars" integer NOT NULL,
    "DistilledChars" integer NOT NULL,
    "WaitMs" integer NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "Outcome" integer NOT NULL,
    "MissingAnchors" text,
    "CreatedAt" timestamp with time zone NOT NULL,
    "Feedback" integer NOT NULL,
    "FeedbackNote" text,
    "FeedbackBy" character varying(80),
    "FeedbackAt" timestamp with time zone,
    "FullReadAt" timestamp with time zone,
    CONSTRAINT "PK_OutputDistillations" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_OutputDistillations_AgentTasks_DistillTaskId" FOREIGN KEY ("DistillTaskId") REFERENCES "AgentTasks" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_OutputDistillations_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_OutputDistillations_CreatedAt" ON "OutputDistillations" ("CreatedAt");

CREATE INDEX "IX_OutputDistillations_DistillTaskId" ON "OutputDistillations" ("DistillTaskId");

CREATE INDEX "IX_OutputDistillations_Outcome_CreatedAt" ON "OutputDistillations" ("Outcome", "CreatedAt");

CREATE INDEX "IX_OutputDistillations_TaskId" ON "OutputDistillations" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260905070000_AddOutputDistillation', '9.0.21');

ALTER TABLE "Projects" ADD "OrchestratorWorkspaceAcknowledgedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260905080000_AddProjectOrchestratorWorkspaceAcknowledgedAt', '9.0.21');

ALTER TABLE "RoutingPins" ADD "CandidatesJson" character varying(1000);

ALTER TABLE "AgentTasks" ADD "RoutingPinId" uuid;

ALTER TABLE "AgentTasks" ADD "ExplicitAgentKind" integer;

ALTER TABLE "AgentTasks" ADD "ExplicitModelLevel" integer;

UPDATE "RoutingPins"
SET "CandidatesJson" = json_build_array(
    json_build_object(
        'agentKind', CASE "AgentKind"
            WHEN 0 THEN 'Raw'
            WHEN 1 THEN 'ClaudeCode'
            WHEN 2 THEN 'Codex'
            WHEN 3 THEN 'OpenCode'
            WHEN 4 THEN 'Grok'
            ELSE NULL
        END,
        'modelLevel', CASE "ModelLevel"
            WHEN 0 THEN 'Frontier'
            WHEN 1 THEN 'High'
            WHEN 2 THEN 'Medium'
            WHEN 3 THEN 'Low'
            ELSE NULL
        END
    )
)::text
WHERE "AgentKind" IS NOT NULL OR "ModelLevel" IS NOT NULL;

ALTER TABLE "RoutingPins" DROP COLUMN "AgentKind";

ALTER TABLE "RoutingPins" DROP COLUMN "ModelLevel";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260905120000_AddRoutingPinCandidates', '9.0.21');

CREATE TABLE "DelegationCapabilities" (
    "Id" uuid NOT NULL,
    "Name" character varying(64) NOT NULL,
    "TokenHash" character varying(64) NOT NULL,
    "RootsJson" jsonb NOT NULL,
    "BoardId" uuid,
    "ProjectId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    "LastUsedAt" timestamp with time zone,
    "RotatedAt" timestamp with time zone,
    "RevokedAt" timestamp with time zone,
    CONSTRAINT "PK_DelegationCapabilities" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_DelegationCapabilities_Boards_BoardId" FOREIGN KEY ("BoardId") REFERENCES "Boards" ("Id") ON DELETE SET NULL,
    CONSTRAINT "FK_DelegationCapabilities_Projects_ProjectId" FOREIGN KEY ("ProjectId") REFERENCES "Projects" ("Id") ON DELETE SET NULL
);

CREATE TABLE "DelegationCapabilityEvents" (
    "Id" uuid NOT NULL,
    "CapabilityId" uuid NOT NULL,
    "Type" integer NOT NULL,
    "Detail" character varying(4000) NOT NULL,
    "At" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_DelegationCapabilityEvents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_DelegationCapabilityEvents_DelegationCapabilities_Capabilit~" FOREIGN KEY ("CapabilityId") REFERENCES "DelegationCapabilities" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_DelegationCapabilities_BoardId" ON "DelegationCapabilities" ("BoardId");

CREATE UNIQUE INDEX "IX_DelegationCapabilities_Name_Active" ON "DelegationCapabilities" ("Name") WHERE "RevokedAt" IS NULL;

CREATE INDEX "IX_DelegationCapabilities_ProjectId" ON "DelegationCapabilities" ("ProjectId");

CREATE UNIQUE INDEX "IX_DelegationCapabilities_TokenHash" ON "DelegationCapabilities" ("TokenHash");

CREATE INDEX "IX_DelegationCapabilityEvents_CapabilityId_At" ON "DelegationCapabilityEvents" ("CapabilityId", "At");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260905192701_AddDelegationCapabilities', '9.0.21');

ALTER TABLE "AgentSupervisionStates" ADD "HerdrConsecutiveFailures" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentSupervisionStates" ADD "HerdrFailureHeldAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "HerdrHealthySince" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "LastHerdrFailureKind" integer;

ALTER TABLE "AgentSupervisionStates" ADD "LastHerdrObservedSessionId" uuid;

ALTER TABLE "AgentSupervisionStates" ADD "LastHerdrObservedStartedAt" timestamp with time zone;

ALTER TABLE "AgentSessions" ADD "HerdrSupervisionFailureKind" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260906090842_AddHerdrSupervisionHold', '9.0.21');

ALTER TABLE "Agents" ADD "HerdrTabLabel" character varying(256);

ALTER TABLE "Agents" ADD "HerdrWorkspaceLabel" character varying(256);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260906120000_AddAgentHerdrPlacementLabels', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "RulesAcknowledgedAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "RulesBoundarySequence" bigint;

ALTER TABLE "SessionQueuedMessages" ADD "RulesChainId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "RulesCoveredByMessageId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "RulesDeadlineAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "RulesFailure" text;

ALTER TABLE "SessionQueuedMessages" ADD "RulesFollowOnCount" integer NOT NULL DEFAULT 0;

ALTER TABLE "SessionQueuedMessages" ADD "RulesPromptSequence" bigint;

ALTER TABLE "SessionQueuedMessages" ADD "RulesReceiptJson" jsonb;

ALTER TABLE "SessionQueuedMessages" ADD "RulesRefreshKey" character varying(80);

ALTER TABLE "SessionQueuedMessages" ADD "RulesTurnEndSequence" bigint;

ALTER TABLE "AgentSessions" ADD "GrokRulesExpectedByteCount" integer;

ALTER TABLE "AgentSessions" ADD "GrokRulesExpectedSha256" text;

ALTER TABLE "AgentSessions" ADD "GrokRulesFailure" text;

ALTER TABLE "AgentSessions" ADD "GrokRulesGeneration" uuid;

ALTER TABLE "AgentSessions" ADD "GrokRulesLaunchTranscriptFloor" bigint;

ALTER TABLE "AgentSessions" ADD "GrokRulesReadyAt" timestamp with time zone;

ALTER TABLE "AgentSessions" ADD "GrokRulesReceiptJson" text;

ALTER TABLE "AgentSessions" ADD "GrokRulesState" integer NOT NULL DEFAULT 0;

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_AgentSessionId_RulesRefreshKey" ON "SessionQueuedMessages" ("AgentSessionId", "RulesRefreshKey");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260906133335_GrokRulesFileTransport', '9.0.21');

ALTER TABLE "Projects" ADD "RepositoryVisibility" text NOT NULL DEFAULT 'Unknown';

ALTER TABLE "Cards" ADD "CardFileVisibility" text NOT NULL DEFAULT 'Inherit';

ALTER TABLE "Cards" ADD "PrivateNotes" text NOT NULL DEFAULT '';

ALTER TABLE "CardRevisions" ADD "CardFileVisibility" text;

ALTER TABLE "CardRevisions" ADD "PrivateNotes" text;

ALTER TABLE "Boards" ADD "CardFilesDirectorySlug" character varying(60);

ALTER TABLE "Boards" ADD "CardFilesRepositoryPath" character varying(1000);

ALTER TABLE "Boards" ADD "SyncCardFiles" boolean NOT NULL DEFAULT FALSE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260906223252_CardFilePrivacy', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "ExecutionDeadlineAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "ExecutionTaskId" uuid;

ALTER TABLE "OutputDistillations" ADD "AvailabilityAlias" text;

ALTER TABLE "OutputDistillations" ADD "AvailabilityKind" integer;

ALTER TABLE "OutputDistillations" ADD "AvailabilityObservedAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "CleanupMs" integer;

ALTER TABLE "OutputDistillations" ADD "DeadlineAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "DecisionAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "DequeuedAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "ExpiryPhase" text;

ALTER TABLE "OutputDistillations" ADD "QueueWaitMs" integer;

ALTER TABLE "OutputDistillations" ADD "Reason" text;

ALTER TABLE "OutputDistillations" ADD "RequestedAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "RunCreatedAt" timestamp with time zone;

ALTER TABLE "OutputDistillations" ADD "SpecialistWaitMs" integer;

ALTER TABLE "AgentTasks" ADD "ExecutionDeadlineAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260907095915_AddDistillationDeadlines', '9.0.21');

ALTER TABLE "AgentTasks" ALTER COLUMN "Goal" TYPE text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260907154144_AllowWrappedSpecialistGoal', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "CapacityRecoveryActionKey" character varying(80);

ALTER TABLE "SessionQueuedMessages" ADD "CapacityWaitId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "CapacityWaitVersion" integer;

ALTER TABLE "ModelAvailabilityHolds" ADD "ClearCause" integer;

ALTER TABLE "ModelAvailabilityHolds" ADD "EvidenceRecoveryId" uuid;

ALTER TABLE "ModelAvailabilityHolds" ADD "ReleaseConsumedAt" timestamp with time zone;

ALTER TABLE "ModelAvailabilityHolds" ADD "ReleasePendingAt" timestamp with time zone;

ALTER TABLE "ModelAvailabilityHolds" ADD "Revision" integer NOT NULL DEFAULT 0;

ALTER TABLE "ApiErrorRecoveries" ADD "AppliedHoldId" uuid;

ALTER TABLE "ApiErrorRecoveries" ADD "AppliedHoldRevision" integer;

ALTER TABLE "ApiErrorRecoveries" ADD "CapacityWaitId" uuid;

ALTER TABLE "ApiErrorRecoveries" ADD "EvidenceAt" timestamp with time zone;

ALTER TABLE "ApiErrorRecoveries" ADD "EvidenceDigest" character varying(64);

ALTER TABLE "ApiErrorRecoveries" ADD "EvidenceStatus" character varying(80);

ALTER TABLE "ApiErrorRecoveries" ADD "EvidenceTimestampSource" integer;

ALTER TABLE "ApiErrorRecoveries" ADD "ParseVersion" integer;

ALTER TABLE "AgentTasks" ADD "CapacityWaitId" uuid;

ALTER TABLE "AgentTasks" ADD "CapacityWaitReason" text;

ALTER TABLE "AgentTasks" ADD "CapacityWaitRetained" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentSupervisionStates" ADD "CapacityNextDueAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "CapacityRecoveryActionKey" text;

ALTER TABLE "AgentSupervisionStates" ADD "CapacityWaitId" uuid;

ALTER TABLE "AgentSessions" ADD "CapacityLaunchReceipt" text;

ALTER TABLE "AgentSessions" ADD "CapacityRecoveryActionKey" text;

ALTER TABLE "AgentSessions" ADD "CapacityWaitId" uuid;

CREATE TABLE "CapacityRecoveryProviderStates" (
    "Kind" integer NOT NULL,
    "NextAdmissionAt" timestamp with time zone,
    "LastActionKey" character varying(80),
    "LastActionAt" timestamp with time zone,
    "WaveRevision" integer NOT NULL,
    "GrantedWaitId" uuid,
    "GrantedActionKey" character varying(80),
    "GrantedAt" timestamp with time zone,
    "GrantVersion" integer NOT NULL,
    "ExpectedWaitVersion" integer NOT NULL,
    "ExpectedWaveRevision" integer NOT NULL,
    "ExpectedOwnerId" uuid,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CapacityRecoveryProviderStates" PRIMARY KEY ("Kind")
);

CREATE TABLE "CapacityRecoveryWaits" (
    "Id" uuid NOT NULL,
    "ConsumerKind" integer NOT NULL,
    "ConsumerKey" character varying(200) NOT NULL,
    "BlockedAt" timestamp with time zone NOT NULL,
    "AgentId" uuid,
    "SessionId" uuid,
    "SessionStartedAt" timestamp with time zone,
    "TaskId" uuid,
    "TaskAttempt" integer,
    "CardId" uuid,
    "RequestedKind" integer NOT NULL,
    "RequestedAlias" character varying(64),
    "ExecutionKind" integer NOT NULL,
    "ActionOrdinal" integer NOT NULL,
    "ActionKey" character varying(80) NOT NULL,
    "State" integer NOT NULL,
    "DueAt" timestamp with time zone,
    "AdmissionCount" integer NOT NULL,
    "SelectedMessageId" uuid,
    "LaunchSessionId" uuid,
    "LaunchReceipt" character varying(80),
    "DispatchAttemptId" uuid,
    "ConfirmedPromptSequence" bigint,
    "Outcome" character varying(40),
    "OutcomeReason" character varying(200),
    "Version" integer NOT NULL,
    "RefusalDigest" character varying(64),
    "AuthorizationSnapshot" character varying(400),
    "CompatibilityResult" integer,
    "CompatibilityVersion" integer NOT NULL,
    "LatestClearObservedAt" timestamp with time zone,
    "ObservedClearCauses" character varying(80),
    "NeedsRevalidationGrant" boolean NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CapacityRecoveryWaits" PRIMARY KEY ("Id")
);

CREATE TABLE "CapacityRecoveryWaitHolds" (
    "WaitId" uuid NOT NULL,
    "HoldId" uuid NOT NULL,
    "ObservedRevision" integer NOT NULL,
    "ReleaseAcknowledgedAt" timestamp with time zone,
    CONSTRAINT "PK_CapacityRecoveryWaitHolds" PRIMARY KEY ("WaitId", "HoldId"),
    CONSTRAINT "FK_CapacityRecoveryWaitHolds_CapacityRecoveryWaits_WaitId" FOREIGN KEY ("WaitId") REFERENCES "CapacityRecoveryWaits" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_CapacityRecoveryWaitHolds_ModelAvailabilityHolds_HoldId" FOREIGN KEY ("HoldId") REFERENCES "ModelAvailabilityHolds" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_CapacityRecoveryActionKey" ON "SessionQueuedMessages" ("CapacityRecoveryActionKey") WHERE "CapacityRecoveryActionKey" IS NOT NULL;

CREATE INDEX "IX_ModelAvailabilityHolds_ReleasePending" ON "ModelAvailabilityHolds" ("ReleasePendingAt") WHERE "ReleasePendingAt" IS NOT NULL AND "ReleaseConsumedAt" IS NULL;

CREATE INDEX "IX_CapacityRecoveryWaitHolds_HoldId" ON "CapacityRecoveryWaitHolds" ("HoldId");

CREATE UNIQUE INDEX "IX_CapacityRecoveryWaits_ConsumerKey_Active" ON "CapacityRecoveryWaits" ("ConsumerKey") WHERE "State" NOT IN (7, 9, 10, 12);

CREATE INDEX "IX_CapacityRecoveryWaits_DueAt" ON "CapacityRecoveryWaits" ("DueAt");

CREATE INDEX "IX_CapacityRecoveryWaits_Kind_BlockedAt" ON "CapacityRecoveryWaits" ("ExecutionKind", "BlockedAt", "Id");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260907213845_Card0412CapacityRecovery', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ActiveLandingId" uuid;

CREATE TABLE "AgentTaskLandings" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "Active" boolean NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "Phase" integer NOT NULL,
    "Publication" integer NOT NULL,
    "Cleanup" integer NOT NULL,
    "Mode" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "LastReason" character varying(400),
    "RepositoryPath" text NOT NULL,
    "CommonDirectory" text NOT NULL,
    "WorktreePath" text NOT NULL,
    "GitDirectory" text NOT NULL,
    "SourceFullRef" text NOT NULL,
    "OriginalSourceSha" text NOT NULL,
    "RebasedSourceSha" text,
    "VerifiedSourceSha" text,
    "VerificationCommand" text,
    "VerificationFilter" character varying(400),
    "VerificationPassed" boolean NOT NULL,
    "VerificationSkipReason" text,
    "VerifiedAt" timestamp with time zone,
    "TargetFullRef" text NOT NULL,
    "TargetBeforeSha" text NOT NULL,
    "LocalTargetAfterSha" text,
    "RemoteName" text NOT NULL,
    "DestinationFullRef" text NOT NULL,
    "RemoteFingerprint" text NOT NULL,
    "RemoteBeforeSha" text,
    "ObservedRemoteTargetSha" text,
    "RemoteConfirmedAt" timestamp with time zone,
    "ConfirmationMethod" text,
    "PushStartedAt" timestamp with time zone,
    "PushExitCode" integer,
    "RecoveryRefPrefix" text NOT NULL,
    "SourcePinned" boolean NOT NULL,
    "TargetPinned" boolean NOT NULL,
    "PreparedPinned" boolean NOT NULL,
    "CleanupStartedAt" timestamp with time zone,
    "ExpectedDeletionSha" text,
    "DirectoryRemoved" boolean NOT NULL,
    "RegistrationRemoved" boolean NOT NULL,
    "BranchRemoved" boolean NOT NULL,
    "ChildProcessId" integer,
    "ChildProcessStartTicks" bigint,
    "ChildOperation" text,
    CONSTRAINT "PK_AgentTaskLandings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskLandings_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_AgentTasks_ActiveLandingId" ON "AgentTasks" ("ActiveLandingId");

CREATE UNIQUE INDEX "IX_AgentTaskLandings_TaskId" ON "AgentTaskLandings" ("TaskId") WHERE "Active" = TRUE;

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_AgentTaskLandings_ActiveLandingId" FOREIGN KEY ("ActiveLandingId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260908113835_AddAgentTaskLandingEvidence', '9.0.21');

ALTER TABLE "AgentTaskEvents" ADD "LandingCleanup" integer;

ALTER TABLE "AgentTaskEvents" ADD "LandingMode" integer;

ALTER TABLE "AgentTaskEvents" ADD "LandingOperationId" uuid;

ALTER TABLE "AgentTaskEvents" ADD "LandingPublication" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260908143604_AddLandingEventEvidence', '9.0.21');

ALTER TABLE "AgentTaskLandings" ADD "CleanupCompletedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "PreparedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "RebaseStartedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "TargetCheckoutPath" text;

ALTER TABLE "AgentTaskLandings" ADD "TargetCheckoutRecorded" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTaskLandings" ADD "VerificationStartedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260908144442_AddLandingTargetAndStageTiming', '9.0.21');

ALTER TABLE "AgentTasks" ADD "SpecialistEffectiveModelId" text;

ALTER TABLE "AgentTasks" ADD "SpecialistModelAlias" text;

ALTER TABLE "AgentTasks" ADD "SpecialistModelId" text;

ALTER TABLE "AgentTasks" ADD "SpecialistProfileRevisionId" uuid;

ALTER TABLE "AgentTasks" ADD "SpecialistSessionId" uuid;

ALTER TABLE "AgentTasks" ADD "SpecialistSessionStartedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260908225314_AddSpecialistExecutionIdentity', '9.0.21');

CREATE TABLE "StandingSpecialistCandidateStates" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "AgentKind" integer NOT NULL,
    "ModelLevel" integer NOT NULL,
    "PhysicalAgentId" uuid,
    "Enabled" boolean NOT NULL,
    "ModelAlias" character varying(256) NOT NULL,
    "Status" integer NOT NULL,
    "Reason" character varying(400),
    "DeclaredAt" timestamp with time zone NOT NULL,
    "UnprovisionedAt" timestamp with time zone,
    "LastAdmissionRefusedAt" timestamp with time zone,
    "NextEligibleAt" timestamp with time zone,
    "SessionId" uuid,
    "SessionStartedAt" timestamp with time zone,
    "ProfileRevisionId" uuid,
    "Fingerprint" character varying(128),
    "QualificationEvidenceJson" character varying(16000),
    "QualifiedAt" timestamp with time zone,
    "TransientFailures" integer NOT NULL,
    "QualificationAuthorization" uuid NOT NULL,
    "ClaimedQualificationAuthorization" uuid,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_StandingSpecialistCandidateStates" PRIMARY KEY ("Id")
);

CREATE TABLE "StandingSpecialistRoutings" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "CandidatesJson" character varying(1000) NOT NULL,
    "Enabled" boolean NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_StandingSpecialistRoutings" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_StandingSpecialistCandidateStates_AgentId_AgentKind_ModelLe~" ON "StandingSpecialistCandidateStates" ("AgentId", "AgentKind", "ModelLevel");

CREATE UNIQUE INDEX "IX_StandingSpecialistCandidateStates_PhysicalAgentId" ON "StandingSpecialistCandidateStates" ("PhysicalAgentId") WHERE "PhysicalAgentId" IS NOT NULL AND "Enabled" = TRUE;

CREATE UNIQUE INDEX "IX_StandingSpecialistRoutings_AgentId" ON "StandingSpecialistRoutings" ("AgentId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260908233858_AddStandingSpecialistRouting', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "SpecialistInputPolicyJson" text;

ALTER TABLE "AgentTasks" ADD "SpecialistInputPolicyJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909010350_AddSpecialistInputPolicy', '9.0.21');

ALTER TABLE "StandingSpecialistCandidateStates" ADD "CapabilityFingerprint" character varying(128);

ALTER TABLE "StandingSpecialistCandidateStates" ADD "MaxInputUtf8Bytes" integer;

ALTER TABLE "Agents" ADD "StandingSpecialistOwnerId" uuid;

ALTER TABLE "Agents" ADD "StandingSpecialistRole" integer;

CREATE INDEX "IX_Agents_StandingSpecialistOwnerId" ON "Agents" ("StandingSpecialistOwnerId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909014232_AddManagedSpecialistSeats', '9.0.21');

CREATE TABLE "SpecialistAttempts" (
    "Id" uuid NOT NULL,
    "RequestId" uuid NOT NULL,
    "CandidateId" uuid NOT NULL,
    "PhysicalAgentId" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Ordinal" integer NOT NULL,
    "SessionId" uuid NOT NULL,
    "SessionStartedAt" timestamp with time zone NOT NULL,
    "Fingerprint" character varying(128) NOT NULL,
    "CapabilityFingerprint" character varying(128) NOT NULL,
    "StartedAt" timestamp with time zone NOT NULL,
    "DeadlineAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    "Outcome" integer,
    "Reason" character varying(800),
    "Reading" character varying(240),
    "PromptSequence" bigint,
    "ReportSequence" bigint,
    "CostUsd" numeric NOT NULL,
    CONSTRAINT "PK_SpecialistAttempts" PRIMARY KEY ("Id")
);

CREATE TABLE "SpecialistRequests" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "CheckedTaskId" uuid,
    "CheckNumber" integer NOT NULL,
    "Purpose" integer NOT NULL,
    "Status" integer NOT NULL,
    "Outcome" integer,
    "ConfigurationRevision" uuid,
    "QualificationCandidateId" uuid,
    "QualificationAuthorization" uuid,
    "StartedAt" timestamp with time zone NOT NULL,
    "DeadlineAt" timestamp with time zone NOT NULL,
    "Title" character varying(400) NOT NULL,
    "Facts" text NOT NULL,
    "WinnerAttemptId" uuid,
    "Reading" character varying(240),
    "Reason" character varying(800),
    "CompletedAt" timestamp with time zone,
    "HealthAppliedAt" timestamp with time zone,
    "CallerMessageId" uuid,
    CONSTRAINT "PK_SpecialistRequests" PRIMARY KEY ("Id")
);

CREATE TABLE "StandingSpecialistHealths" (
    "AgentId" uuid NOT NULL,
    "Status" integer NOT NULL,
    "ActiveCandidateId" uuid,
    "ActiveSince" timestamp with time zone,
    "FirstFailureAt" timestamp with time zone,
    "StarvedSince" timestamp with time zone,
    "UnavailableSince" timestamp with time zone,
    "ResolvedAt" timestamp with time zone,
    "LastValidCheckAt" timestamp with time zone,
    "ConsecutiveFailedRequests" integer NOT NULL,
    "LastRequestId" uuid,
    "LastAttemptTaskId" uuid,
    "Reason" character varying(800),
    "CandidateSummary" character varying(4000),
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_StandingSpecialistHealths" PRIMARY KEY ("AgentId")
);

CREATE UNIQUE INDEX "IX_SpecialistAttempts_RequestId_Ordinal" ON "SpecialistAttempts" ("RequestId", "Ordinal");

CREATE UNIQUE INDEX "IX_SpecialistAttempts_TaskId" ON "SpecialistAttempts" ("TaskId");

CREATE UNIQUE INDEX "IX_SpecialistRequests_CheckedTaskId_CheckNumber" ON "SpecialistRequests" ("CheckedTaskId", "CheckNumber") WHERE "CheckedTaskId" IS NOT NULL AND "Purpose" = 0;

CREATE UNIQUE INDEX "IX_SpecialistRequests_QualificationCandidateId_QualificationAu~" ON "SpecialistRequests" ("QualificationCandidateId", "QualificationAuthorization") WHERE "QualificationCandidateId" IS NOT NULL AND "Purpose" = 1;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909015426_AddSpecialistRequestHealth', '9.0.21');

ALTER TABLE "AgentSessions" ADD "SpecialistLaunchEvidenceJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909021134_AddSpecialistLaunchEvidence', '9.0.21');

ALTER TABLE "SpecialistRequests" ADD "CallerPublishedAt" timestamp with time zone;

ALTER TABLE "SpecialistRequests" ADD "FactsSnapshotJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909024649_AddSpecialistCheckPublication', '9.0.21');

ALTER TABLE "StandingSpecialistHealths" ADD "LastRequestStartedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909030639_OrderSpecialistHealthRequests', '9.0.21');

ALTER TABLE "AgentSupervisionStates" ADD "ContinuityEvidence" character varying(1000);

ALTER TABLE "AgentSupervisionStates" ADD "ContinuityHeldAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "ContinuityReason" integer;

ALTER TABLE "AgentSupervisionStates" ADD "ContinuitySessionId" uuid;

ALTER TABLE "AgentSupervisionStates" ADD "LastObservedRestartSessionId" uuid;

ALTER TABLE "AgentSupervisionStates" ADD "LastObservedRestartStartedAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "RestartBackoffFailures" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentSessions" ADD "InteractiveLaunchCompletedAt" timestamp with time zone;

ALTER TABLE "AgentSessions" ADD "RestartFailureKind" integer;

ALTER TABLE "AgentSessions" ADD "StandingAgentId" uuid;

CREATE INDEX "IX_AgentSessions_StandingAgentId_CreatedAt" ON "AgentSessions" ("StandingAgentId", "CreatedAt");

UPDATE "AgentSupervisionStates"
SET "RestartBackoffFailures" = "ConsecutiveFailures", "ConsecutiveFailures" = 0;
WITH evidence AS (
    SELECT s."Id" AS session_id, a."Id" AS agent_id
    FROM "AgentSessions" s JOIN "Agents" a ON a."PersistentSessionId" = s."Id"::text
    WHERE NOT a."IsPoolDelegate"
    UNION
    SELECT t."AgentSessionId", a."Id" FROM "AgentTasks" t
    JOIN "Agents" a ON a."Id" = t."AgentId"
    WHERE NOT a."IsPoolDelegate" AND t."AgentSessionId" IS NOT NULL
    UNION
    SELECT i."SessionId", a."Id" FROM "AgentIncidents" i
    JOIN "Agents" a ON a."Id" = i."AgentId"
    WHERE NOT a."IsPoolDelegate" AND i."SessionId" IS NOT NULL AND i."Kind" IN (0, 2, 3)
), unique_owner AS (
    SELECT session_id, (array_agg(DISTINCT agent_id))[1] AS agent_id
    FROM evidence GROUP BY session_id HAVING count(DISTINCT agent_id) = 1
)
UPDATE "AgentSessions" s SET "StandingAgentId" = u.agent_id
FROM unique_owner u
WHERE s."Id" = u.session_id AND s."CardId" IS NULL AND s."WorktreeId" IS NULL
  AND NOT EXISTS (SELECT 1 FROM "Agents" a WHERE a."PersistentSessionId" = s."Id"::text
      AND (a."Id" <> u.agent_id OR a."IsPoolDelegate"));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260909204339_StandingSessionContinuity', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "SourceLandNotificationId" uuid;

ALTER TABLE "AgentTasks" ADD "CurrentLandRequestId" uuid;

ALTER TABLE "AgentTaskEvents" ADD "IsLandTerminal" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTaskEvents" ADD "LandRequestId" uuid;

CREATE TABLE "AgentTaskLandRequests" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "RequestedAt" timestamp with time zone NOT NULL,
    "VerifyFilter" character varying(400),
    "ReplyTo" integer NOT NULL,
    "ParentSessionId" uuid,
    "State" integer NOT NULL,
    "IsPending" boolean NOT NULL,
    "LandingOperationId" uuid,
    "TerminalEventId" uuid,
    "StartedAt" timestamp with time zone,
    "Attempt" integer NOT NULL,
    "LastAttemptAt" timestamp with time zone,
    "LastEvaluatedAt" timestamp with time zone NOT NULL,
    "LastProgressAt" timestamp with time zone NOT NULL,
    "HighestProgress" integer NOT NULL,
    "HoldReasonCode" character varying(100),
    "HoldDetail" character varying(2000),
    "HoldingTaskId" uuid,
    "HoldingTaskStatus" integer,
    "HeldSince" timestamp with time zone,
    "HoldEpisode" integer NOT NULL,
    "WarningAt" timestamp with time zone,
    "ErrorAt" timestamp with time zone,
    "ReconciliationError" text,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_AgentTaskLandRequests" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskLandRequests_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "AgentTaskLandNotifications" (
    "Id" uuid NOT NULL,
    "RequestId" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "LandingOperationId" uuid,
    "SourceEventId" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "ReplyTo" integer NOT NULL,
    "ParentSessionId" uuid,
    "Body" text NOT NULL,
    "ContentDigest" character varying(128) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "NextAttemptAt" timestamp with time zone NOT NULL,
    "EnqueueAttempts" integer NOT NULL,
    "State" integer NOT NULL,
    "LastErrorCode" text,
    "LastErrorAt" timestamp with time zone,
    "QueueMessageId" uuid,
    "EnqueuedAt" timestamp with time zone,
    "ConfirmedAt" timestamp with time zone,
    "ConfirmingPromptSequence" bigint,
    CONSTRAINT "PK_AgentTaskLandNotifications" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskLandNotifications_AgentTaskEvents_SourceEventId" FOREIGN KEY ("SourceEventId") REFERENCES "AgentTaskEvents" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_AgentTaskLandNotifications_AgentTaskLandRequests_RequestId" FOREIGN KEY ("RequestId") REFERENCES "AgentTaskLandRequests" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_SourceLandNotificationId" ON "SessionQueuedMessages" ("SourceLandNotificationId") WHERE "SourceLandNotificationId" IS NOT NULL;

CREATE UNIQUE INDEX "IX_AgentTaskEvents_LandRequestId" ON "AgentTaskEvents" ("LandRequestId") WHERE "IsLandTerminal" = TRUE;

CREATE INDEX "IX_AgentTaskLandNotifications_RequestId" ON "AgentTaskLandNotifications" ("RequestId");

CREATE UNIQUE INDEX "IX_AgentTaskLandNotifications_SourceEventId" ON "AgentTaskLandNotifications" ("SourceEventId");

CREATE INDEX "IX_AgentTaskLandNotifications_State_NextAttemptAt_Id" ON "AgentTaskLandNotifications" ("State", "NextAttemptAt", "Id");

CREATE INDEX "IX_AgentTaskLandRequests_IsPending_LastProgressAt" ON "AgentTaskLandRequests" ("IsPending", "LastProgressAt");

CREATE UNIQUE INDEX "IX_AgentTaskLandRequests_TaskId" ON "AgentTaskLandRequests" ("TaskId") WHERE "IsPending" = TRUE;

INSERT INTO "AgentTaskLandRequests"
    ("Id", "TaskId", "RequestedAt", "VerifyFilter", "ReplyTo", "ParentSessionId", "State", "IsPending",
     "StartedAt", "Attempt", "LastAttemptAt", "LastEvaluatedAt", "LastProgressAt", "HighestProgress", "HoldEpisode", "ConcurrencyToken")
SELECT gen_random_uuid(), "Id", "LandRequestedAt", "LandVerifyFilter", "ReplyTo", "ParentSessionId", 0, TRUE,
    "LandStartedAt", "LandAttempt", "LandStartedAt", "LandRequestedAt", "LandRequestedAt", -2, 0, gen_random_uuid()
FROM "AgentTasks" WHERE "LandRequestedAt" IS NOT NULL;
UPDATE "AgentTasks" t SET "CurrentLandRequestId" = r."Id"
FROM "AgentTaskLandRequests" r WHERE r."TaskId" = t."Id";

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260910003242_AddDurableLandDelivery', '9.0.21');

ALTER TABLE "AgentTaskLandNotifications" ADD "ConcurrencyToken" uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';

ALTER TABLE "AgentTaskLandNotifications" ADD "ErrorAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandNotifications" ADD "WarningAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260910010721_AddLandNotificationMonitoringConcurrency', '9.0.21');

ALTER TABLE "AgentTaskLandNotifications" ADD "IsLegacy" boolean NOT NULL DEFAULT FALSE;

CREATE TEMP TABLE c467_legacy_candidates ON COMMIT DROP AS
SELECT e."Id" AS event_id, e."AgentTaskId" AS task_id, e."At" AS event_at,
    q."Id" AS queue_id, q."AgentSessionId" AS session_id, q."Body" AS body,
    q."CreatedAt" AS queued_at,
    count(*) OVER (PARTITION BY e."Id") AS event_matches,
    count(*) OVER (PARTITION BY q."Id") AS queue_matches
FROM "AgentTaskEvents" e JOIN "AgentTasks" t ON t."Id" = e."AgentTaskId"
JOIN "SessionQueuedMessages" q ON q."AgentSessionId" = t."ParentSessionId"
    AND q."ConversationKey" = 'land:' || replace(t."Id"::text, '-', '')
    AND q."Origin" = 3 AND q."SourceLandNotificationId" IS NULL
    AND q."Body" = e."Detail" AND q."CreatedAt" >= e."At"
    AND q."CreatedAt" <= e."At" + interval '5 minutes'
WHERE e."LandRequestId" IS NULL AND e."Type" IN (21,22,24,29,30) AND t."ReplyTo" = 1
    AND NOT EXISTS (SELECT 1 FROM "AgentTaskLandNotifications" n WHERE n."SourceEventId" = e."Id");
CREATE TEMP TABLE c467_legacy_links ON COMMIT DROP AS
SELECT c.*, gen_random_uuid() AS request_id, gen_random_uuid() AS note_id,
    encode(sha256(convert_to(c.session_id::text || E'\n' || c.body, 'UTF8')), 'hex') AS digest
FROM c467_legacy_candidates c WHERE event_matches = 1 AND queue_matches = 1
    AND NOT EXISTS (SELECT 1 FROM "AgentTaskEvents" later
        WHERE later."AgentTaskId" = c.task_id AND later."Type" IN (21,22,24,29,30)
        AND (later."At", later."Id") > (c.event_at, c.event_id));
INSERT INTO "AgentTaskLandRequests" ("Id", "TaskId", "RequestedAt", "ReplyTo", "ParentSessionId",
    "State", "IsPending", "TerminalEventId", "Attempt", "LastEvaluatedAt", "LastProgressAt",
    "HighestProgress", "HoldEpisode", "ConcurrencyToken")
SELECT request_id, task_id, event_at, 1, session_id, 4, false, event_id, 0, event_at, event_at,
    -2, 0, gen_random_uuid() FROM c467_legacy_links;
INSERT INTO "AgentTaskLandNotifications" ("Id", "IsLegacy", "RequestId", "TaskId", "SourceEventId",
    "Kind", "ReplyTo", "ParentSessionId", "Body", "ContentDigest", "CreatedAt", "NextAttemptAt",
    "EnqueueAttempts", "State", "QueueMessageId", "EnqueuedAt", "ConcurrencyToken")
SELECT note_id, true, request_id, task_id, event_id, 3, 1, session_id, body, digest, event_at,
    event_at, 0, 2, queue_id, queued_at, gen_random_uuid() FROM c467_legacy_links;
UPDATE "SessionQueuedMessages" q SET "SourceLandNotificationId" = l.note_id,
    "SourceTaskId" = l.task_id, "ContentDigest" = l.digest, "NoteHeader" = split_part(l.body, E'\n', 1)
FROM c467_legacy_links l WHERE q."Id" = l.queue_id;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260910014917_AttachUnambiguousLegacyLandEvidence', '9.0.21');

ALTER TABLE "AgentTasks" ADD "SourceLandingOperationId" uuid;

ALTER TABLE "AgentTasks" ADD "SourceLandingSha" text;

ALTER TABLE "AgentTasks" ADD "VerificationBranchRemoved" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTasks" ADD "VerificationCleanupResidue" text;

ALTER TABLE "AgentTasks" ADD "VerificationCleanupSealJson" text;

ALTER TABLE "AgentTasks" ADD "VerificationCleanupStartedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "VerificationCreationJson" text;

ALTER TABLE "AgentTasks" ADD "VerificationCustodyContractVersion" integer;

ALTER TABLE "AgentTasks" ADD "VerificationDirectoryRemoved" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTasks" ADD "VerificationExecutionRevision" bigint NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "VerificationRegistrationRemoved" boolean NOT NULL DEFAULT FALSE;

CREATE TABLE "VerificationExecutions" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "SourceLandingOperationId" uuid NOT NULL,
    "SessionId" uuid NOT NULL,
    "AcceptedStartedAt" timestamp with time zone NOT NULL,
    "BindingJson" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "RunnerCallIntentAt" timestamp with time zone,
    "HostIdentityJson" text,
    "ReceiptBytes" bytea,
    "ReceiptDigest" text,
    "ReceiptImportedAt" timestamp with time zone,
    "CustodyReason" text,
    CONSTRAINT "PK_VerificationExecutions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_VerificationExecutions_AgentTaskLandings_SourceLandingOpera~" FOREIGN KEY ("SourceLandingOperationId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_VerificationExecutions_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_AgentTasks_SourceLandingOperationId" ON "AgentTasks" ("SourceLandingOperationId");

CREATE INDEX "IX_VerificationExecutions_SourceLandingOperationId" ON "VerificationExecutions" ("SourceLandingOperationId");

CREATE UNIQUE INDEX "IX_VerificationExecutions_TaskId_SessionId_AcceptedStartedAt" ON "VerificationExecutions" ("TaskId", "SessionId", "AcceptedStartedAt");

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_AgentTaskLandings_SourceLandingOperationId" FOREIGN KEY ("SourceLandingOperationId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260911073607_VerificationExecutionCustody', '9.0.21');

ALTER TABLE "StageOutcomes" ADD "ReviewedRepositoryPath" character varying(1000);

ALTER TABLE "StageOutcomes" ADD "ReviewedSourceRef" character varying(400);

ALTER TABLE "StageOutcomes" ADD "ReviewedSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "ApprovalKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "ApprovedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandRequests" ADD "CandidateSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "ExpectedSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "LocalBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RemoteSourceFingerprint" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RemoteSourceRef" character varying(400);

ALTER TABLE "AgentTaskLandRequests" ADD "RemoteSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RepositoryPathSnapshot" character varying(1000);

ALTER TABLE "AgentTaskLandRequests" ADD "ResolvedSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "ReviewEvidenceId" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "SchemaVersion" integer NOT NULL DEFAULT 1;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceAdvanceChildOperation" character varying(200);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceAdvanceChildProcessId" integer;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceAdvanceChildStartTicks" bigint;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceCommonDirectory" character varying(1000);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceFullRefSnapshot" character varying(400);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceGitDirectory" character varying(1000);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceObservationRef" character varying(400);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceObservedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceRefusalReason" character varying(200);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceRelationship" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceResolutionState" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceWorktreePath" character varying(1000);

ALTER TABLE "AgentTaskLandRequests" ADD "TargetFullRefSnapshot" character varying(400);

ALTER TABLE "AgentTaskLandRequests" ADD "WorktreePathSnapshot" character varying(1000);

ALTER TABLE "AgentTaskLandings" ADD "ApprovalKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandings" ADD "ApprovalLandRequestId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "ApprovedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "PreparationInputSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "PreviousPreparationOperationId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "ReviewEvidenceId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "ReviewedSourceSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "SourceRemoteFingerprint" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "SourceRemoteObservedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "SourceRemoteRef" character varying(400);

ALTER TABLE "AgentTaskLandings" ADD "SourceRemoteSha" character varying(64);

CREATE INDEX "IX_StageOutcomes_SubjectTaskId" ON "StageOutcomes" ("SubjectTaskId");

ALTER TABLE "AgentTaskLandRequests" ADD CONSTRAINT "CK_AgentTaskLandRequests_OidShape" CHECK (("ExpectedSourceSha" IS NULL OR ((length("ExpectedSourceSha") = 40 OR length("ExpectedSourceSha") = 64) AND "ExpectedSourceSha" ~ '^[0-9a-f]+$')) AND ("ResolvedSourceSha" IS NULL OR ((length("ResolvedSourceSha") = 40 OR length("ResolvedSourceSha") = 64) AND "ResolvedSourceSha" ~ '^[0-9a-f]+$')) AND ("LocalBeforeSha" IS NULL OR ((length("LocalBeforeSha") = 40 OR length("LocalBeforeSha") = 64) AND "LocalBeforeSha" ~ '^[0-9a-f]+$')) AND ("RemoteSourceSha" IS NULL OR ((length("RemoteSourceSha") = 40 OR length("RemoteSourceSha") = 64) AND "RemoteSourceSha" ~ '^[0-9a-f]+$')) AND ("CandidateSourceSha" IS NULL OR ((length("CandidateSourceSha") = 40 OR length("CandidateSourceSha") = 64) AND "CandidateSourceSha" ~ '^[0-9a-f]+$')));

ALTER TABLE "AgentTaskLandRequests" ADD CONSTRAINT "CK_AgentTaskLandRequests_V2Approval" CHECK ("SchemaVersion" <> 2 OR ("ExpectedSourceSha" IS NOT NULL AND (length("ExpectedSourceSha") = 40 OR length("ExpectedSourceSha") = 64) AND "ExpectedSourceSha" ~ '^[0-9a-f]+$'));

ALTER TABLE "AgentTaskLandings" ADD CONSTRAINT "CK_AgentTaskLandings_OidShape" CHECK (("OriginalSourceSha" = '' OR ((length("OriginalSourceSha") = 40 OR length("OriginalSourceSha") = 64) AND "OriginalSourceSha" ~ '^[0-9a-f]+$')) AND ("ReviewedSourceSha" IS NULL OR ((length("ReviewedSourceSha") = 40 OR length("ReviewedSourceSha") = 64) AND "ReviewedSourceSha" ~ '^[0-9a-f]+$')) AND ("PreparationInputSha" IS NULL OR ((length("PreparationInputSha") = 40 OR length("PreparationInputSha") = 64) AND "PreparationInputSha" ~ '^[0-9a-f]+$')) AND ("SourceRemoteSha" IS NULL OR ((length("SourceRemoteSha") = 40 OR length("SourceRemoteSha") = 64) AND "SourceRemoteSha" ~ '^[0-9a-f]+$')));

ALTER TABLE "AgentTaskLandings" ADD CONSTRAINT "CK_AgentTaskLandings_V2Approval" CHECK ("SchemaVersion" <> 2 OR ("ApprovalLandRequestId" IS NOT NULL AND "ReviewedSourceSha" IS NOT NULL));

ALTER TABLE "AgentTaskLandings" ADD CONSTRAINT "CK_AgentTaskLandings_V2ApprovalEquality" CHECK ("SchemaVersion" <> 2 OR "ReviewedSourceSha" = "OriginalSourceSha");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260911215645_AddLandSourceFreshnessApproval', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CompletionNoteDigest" text;

ALTER TABLE "AgentTasks" ADD "CompletionNoteQueuedAt" timestamp with time zone;

UPDATE "AgentTasks" t
SET "CompletionNoteQueuedAt" = s.queued_at,
    "CompletionNoteDigest" = s.digest
FROM (
    SELECT DISTINCT ON (m."SourceTaskId")
        m."SourceTaskId" AS task_id,
        m."CreatedAt" AS queued_at,
        m."ContentDigest" AS digest
    FROM "SessionQueuedMessages" m
    WHERE m."Origin" = 3
      AND m."SourceLandNotificationId" IS NULL
      AND m."SourceTaskId" IS NOT NULL
      AND m."Status" <> 2
    ORDER BY m."SourceTaskId", m."CreatedAt" DESC
) s
WHERE t."Id" = s.task_id
  AND t."CompletionNoteQueuedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260912122418_AddCompletionNoteDeliveryStamp', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CompletionProgressEvidenceJson" text;

ALTER TABLE "AgentTasks" ADD "ProgressBaselineJson" text;

ALTER TABLE "AgentTasks" ADD "RepairSourceTaskId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260912232950_AddAgentTaskRepairSourceProgress', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "FailureDiagnosticId" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "FailureExceptionType" character varying(200);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceDiagnosticCode" character varying(100);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceDiagnosticCommand" character varying(160);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceDiagnosticExceptionType" character varying(200);

ALTER TABLE "AgentTaskLandRequests" ADD "SourceDiagnosticExitCode" integer;

ALTER TABLE "AgentTaskLandRequests" ADD "TerminalFailureCode" character varying(100);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260913022817_AddLandFailureDiagnostics', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "PinRefreshKey" character varying(80);

ALTER TABLE "SessionQueuedMessages" ADD "PinRequestedHash" character varying(64);

ALTER TABLE "SessionQueuedMessages" ADD "PinRequestedLocationGeneration" integer;

ALTER TABLE "SessionQueuedMessages" ADD "PinRequestedRevision" integer;

ALTER TABLE "AgentSessions" ADD "PinLastNotifiedHash" character varying(64);

ALTER TABLE "AgentSessions" ADD "PinLastNotifiedLocationGeneration" integer;

ALTER TABLE "AgentSessions" ADD "PinLastNotifiedRevision" integer;

ALTER TABLE "AgentSessions" ADD "PinLaunchAbsolutePath" character varying(2000);

ALTER TABLE "AgentSessions" ADD "PinLaunchHash" character varying(64);

ALTER TABLE "AgentSessions" ADD "PinLaunchLocationGeneration" integer;

ALTER TABLE "AgentSessions" ADD "PinLaunchRevision" integer;

ALTER TABLE "AgentSessions" ADD "PinProjectionId" uuid;

ALTER TABLE "Agents" ADD "PinClaudeImportMode" integer NOT NULL DEFAULT 0;

CREATE TABLE "AgentPinCleanupRecords" (
    "Id" uuid NOT NULL,
    "OriginalAgentId" uuid NOT NULL,
    "CanonicalHost" character varying(200) NOT NULL,
    "CanonicalCwd" character varying(1000) NOT NULL,
    "TargetRelativePath" character varying(400) NOT NULL,
    "TargetAbsolutePath" character varying(1400) NOT NULL,
    "PathSchemaVersion" integer NOT NULL,
    "Status" integer NOT NULL,
    "Error" character varying(1000),
    "CreatedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    CONSTRAINT "PK_AgentPinCleanupRecords" PRIMARY KEY ("Id")
);

CREATE TABLE "AgentPinnedInstructions" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "Text" character varying(500) NOT NULL,
    "Source" integer NOT NULL,
    "SourceNamespace" character varying(64),
    "SourceKey" character varying(200),
    "SourceRef" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    "CreatedByUserId" uuid,
    "CreatedBySessionId" uuid,
    "RevokedAt" timestamp with time zone,
    "RevokedByUserId" uuid,
    "RevokedBySessionId" uuid,
    "SupersedesPinId" uuid,
    CONSTRAINT "PK_AgentPinnedInstructions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentPinnedInstructions_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentPinnedInstructionStates" (
    "AgentId" uuid NOT NULL,
    "Revision" integer NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "ContentHash" character varying(64) NOT NULL,
    "FirstUsedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentPinnedInstructionStates" PRIMARY KEY ("AgentId"),
    CONSTRAINT "FK_AgentPinnedInstructionStates_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentPinOperations" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "RequestId" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "Fingerprint" character varying(64) NOT NULL,
    "ResultPinId" uuid,
    "ResultRevokedPinId" uuid,
    "ResultRevision" integer NOT NULL,
    "ResultHash" character varying(64) NOT NULL,
    "CreatedNewRow" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentPinOperations" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentPinOperations_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentPinProjections" (
    "Id" uuid NOT NULL,
    "AgentId" uuid NOT NULL,
    "CanonicalHost" character varying(200) NOT NULL,
    "CanonicalCwd" character varying(1000) NOT NULL,
    "PathSchemaVersion" integer NOT NULL,
    "TargetRelativePath" character varying(400) NOT NULL,
    "TargetAbsolutePath" character varying(1400) NOT NULL,
    "LocationGeneration" integer NOT NULL,
    "DesiredRevision" integer NOT NULL,
    "ProjectedRevision" integer,
    "LastWrittenByteHash" character varying(64),
    "MarkerVersion" integer NOT NULL,
    "Status" integer NOT NULL,
    "Error" character varying(1000),
    "ImportStatus" integer NOT NULL,
    "ImportMode" integer NOT NULL,
    "ImportTarget" character varying(1400),
    "ImportOwnedStart" integer,
    "ImportOwnedLength" integer,
    "IntendedBeforeHash" character varying(64),
    "IntendedAfterHash" character varying(64),
    "HasConfiguredConsumer" boolean NOT NULL,
    "HasLiveSessionConsumer" boolean NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentPinProjections" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentPinProjections_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE TABLE "AgentPinReconciliations" (
    "AgentId" uuid NOT NULL,
    "DesiredRevision" integer NOT NULL,
    "DesiredHash" character varying(64) NOT NULL,
    "Status" integer NOT NULL,
    "Error" character varying(1000),
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentPinReconciliations" PRIMARY KEY ("AgentId"),
    CONSTRAINT "FK_AgentPinReconciliations_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_AgentSessionId_PinRefreshKey" ON "SessionQueuedMessages" ("AgentSessionId", "PinRefreshKey") WHERE "PinRefreshKey" IS NOT NULL;

CREATE INDEX "IX_AgentPinCleanupRecords_OriginalAgentId" ON "AgentPinCleanupRecords" ("OriginalAgentId");

CREATE UNIQUE INDEX "IX_AgentPinnedInstructions_ActiveSource" ON "AgentPinnedInstructions" ("AgentId", "SourceNamespace", "SourceKey") WHERE "RevokedAt" IS NULL AND "SourceNamespace" IS NOT NULL AND "SourceKey" IS NOT NULL;

CREATE INDEX "IX_AgentPinnedInstructions_AgentId" ON "AgentPinnedInstructions" ("AgentId");

CREATE UNIQUE INDEX "IX_AgentPinOperations_AgentId_RequestId" ON "AgentPinOperations" ("AgentId", "RequestId");

CREATE UNIQUE INDEX "IX_AgentPinProjections_AgentHostCwd" ON "AgentPinProjections" ("AgentId", "CanonicalHost", "CanonicalCwd");

CREATE UNIQUE INDEX "IX_AgentPinProjections_HostTarget" ON "AgentPinProjections" ("CanonicalHost", "TargetAbsolutePath");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260913121031_AddAgentPinnedInstructions', '9.0.21');

ALTER TABLE "AgentTasks" ADD "InternalDecisionAuditBaselineJson" jsonb;

ALTER TABLE "AgentTasks" ADD "InternalDecisionPolicyHash" character varying(64);

ALTER TABLE "AgentTasks" ADD "InternalDecisionPolicyJson" jsonb;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260913125821_AddAgentTaskInternalDecisionPolicy', '9.0.21');

ALTER TABLE "AgentTasks" ALTER COLUMN "InternalDecisionPolicyJson" TYPE text;

ALTER TABLE "AgentTasks" ALTER COLUMN "InternalDecisionAuditBaselineJson" TYPE text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260913130300_StoreInternalDecisionPolicyAsText', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "DeferredFromRunAttemptId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceAcceptedStartedAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceEvidence" character varying(500);

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceResult" integer;

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceResultAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "MaintenanceSlotActive" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "SessionQueuedMessages" ADD "SubmissionStartedAt" timestamp with time zone;

CREATE TABLE "RemoteControlModalEpisodes" (
    "Id" uuid NOT NULL,
    "SessionId" uuid NOT NULL,
    "AcceptedStartedAt" timestamp with time zone NOT NULL,
    "FirstObservedAt" timestamp with time zone NOT NULL,
    "LastObservedAt" timestamp with time zone NOT NULL,
    "ChildPid" integer,
    "BeforeOutputSequence" bigint,
    "AfterOutputSequence" bigint,
    "TranscriptCatchUpWatermark" bigint,
    "TranscriptWorking" boolean,
    "RelatedMaintenanceQueueId" uuid,
    "DismissalIntentAt" timestamp with time zone,
    "DismissalSentAt" timestamp with time zone,
    "DismissalVerifiedAt" timestamp with time zone,
    "DismissalResult" integer,
    "ResolvedAt" timestamp with time zone,
    "Resolution" integer,
    "LastTransition" character varying(80),
    "LastIncidentAt" timestamp with time zone,
    "ChannelBound" boolean NOT NULL,
    "ObservedEnqueueSequence" bigint,
    "ObservedDrainSequence" bigint,
    "ObservedPromptSequence" bigint,
    CONSTRAINT "PK_RemoteControlModalEpisodes" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RemoteControlModalEpisodes_AgentSessions_SessionId" FOREIGN KEY ("SessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_ActiveAutomaticArm" ON "SessionQueuedMessages" ("AgentSessionId", "MaintenanceAcceptedStartedAt") WHERE "MaintenanceSlotActive" = TRUE;

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_DeferredFromRunAttemptId" ON "SessionQueuedMessages" ("DeferredFromRunAttemptId") WHERE "DeferredFromRunAttemptId" IS NOT NULL;

CREATE UNIQUE INDEX "IX_RemoteControlModalEpisodes_OpenGeneration" ON "RemoteControlModalEpisodes" ("SessionId", "AcceptedStartedAt") WHERE "ResolvedAt" IS NULL;

CREATE INDEX "IX_RemoteControlModalEpisodes_ResolvedAt" ON "RemoteControlModalEpisodes" ("ResolvedAt");

UPDATE "SessionQueuedMessages"
SET "MaintenanceKind" = 2,
    "MaintenanceEvidence" = 'legacy-unclassified'
WHERE "MaintenanceKind" = 0
  AND "Status" IN (0, 1)
  AND "DeliveryVerdict" IS NULL
  AND split_part(regexp_replace(btrim("Body"), E'[\\t\\n\\r]+', ' ', 'g'), ' ', 1) = '/remote-control';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260914120000_Card0514RemoteControlModal', '9.0.21');

ALTER TABLE "AgentTasks" ADD "WorktreeBaseRef" character varying(300);

ALTER TABLE "AgentTasks" ADD "WorktreeBaseRequestedRef" character varying(300);

ALTER TABLE "AgentTasks" ADD "WorktreeBaseSource" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "WorktreeBaseTaskId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260914120530_AddWorktreeBaseSelection', '9.0.21');

ALTER TABLE "AgentTaskLandNotifications" ALTER COLUMN "RequestId" DROP NOT NULL;

CREATE TABLE "AgentTaskDispatchWarningIntents" (
    "Id" uuid NOT NULL,
    "DispatchEventId" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "WarningKey" character varying(100) NOT NULL,
    "NotificationId" uuid NOT NULL,
    "ReplyTo" integer NOT NULL,
    "ParentSessionId" uuid,
    "Detail" text NOT NULL,
    "Body" text NOT NULL,
    "ContentDigest" character varying(128) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "InitialState" integer NOT NULL,
    "MaterializedAt" timestamp with time zone,
    "MaterializationAttempts" integer NOT NULL,
    "NextAttemptAt" timestamp with time zone NOT NULL,
    "LastErrorCode" character varying(200),
    "LastErrorAt" timestamp with time zone,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_AgentTaskDispatchWarningIntents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskDispatchWarningIntents_AgentTaskEvents_DispatchEve~" FOREIGN KEY ("DispatchEventId") REFERENCES "AgentTaskEvents" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_AgentTaskDispatchWarningIntents_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_AgentTaskDispatchWarningIntents_DispatchEventId_WarningKey" ON "AgentTaskDispatchWarningIntents" ("DispatchEventId", "WarningKey");

CREATE INDEX "IX_AgentTaskDispatchWarningIntents_MaterializedAt_NextAttemptA~" ON "AgentTaskDispatchWarningIntents" ("MaterializedAt", "NextAttemptAt", "Id");

CREATE UNIQUE INDEX "IX_AgentTaskDispatchWarningIntents_NotificationId" ON "AgentTaskDispatchWarningIntents" ("NotificationId");

CREATE INDEX "IX_AgentTaskDispatchWarningIntents_TaskId" ON "AgentTaskDispatchWarningIntents" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260914120531_AddDispatchBaseWarningIntent', '9.0.21');

CREATE TABLE "WorktreeCleanupAttempts" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "RequestId" uuid NOT NULL,
    "OperationId" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "RepositoryPath" character varying(1000) NOT NULL,
    "WorktreePath" character varying(1000) NOT NULL,
    "CommonDirectory" character varying(1000) NOT NULL,
    "GitDirectory" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "TargetFullRef" character varying(400) NOT NULL,
    "SourceSha" character varying(64) NOT NULL,
    "TargetSha" character varying(64) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "InitialCommandId" uuid,
    "InitialIntentAt" timestamp with time zone,
    "InitialCompletedAt" timestamp with time zone,
    "RetryCommandId" uuid,
    "RetryIntentAt" timestamp with time zone,
    "RetryCompletedAt" timestamp with time zone,
    "FirstGitFailureJson" character varying(2048),
    "LastGitOutcomeJson" character varying(2048),
    "CaptureState" integer NOT NULL,
    "CaptureAt" timestamp with time zone,
    "CaptureJson" text,
    "Summary" character varying(600),
    "RetryReason" character varying(100),
    "FinalizedAt" timestamp with time zone,
    "TerminalEventId" uuid,
    "DirectoryGone" boolean NOT NULL,
    "Unregistered" boolean NOT NULL,
    "BranchDeleted" boolean NOT NULL,
    "Residue" character varying(400),
    CONSTRAINT "PK_WorktreeCleanupAttempts" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_WorktreeCleanupAttempts_CaptureBytes" CHECK ("CaptureJson" IS NULL OR octet_length("CaptureJson") <= 32768),
    CONSTRAINT "FK_WorktreeCleanupAttempts_AgentTaskEvents_TerminalEventId" FOREIGN KEY ("TerminalEventId") REFERENCES "AgentTaskEvents" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_WorktreeCleanupAttempts_AgentTaskLandRequests_RequestId" FOREIGN KEY ("RequestId") REFERENCES "AgentTaskLandRequests" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_WorktreeCleanupAttempts_AgentTaskLandings_OperationId" FOREIGN KEY ("OperationId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_WorktreeCleanupAttempts_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_WorktreeCleanupAttempts_OperationId_CreatedAt" ON "WorktreeCleanupAttempts" ("OperationId", "CreatedAt");

CREATE UNIQUE INDEX "IX_WorktreeCleanupAttempts_RequestId" ON "WorktreeCleanupAttempts" ("RequestId");

CREATE INDEX "IX_WorktreeCleanupAttempts_TaskId" ON "WorktreeCleanupAttempts" ("TaskId");

CREATE INDEX "IX_WorktreeCleanupAttempts_TerminalEventId" ON "WorktreeCleanupAttempts" ("TerminalEventId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260914211706_AddWorktreeCleanupAttempts', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "LastDeliveryGeneration" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260914233700_AddQueuedMessageDeliveryGeneration', '9.0.21');

ALTER TABLE "Projects" ADD "CommitOnSettle" boolean;

ALTER TABLE "AgentTasks" ADD "CommitBaselineSha" character varying(64);

ALTER TABLE "AgentTasks" ADD "CommitOnSettle" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260915113406_AddCommitOnSettlePolicy', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CommitUpstreamBaselineJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260915162521_AddCommitUpstreamBaseline', '9.0.21');

ALTER TABLE "Agents" ADD "HerdrLabelFollowSequence" bigint NOT NULL DEFAULT 0;

ALTER TABLE "Agents" ADD "HerdrLabelFollowSessionId" uuid;

ALTER TABLE "Agents" ADD "HerdrLabelFollowStartedAt" timestamp with time zone;

ALTER TABLE "Agents" ADD "HerdrPlacementEditToken" uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260916074258_AddHerdrLabelFollow', '9.0.21');

ALTER TABLE "StageOutcomes" ADD "CommissionedRound" integer;

ALTER TABLE "StageOutcomes" ADD "OrdinaryScopeCompleted" integer;

ALTER TABLE "StageOutcomes" ADD "VerificationProfileVersion" integer;

ALTER TABLE "Cards" ADD "CodeVerificationPolicy" integer NOT NULL DEFAULT 0;

ALTER TABLE "Cards" ADD "ReviewVerificationPolicy" integer NOT NULL DEFAULT 0;

ALTER TABLE "CardRevisions" ADD "CodeVerificationPolicy" integer;

ALTER TABLE "CardRevisions" ADD "ReviewVerificationPolicy" integer;

ALTER TABLE "AgentTasks" ADD "RequiresFinalVerificationReview" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTasks" ADD "VerificationAdmissionJson" text;

ALTER TABLE "AgentTasks" ADD "VerificationBaselineOutcomeId" uuid;

ALTER TABLE "AgentTasks" ADD "VerificationProfileVersion" integer;

ALTER TABLE "AgentTasks" ADD "VerificationRound" integer;

ALTER TABLE "AgentTasks" ADD "VerificationSubjectTaskId" uuid;

ALTER TABLE "AgentTaskLandNotifications" ADD "CompletionDeliveryJson" text;

ALTER TABLE "AgentTaskLandNotifications" ADD "CompletionSnapshotJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260917012003_AddVerificationProfile', '9.0.21');

ALTER TABLE "AgentSupervisionStates" ADD "ContinuityResumeFailures" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260918085842_AddContinuityResumeFailures', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "CleanupOnly" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTaskLandRequests" ADD "Origin" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "RequiredLandingOperationId" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "SweepRunId" uuid;

CREATE TABLE "TaskWorktreeRetirements" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "TaskId" uuid NOT NULL,
    "TaskAttempt" integer NOT NULL,
    "TerminalStatus" integer NOT NULL,
    "TaskCompletedAt" timestamp with time zone NOT NULL,
    "ReportDigest" character varying(64),
    "MissingReportReviewed" boolean NOT NULL,
    "ReleasedTaskRevision" uuid NOT NULL,
    "CallerSessionId" uuid,
    "CallerTaskId" uuid,
    "CallerIdentity" character varying(200) NOT NULL,
    "ReleaseReason" character varying(1000) NOT NULL,
    "ReleasedAt" timestamp with time zone NOT NULL,
    "HandoffDispositionJson" jsonb NOT NULL DEFAULT '[]',
    "RepositoryPath" character varying(1000) NOT NULL,
    "CommonDirectory" character varying(1000) NOT NULL,
    "WorktreePath" character varying(1000) NOT NULL,
    "GitDirectory" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "SourceSha" character varying(64) NOT NULL,
    "TargetFullRef" character varying(400) NOT NULL,
    "RemoteName" character varying(100) NOT NULL,
    "DestinationFullRef" character varying(400) NOT NULL,
    "RemoteFingerprint" character varying(64) NOT NULL,
    "ObservedTargetSha" character varying(64),
    "ResultPreservationPath" character varying(1000),
    "DeliverablePreservationPath" character varying(1000),
    "ClaimedAt" timestamp with time zone,
    "ClaimAttemptId" uuid,
    "CommandStartedAt" timestamp with time zone,
    "CommandIntentId" uuid,
    "DirectoryRemovedAt" timestamp with time zone,
    "RegistrationRemovedAt" timestamp with time zone,
    "BranchRemovedAt" timestamp with time zone,
    "RetirementCompletedAt" timestamp with time zone,
    "State" integer NOT NULL,
    "Active" boolean NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "LastReason" character varying(400),
    CONSTRAINT "PK_TaskWorktreeRetirements" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TaskWorktreeRetirements_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "WorkspaceUseReservations" (
    "Id" uuid NOT NULL,
    "Generation" integer NOT NULL,
    "CanonicalPath" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "CommonDirectory" character varying(1000) NOT NULL,
    "TaskId" uuid,
    "SessionId" uuid,
    "RetirementId" uuid,
    "Kind" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ReleasedAt" timestamp with time zone,
    "Active" boolean NOT NULL,
    CONSTRAINT "PK_WorkspaceUseReservations" PRIMARY KEY ("Id")
);

CREATE TABLE "WorktreeResidueCandidateCursors" (
    "Id" uuid NOT NULL,
    "CandidateKey" character varying(80) NOT NULL,
    "LastEvaluatedAt" timestamp with time zone NOT NULL,
    "NotBefore" timestamp with time zone,
    CONSTRAINT "PK_WorktreeResidueCandidateCursors" PRIMARY KEY ("Id")
);

CREATE TABLE "WorktreeResidueRuns" (
    "Id" uuid NOT NULL,
    "StartedAt" timestamp with time zone NOT NULL,
    "FinishedAt" timestamp with time zone,
    "Execute" boolean NOT NULL,
    "Preview" boolean NOT NULL,
    "ActionBudget" integer NOT NULL,
    "ActionsAccepted" integer NOT NULL,
    "Candidates" integer NOT NULL,
    "Held" integer NOT NULL,
    "Deferred" integer NOT NULL,
    "Queued" integer NOT NULL,
    "Refused" integer NOT NULL,
    "Partial" integer NOT NULL,
    "Removed" integer NOT NULL,
    "ProjectId" uuid,
    "BoardId" uuid,
    "Scope" character varying(200),
    CONSTRAINT "PK_WorktreeResidueRuns" PRIMARY KEY ("Id")
);

CREATE TABLE "TaskWorktreeRetirementAttempts" (
    "Id" uuid NOT NULL,
    "RetirementId" uuid NOT NULL,
    "SweepRunId" uuid,
    "AttemptNumber" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "StartedAt" timestamp with time zone,
    "FinishedAt" timestamp with time zone,
    "NotBefore" timestamp with time zone NOT NULL,
    "ReleasedTaskRevision" uuid NOT NULL,
    "CommandIntentId" uuid,
    "CommandIntentAt" timestamp with time zone,
    "CommandResult" character varying(400),
    "DirectoryRemoved" boolean,
    "RegistrationRemoved" boolean,
    "BranchRemoved" boolean,
    "Residue" character varying(400),
    CONSTRAINT "PK_TaskWorktreeRetirementAttempts" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TaskWorktreeRetirementAttempts_TaskWorktreeRetirements_Reti~" FOREIGN KEY ("RetirementId") REFERENCES "TaskWorktreeRetirements" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_TaskWorktreeRetirementAttempts_WorktreeResidueRuns_SweepRun~" FOREIGN KEY ("SweepRunId") REFERENCES "WorktreeResidueRuns" ("Id") ON DELETE SET NULL
);

CREATE TABLE "WorktreeResidueRunCandidates" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Lane" character varying(40) NOT NULL,
    "Outcome" character varying(40) NOT NULL,
    "ReasonCode" character varying(80) NOT NULL,
    "TaskId" uuid,
    "RetirementId" uuid,
    "LandingOperationId" uuid,
    "LandRequestId" uuid,
    "Path" character varying(1000),
    "Branch" character varying(400),
    "DirectoryRemoved" boolean,
    "RegistrationRemoved" boolean,
    "BranchRemoved" boolean,
    "EvaluatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_WorktreeResidueRunCandidates" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_WorktreeResidueRunCandidates_WorktreeResidueRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "WorktreeResidueRuns" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_TaskWorktreeRetirementAttempts_Retirement_Attempt" ON "TaskWorktreeRetirementAttempts" ("RetirementId", "AttemptNumber");

CREATE INDEX "IX_TaskWorktreeRetirementAttempts_SweepRunId" ON "TaskWorktreeRetirementAttempts" ("SweepRunId");

CREATE UNIQUE INDEX "IX_TaskWorktreeRetirements_TaskId_Attempt_Active" ON "TaskWorktreeRetirements" ("TaskId", "TaskAttempt") WHERE "Active" = TRUE;

CREATE INDEX "IX_WorkspaceUseReservations_Path_Ref_Kind_Active" ON "WorkspaceUseReservations" ("CanonicalPath", "SourceFullRef", "Kind") WHERE "Active" = TRUE;

CREATE UNIQUE INDEX "IX_WorktreeResidueCandidateCursors_CandidateKey" ON "WorktreeResidueCandidateCursors" ("CandidateKey");

CREATE INDEX "IX_WorktreeResidueRunCandidates_RunId" ON "WorktreeResidueRunCandidates" ("RunId");

CREATE INDEX "IX_WorktreeResidueRuns_StartedAt" ON "WorktreeResidueRuns" ("StartedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260919234842_AddCard0459WorktreeRetirement', '9.0.21');

ALTER TABLE "AgentSessions" ADD "RunnerCwd" character varying(1000);

ALTER TABLE "AgentSessions" ADD "RunnerId" character varying(64);

ALTER TABLE "AgentSessions" ADD "RunnerStoreId" uuid;

CREATE INDEX "IX_AgentSessions_RunnerId" ON "AgentSessions" ("RunnerId");

ALTER TABLE "AgentSessions" ADD CONSTRAINT "CK_AgentSessions_RunnerBinding_AllOrNone" CHECK (("RunnerId" IS NULL AND "RunnerStoreId" IS NULL AND "RunnerCwd" IS NULL) OR ("RunnerId" IS NOT NULL AND "RunnerStoreId" IS NOT NULL AND "RunnerCwd" IS NOT NULL));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260920091943_AddSessionRunnerBinding', '9.0.21');

ALTER TABLE "AgentSupervisionStates" ADD "ActiveCompactionRecoveryId" uuid;

ALTER TABLE "AgentSupervisionStates" ADD "CompactionRestartReceiptEligible" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentSupervisionStates" ADD "LastAutomaticCompactionRestartAt" timestamp with time zone;

CREATE TABLE "CheckCompactionRecoveries" (
    "Id" uuid NOT NULL,
    "PhysicalAgentId" uuid NOT NULL,
    "SessionId" uuid NOT NULL,
    "AcceptedStartedAt" timestamp with time zone NOT NULL,
    "BoundaryIdentity" character varying(200) NOT NULL,
    "BoundarySequence" bigint,
    "ContinuationSequence" bigint,
    "NativeContinuationIdentity" character varying(200),
    "OwningCheckTaskId" uuid,
    "OrdinaryPromptSequence" bigint,
    "BoundaryTimestamp" timestamp with time zone,
    "BoundaryCreatedAt" timestamp with time zone NOT NULL,
    "ContinuationTimestamp" timestamp with time zone,
    "ContinuationCreatedAt" timestamp with time zone NOT NULL,
    "ConfiguredThresholdMinutes" integer NOT NULL,
    "DetectedAt" timestamp with time zone NOT NULL,
    "ObservedAt" timestamp with time zone,
    "EvidenceJson" character varying(1000),
    "State" integer NOT NULL,
    "Reason" character varying(200),
    "AttemptId" uuid,
    "StopRequestedAt" timestamp with time zone,
    "StopOutcomeAt" timestamp with time zone,
    "ResumeSessionId" uuid,
    "ResumeAcceptedStartedAt" timestamp with time zone,
    "LaunchOutcome" character varying(200),
    "UsefulCheckTaskId" uuid,
    "CallerReceiptNotificationId" uuid,
    "ConfirmingPromptSequence" bigint,
    "ObservationBindingIdentity" character varying(400),
    "ObservationTranscriptRevision" bigint,
    "ObservationOutputRevision" bigint,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_CheckCompactionRecoveries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CheckCompactionRecoveries_Agents_PhysicalAgentId" FOREIGN KEY ("PhysicalAgentId") REFERENCES "Agents" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_CheckCompactionRecoveries_Agent_State" ON "CheckCompactionRecoveries" ("PhysicalAgentId", "State");

CREATE UNIQUE INDEX "IX_CheckCompactionRecoveries_Episode" ON "CheckCompactionRecoveries" ("PhysicalAgentId", "SessionId", "AcceptedStartedAt", "BoundaryIdentity");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260921213709_CheckCompactionRecovery', '9.0.21');

CREATE TABLE "LegacyCheckNotePublications" (
    "Id" uuid NOT NULL,
    "CheckedTaskId" uuid NOT NULL,
    "CheckedTaskAttempt" integer NOT NULL,
    "CheckedTaskDispatchedAt" timestamp with time zone NOT NULL,
    "CheckNumber" integer NOT NULL,
    "RecoveryId" uuid NOT NULL,
    "PhysicalAgentId" uuid NOT NULL,
    "InterpreterSessionId" uuid NOT NULL,
    "InterpreterAcceptedStartedAt" timestamp with time zone NOT NULL,
    "ParentSessionId" uuid NOT NULL,
    "CapturedAt" timestamp with time zone NOT NULL,
    "FactsSnapshotJson" text NOT NULL,
    "RenderContextJson" text NOT NULL,
    "InterpretationTaskId" uuid,
    "InterpretationDeadlineAt" timestamp with time zone NOT NULL,
    "InterpretationSnapshotJson" text,
    "State" integer NOT NULL,
    "SourceEventId" uuid NOT NULL,
    "NotificationId" uuid NOT NULL,
    "ProducedAt" timestamp with time zone,
    "Body" text,
    "ContentDigest" character varying(128),
    "EventDetail" character varying(4000),
    "SuppressionReason" character varying(400),
    "SuppressedAt" timestamp with time zone,
    "NextAttemptAt" timestamp with time zone NOT NULL,
    "LastError" character varying(400),
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_LegacyCheckNotePublications" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_LegacyCheckNotePublications_CheckCompactionRecoveries_Recov~" FOREIGN KEY ("RecoveryId") REFERENCES "CheckCompactionRecoveries" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_LegacyCheckNotePublications_Check" ON "LegacyCheckNotePublications" ("CheckedTaskId", "CheckedTaskAttempt", "CheckedTaskDispatchedAt", "CheckNumber");

CREATE UNIQUE INDEX "IX_LegacyCheckNotePublications_Event" ON "LegacyCheckNotePublications" ("SourceEventId");

CREATE UNIQUE INDEX "IX_LegacyCheckNotePublications_Notification" ON "LegacyCheckNotePublications" ("NotificationId");

CREATE INDEX "IX_LegacyCheckNotePublications_RecoveryId" ON "LegacyCheckNotePublications" ("RecoveryId");

CREATE UNIQUE INDEX "IX_LegacyCheckNotePublications_Run" ON "LegacyCheckNotePublications" ("InterpretationTaskId") WHERE "InterpretationTaskId" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260921223235_LegacyCheckNotePublication', '9.0.21');

ALTER TABLE "LegacyCheckNotePublications" ADD CONSTRAINT "CK_LegacyCheckNotePublications_ProducedComplete" CHECK ("State" <> 1 OR ("Body" IS NOT NULL AND length(btrim("Body")) > 0 AND "ContentDigest" IS NOT NULL AND "ProducedAt" IS NOT NULL));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260922085002_LegacyCheckNoteProducedComplete', '9.0.21');

ALTER TABLE "AgentTasks" ADD "RemoteWorktreePath" character varying(1000);

ALTER TABLE "AgentTasks" ADD "RemoteWorktreeResidue" character varying(1000);

ALTER TABLE "AgentTasks" ADD "RunnerId" character varying(64);

ALTER TABLE "Agents" ADD "RunnerId" character varying(64);

CREATE INDEX "IX_AgentTasks_RunnerId" ON "AgentTasks" ("RunnerId");

CREATE INDEX "IX_Agents_RunnerId" ON "Agents" ("RunnerId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260922175617_AddRunnerBoundRouting', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DispatchNotBeforeAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "RemotePrepFailures" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260923225802_AddRemotePrepBackoff', '9.0.21');

CREATE TABLE "ExpectationEpisodes" (
    "Id" uuid NOT NULL,
    "DirectiveId" character varying(100) NOT NULL,
    "Kind" integer NOT NULL,
    "SubjectKey" character varying(400) NOT NULL,
    "FirstObservedAt" timestamp with time zone NOT NULL,
    "LastObservedAt" timestamp with time zone NOT NULL,
    "ResolvedAt" timestamp with time zone,
    "Evidence" character varying(2000) NOT NULL,
    "ConfigDigest" character varying(64) NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_ExpectationEpisodes" PRIMARY KEY ("Id")
);

CREATE TABLE "ExpectationNudges" (
    "Id" uuid NOT NULL,
    "DirectiveId" character varying(100) NOT NULL,
    "Ordinal" integer NOT NULL,
    "EpisodeIdsJson" text NOT NULL,
    "EvidenceSnapshot" character varying(2000) NOT NULL,
    "Body" character varying(8000) NOT NULL,
    "BodyDigest" character varying(64) NOT NULL,
    "DestinationSessionId" uuid,
    "DestinationGeneration" timestamp with time zone,
    "BaselineSequence" bigint,
    "AttemptState" integer NOT NULL,
    "ReceiptAt" timestamp with time zone,
    "AnsweredAt" timestamp with time zone,
    "OperatorOutboxState" integer NOT NULL,
    "OperatorChannelId" uuid,
    "OperatorPublishedAt" timestamp with time zone,
    "OperatorAttemptCount" integer NOT NULL,
    "OperatorNextAttemptAt" timestamp with time zone,
    "OperatorLastError" character varying(400),
    "AuditCommentId" uuid NOT NULL,
    "CheckEventIdsJson" text NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_ExpectationNudges" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_ExpectationNudges_Body" CHECK (length(btrim("Body")) > 0 AND length("BodyDigest") = 64),
    CONSTRAINT "CK_ExpectationNudges_Ordinal" CHECK ("Ordinal" >= 1),
    CONSTRAINT "FK_ExpectationNudges_CardComments_AuditCommentId" FOREIGN KEY ("AuditCommentId") REFERENCES "CardComments" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "ExpectationWatchStates" (
    "Id" uuid NOT NULL,
    "DirectiveId" character varying(100) NOT NULL,
    "ConfigDigest" character varying(64) NOT NULL,
    "LastSuccessfulScanAt" timestamp with time zone,
    "NextNudgeAt" timestamp with time zone,
    "LastObservationError" character varying(400),
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_ExpectationWatchStates" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_ExpectationEpisodes_Directive_Resolved" ON "ExpectationEpisodes" ("DirectiveId", "ResolvedAt");

CREATE UNIQUE INDEX "IX_ExpectationEpisodes_Open" ON "ExpectationEpisodes" ("DirectiveId", "Kind", "SubjectKey") WHERE "ResolvedAt" IS NULL;

CREATE INDEX "IX_ExpectationNudges_AuditCommentId" ON "ExpectationNudges" ("AuditCommentId");

CREATE UNIQUE INDEX "IX_ExpectationNudges_Directive_Ordinal" ON "ExpectationNudges" ("DirectiveId", "Ordinal");

CREATE INDEX "IX_ExpectationNudges_PendingDelivery" ON "ExpectationNudges" ("OperatorOutboxState", "OperatorNextAttemptAt") WHERE "OperatorOutboxState" = 1;

CREATE UNIQUE INDEX "IX_ExpectationWatchStates_DirectiveId" ON "ExpectationWatchStates" ("DirectiveId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260924093013_AddExpectationWatchdogLedger', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "RemoteSpillBody" text;

ALTER TABLE "SessionQueuedMessages" ADD "RemoteSpillRelativePath" character varying(160);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260924120000_AddQueuedRemoteSpillBodies', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "HoldNotificationOwnerKey" character varying(200);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260924151156_AddLandHoldNotificationOwner', '9.0.21');

ALTER TABLE "AgentTaskLandings" ADD "CanonicalAdvanceReason" character varying(400);

ALTER TABLE "AgentTaskLandings" ADD "CanonicalAdvanceStartedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "CanonicalAdvancedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "LandWorkspaceReadyAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "LandWorktreePath" character varying(1024);

ALTER TABLE "AgentTaskLandings" ADD "LocalTargetBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "SourceLocalSha" character varying(64);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925014042_AddDedicatedLandWorktree', '9.0.21');

ALTER TABLE "Agents" ADD "PoolKillRetries" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925044814_AddAgentPoolKillRetries', '9.0.21');

COMMIT;

DO $retry$
BEGIN
    IF to_regclass('"IX_TranscriptEntries_AgentSessionId_Uuid_invalid"') IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_AgentSessionId_Uuid_invalid"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        RAISE EXCEPTION 'Unexpected relation at migration cleanup name: IX_TranscriptEntries_AgentSessionId_Uuid_invalid';
    END IF;
    IF EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_AgentSessionId_Uuid"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        ALTER INDEX "IX_TranscriptEntries_AgentSessionId_Uuid" RENAME TO "IX_TranscriptEntries_AgentSessionId_Uuid_invalid";
    END IF;
END
$retry$;

DROP INDEX CONCURRENTLY IF EXISTS "IX_TranscriptEntries_AgentSessionId_Uuid_invalid";

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_TranscriptEntries_AgentSessionId_Uuid"
ON "TranscriptEntries" ("AgentSessionId", "Uuid") INCLUDE ("Kind") WHERE "Uuid" IS NOT NULL;

DO $retry$
BEGIN
    IF to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Sequence_invalid"') IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Sequence_invalid"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        RAISE EXCEPTION 'Unexpected relation at migration cleanup name: IX_TranscriptEntries_End_AgentSessionId_Sequence_invalid';
    END IF;
    IF EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Sequence"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        ALTER INDEX "IX_TranscriptEntries_End_AgentSessionId_Sequence" RENAME TO "IX_TranscriptEntries_End_AgentSessionId_Sequence_invalid";
    END IF;
END
$retry$;

DROP INDEX CONCURRENTLY IF EXISTS "IX_TranscriptEntries_End_AgentSessionId_Sequence_invalid";

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_TranscriptEntries_End_AgentSessionId_Sequence"
ON "TranscriptEntries" ("AgentSessionId", "Sequence") WHERE "Kind" IN ('TurnEnd', 'SessionRestartBoundary')
OR ("Kind" = 'CompactBoundary' AND "Text" IS NOT NULL AND strpos("Text", '(manual)') > 0)
OR ("Kind" = 'UserPrompt' AND "Text" IS NOT NULL AND "Text" LIKE '[Request interrupted%');

DO $retry$
BEGIN
    IF to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Timestamp_invalid"') IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Timestamp_invalid"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        RAISE EXCEPTION 'Unexpected relation at migration cleanup name: IX_TranscriptEntries_End_AgentSessionId_Timestamp_invalid';
    END IF;
    IF EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_End_AgentSessionId_Timestamp"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        ALTER INDEX "IX_TranscriptEntries_End_AgentSessionId_Timestamp" RENAME TO "IX_TranscriptEntries_End_AgentSessionId_Timestamp_invalid";
    END IF;
END
$retry$;

DROP INDEX CONCURRENTLY IF EXISTS "IX_TranscriptEntries_End_AgentSessionId_Timestamp_invalid";

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_TranscriptEntries_End_AgentSessionId_Timestamp"
ON "TranscriptEntries" ("AgentSessionId", "Timestamp") WHERE ("Kind" IN ('TurnEnd', 'SessionRestartBoundary')
OR ("Kind" = 'CompactBoundary' AND "Text" IS NOT NULL AND strpos("Text", '(manual)') > 0)
OR ("Kind" = 'UserPrompt' AND "Text" IS NOT NULL AND "Text" LIKE '[Request interrupted%')) AND "Timestamp" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925081051_AddTranscriptHotPathIndexes', '9.0.21');

START TRANSACTION;
CREATE EXTENSION IF NOT EXISTS pg_stat_statements;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925120000_EnablePgStatStatements', '9.0.21');

CREATE INDEX "IX_SessionQueuedMessages_CompletionWakeup" ON "SessionQueuedMessages" ("Id") WHERE "Status" = 0 AND "DeliveryAttempts" = 0 AND "SourceTaskId" IS NOT NULL AND "ContentDigest" IS NOT NULL;

CREATE INDEX "IX_AgentTasks_MissingCompletionNote" ON "AgentTasks" ("Id") WHERE "CompletionNoteQueuedAt" IS NULL AND "SourceLandingOperationId" IS NOT NULL AND "ParentSessionId" IS NOT NULL AND "ReplyTo" = 1 AND "Result" IS NOT NULL AND "Status" IN (4, 5, 6);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925150636_AddCompletionRecoveryIndexes', '9.0.21');

ALTER TABLE "Cards" ADD "RequiredPlatform" integer NOT NULL DEFAULT 0;

ALTER TABLE "CardRevisions" ADD "RequiredPlatform" integer;

ALTER TABLE "AgentTasks" ADD "ObservedPlatform" character varying(16);

ALTER TABLE "AgentTasks" ADD "PlacementReason" character varying(400);

ALTER TABLE "AgentTasks" ADD "RequiredPlatform" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "RequirementSource" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "RunnerDefaultsRevision" bigint;

ALTER TABLE "AgentTasks" ADD "RunnerSelectionSource" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925161319_AddTaskPlatformPlacement', '9.0.21');

CREATE TABLE "RunnerRoutingSettings" (
    "Id" character varying(32) NOT NULL,
    "Revision" bigint NOT NULL,
    "GlobalRunnerId" character varying(64),
    "UpdatedAt" timestamp with time zone NOT NULL,
    "LastReason" character varying(400),
    "LastProvenance" character varying(32),
    "LastCallerTaskId" uuid,
    CONSTRAINT "PK_RunnerRoutingSettings" PRIMARY KEY ("Id")
);

CREATE TABLE "RunnerKindDefaults" (
    "Id" uuid NOT NULL,
    "SettingsId" character varying(32) NOT NULL,
    "AgentKind" integer NOT NULL,
    "RunnerId" character varying(64) NOT NULL,
    CONSTRAINT "PK_RunnerKindDefaults" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RunnerKindDefaults_RunnerRoutingSettings_SettingsId" FOREIGN KEY ("SettingsId") REFERENCES "RunnerRoutingSettings" ("Id") ON DELETE CASCADE
);

CREATE TABLE "RunnerRoutingRevisions" (
    "Id" uuid NOT NULL,
    "SettingsId" character varying(32) NOT NULL,
    "Revision" bigint NOT NULL,
    "PreviousRevision" bigint,
    "SnapshotJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "Reason" character varying(400) NOT NULL,
    "Provenance" character varying(32) NOT NULL,
    "CallerTaskId" uuid,
    CONSTRAINT "PK_RunnerRoutingRevisions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_RunnerRoutingRevisions_RunnerRoutingSettings_SettingsId" FOREIGN KEY ("SettingsId") REFERENCES "RunnerRoutingSettings" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_RunnerKindDefaults_SettingsId_AgentKind" ON "RunnerKindDefaults" ("SettingsId", "AgentKind");

CREATE UNIQUE INDEX "IX_RunnerRoutingRevisions_SettingsId_Revision" ON "RunnerRoutingRevisions" ("SettingsId", "Revision");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260925162412_AddRuntimeRunnerDefaults', '9.0.21');

CREATE TABLE "SessionRunnerStates" (
    "RunnerId" character varying(64) NOT NULL,
    "Draining" boolean NOT NULL,
    "DrainedAt" timestamp with time zone,
    "DrainReason" character varying(200),
    "RedirectTo" character varying(64),
    "RetireWhenIdle" boolean NOT NULL,
    "IdleObservedAt" timestamp with time zone,
    "RetiredAt" timestamp with time zone,
    "RetireReason" character varying(200),
    "UpdatedAt" timestamp with time zone NOT NULL,
    "UpdatedByTaskId" uuid,
    CONSTRAINT "PK_SessionRunnerStates" PRIMARY KEY ("RunnerId")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260926023339_AddSessionRunnerStates', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryAdoptedAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryLocalBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryMode" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryOwnerRemoteAfterSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryOwnerRemoteBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryOwnerStatus" integer;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryRelationship" character varying(40);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoverySourceFingerprint" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoverySourceFullRef" character varying(400);

ALTER TABLE "AgentTaskLandRequests" ADD "RecoverySourceTaskId" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryStartBaseSha" character varying(64);

ALTER TABLE "AgentTaskLandRequests" ADD "SupersedesRequestId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryLocalBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "RecoveryMode" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryOwnerRemoteAfterSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "RecoveryOwnerRemoteBeforeSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "RecoveryOwnerStatus" integer;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryRelationship" character varying(40);

ALTER TABLE "AgentTaskLandings" ADD "RecoverySourceFullRef" character varying(400);

ALTER TABLE "AgentTaskLandings" ADD "RecoverySourceTaskId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryStartBaseSha" character varying(64);

ALTER TABLE "AgentTaskLandings" ADD "SupersedesRequestId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260926143830_AddReviewedLandRecovery', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "SourceChannelInboundId" uuid;

CREATE TABLE "ChannelInbounds" (
    "Id" uuid NOT NULL,
    "Provider" character varying(50) NOT NULL,
    "ConversationId" character varying(200) NOT NULL,
    "NativeMessageId" character varying(200) NOT NULL,
    "EnvelopeJson" text,
    "AgentId" uuid,
    "ChatChannelId" uuid,
    "QueueMessageId" uuid,
    "AcceptedAt" timestamp with time zone NOT NULL,
    "TransferredAt" timestamp with time zone,
    "WakeTimeoutIncidentAt" timestamp with time zone,
    CONSTRAINT "PK_ChannelInbounds" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_SourceChannelInboundId" ON "SessionQueuedMessages" ("SourceChannelInboundId") WHERE "SourceChannelInboundId" IS NOT NULL;

CREATE INDEX "IX_ChannelInbounds_AgentId_QueueMessageId_AcceptedAt" ON "ChannelInbounds" ("AgentId", "QueueMessageId", "AcceptedAt");

CREATE UNIQUE INDEX "IX_ChannelInbounds_Provider_ConversationId_NativeMessageId" ON "ChannelInbounds" ("Provider", "ConversationId", "NativeMessageId");

CREATE INDEX "IX_ChannelInbounds_QueueMessageId" ON "ChannelInbounds" ("QueueMessageId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260926145015_AddDurableChannelInbounds', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryPatchesContained" boolean;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryUncontainedPatches" text;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryPatchesContained" boolean;

ALTER TABLE "AgentTaskLandings" ADD "RecoveryUncontainedPatches" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260926150408_AddRecoveryPatchEvidence', '9.0.21');

DROP INDEX "IX_ChannelInbounds_AgentId_QueueMessageId_AcceptedAt";

ALTER TABLE "ChannelInbounds" ADD "AcceptanceSequence" bigint GENERATED BY DEFAULT AS IDENTITY;

CREATE INDEX "IX_ChannelInbounds_AgentId_QueueMessageId_AcceptanceSequence" ON "ChannelInbounds" ("AgentId", "QueueMessageId", "AcceptanceSequence");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260926155328_AddChannelInboundAcceptanceSequence', '9.0.21');

ALTER TABLE "ChannelInbounds" ADD "ContinuityHoldIncidentAt" timestamp with time zone;

ALTER TABLE "ChannelInbounds" ADD "LivenessHoldIncidentAt" timestamp with time zone;

ALTER TABLE "ChannelInbounds" ADD "SuspensionHoldIncidentAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260927095230_ChannelInboundHoldIncidents', '9.0.21');

DELETE FROM "CardWorkflowStages"; DELETE FROM "CardWorkflowRuns";

ALTER TABLE "CardWorkflowRuns" DROP CONSTRAINT "FK_CardWorkflowRuns_Agents_AgentId";

ALTER TABLE "CardWorkflowRuns" DROP CONSTRAINT "FK_CardWorkflowRuns_WorkflowTemplates_WorkflowTemplateId";

DROP INDEX "IX_CardWorkflowRuns_CardId";

DROP INDEX "IX_CardWorkflowRuns_WorkflowTemplateId";

ALTER TABLE "CardWorkflowStages" DROP COLUMN "ExecutorType";

ALTER TABLE "CardWorkflowStages" DROP COLUMN "GateRequired";

ALTER TABLE "CardWorkflowStages" DROP COLUMN "ModelName";

ALTER TABLE "CardWorkflowStages" DROP COLUMN "SystemPrompt";

ALTER TABLE "CardWorkflowRuns" DROP COLUMN "WorkflowDefinitionSnapshot";

ALTER TABLE "CardWorkflowRuns" DROP COLUMN "WorkflowTemplateId";

DROP INDEX "IX_CardWorkflowRuns_AgentId";

ALTER TABLE "CardWorkflowRuns" DROP COLUMN "AgentId";

ALTER TABLE "Projects" ADD "DefaultPipelineDefinitionId" uuid;

ALTER TABLE "CardWorkflowStages" ADD "AllowedNextJson" jsonb NOT NULL DEFAULT '[]';

ALTER TABLE "CardWorkflowStages" ADD "BundleKey" character varying(100) NOT NULL DEFAULT '';

ALTER TABLE "CardWorkflowStages" ADD "Role" integer NOT NULL DEFAULT 0;

ALTER TABLE "CardWorkflowRuns" ADD "PipelineDefinitionId" uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';

ALTER TABLE "CardWorkflowRuns" ADD "PipelineDefinitionRevisionId" uuid NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';

ALTER TABLE "Boards" ADD "PipelineDefinitionId" uuid;

ALTER TABLE "AgentTasks" ADD "CardWorkflowStageId" uuid;

CREATE TABLE "PipelineDefinitionRevisions" (
    "Id" uuid NOT NULL,
    "DefinitionId" uuid NOT NULL,
    "RevisionNumber" integer NOT NULL,
    "StagesJson" jsonb NOT NULL,
    "ContentHash" character(8) NOT NULL,
    "ChangeNote" character varying(400),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_PipelineDefinitionRevisions" PRIMARY KEY ("Id"),
    CONSTRAINT "AK_PipelineDefinitionRevisions_DefinitionId_Id" UNIQUE ("DefinitionId", "Id"),
    CONSTRAINT "CK_PipelineDefinitionRevisions_RevisionNumber_Positive" CHECK ("RevisionNumber" > 0)
);

CREATE TABLE "PipelineDefinitions" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "Source" integer NOT NULL,
    "ActiveRevisionId" uuid,
    "ArchivedAt" timestamp with time zone,
    "ArchivedReason" character varying(2000),
    "ArchivedBy" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_PipelineDefinitions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_PipelineDefinitions_PipelineDefinitionRevisions_Id_ActiveRe~" FOREIGN KEY ("Id", "ActiveRevisionId") REFERENCES "PipelineDefinitionRevisions" ("DefinitionId", "Id")
);

CREATE INDEX "IX_Projects_DefaultPipelineDefinitionId" ON "Projects" ("DefaultPipelineDefinitionId");

CREATE UNIQUE INDEX "IX_CardWorkflowStages_RunId_Role" ON "CardWorkflowStages" ("CardWorkflowRunId", "Role");

CREATE UNIQUE INDEX "IX_CardWorkflowRuns_CardId_Open" ON "CardWorkflowRuns" ("CardId") WHERE "Status" IN (0, 1);

CREATE INDEX "IX_CardWorkflowRuns_PipelineDefinitionId" ON "CardWorkflowRuns" ("PipelineDefinitionId");

CREATE INDEX "IX_CardWorkflowRuns_PipelineDefinitionRevisionId" ON "CardWorkflowRuns" ("PipelineDefinitionRevisionId");

CREATE INDEX "IX_Boards_PipelineDefinitionId" ON "Boards" ("PipelineDefinitionId");

CREATE INDEX "IX_AgentTasks_CardWorkflowStageId" ON "AgentTasks" ("CardWorkflowStageId");

CREATE UNIQUE INDEX "IX_PipelineDefinitionRevisions_DefinitionId_RevisionNumber" ON "PipelineDefinitionRevisions" ("DefinitionId", "RevisionNumber");

CREATE INDEX "IX_PipelineDefinitions_Id_ActiveRevisionId" ON "PipelineDefinitions" ("Id", "ActiveRevisionId");

CREATE UNIQUE INDEX "IX_PipelineDefinitions_Name" ON "PipelineDefinitions" ("Name");

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_CardWorkflowStages_CardWorkflowStageId" FOREIGN KEY ("CardWorkflowStageId") REFERENCES "CardWorkflowStages" ("Id") ON DELETE SET NULL;

ALTER TABLE "Boards" ADD CONSTRAINT "FK_Boards_PipelineDefinitions_PipelineDefinitionId" FOREIGN KEY ("PipelineDefinitionId") REFERENCES "PipelineDefinitions" ("Id") ON DELETE RESTRICT;

ALTER TABLE "CardWorkflowRuns" ADD CONSTRAINT "FK_CardWorkflowRuns_PipelineDefinitionRevisions_PipelineDefini~" FOREIGN KEY ("PipelineDefinitionRevisionId") REFERENCES "PipelineDefinitionRevisions" ("Id") ON DELETE RESTRICT;

ALTER TABLE "CardWorkflowRuns" ADD CONSTRAINT "FK_CardWorkflowRuns_PipelineDefinitions_PipelineDefinitionId" FOREIGN KEY ("PipelineDefinitionId") REFERENCES "PipelineDefinitions" ("Id") ON DELETE RESTRICT;

ALTER TABLE "Projects" ADD CONSTRAINT "FK_Projects_PipelineDefinitions_DefaultPipelineDefinitionId" FOREIGN KEY ("DefaultPipelineDefinitionId") REFERENCES "PipelineDefinitions" ("Id") ON DELETE RESTRICT;

ALTER TABLE "PipelineDefinitionRevisions" ADD CONSTRAINT "FK_PipelineDefinitionRevisions_PipelineDefinitions_DefinitionId" FOREIGN KEY ("DefinitionId") REFERENCES "PipelineDefinitions" ("Id") ON DELETE CASCADE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260927161251_AddPipelineDefinitions', '9.0.21');

ALTER TABLE "AgentTasks" ADD "RequestedWorktreeBaseMode" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "RequestedWorktreeBaseTaskId" uuid;

ALTER TABLE "AgentTasks" ADD "WorktreeBaseBranch" character varying(300);

ALTER TABLE "AgentTasks" ADD "WorktreeBasePreviewJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260927190326_AddCardWorktreeBaseContinuity', '9.0.21');

ALTER TABLE "ChatChannels" ADD "OutboundAgentProfile" character varying(100);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260927192647_AddChannelOutboundProfile', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "ChannelOutboundDeliveryId" uuid;

ALTER TABLE "AgentTasks" ADD "OutboundDeliveryId" uuid;

CREATE TABLE "ChannelOutboundDeliveries" (
    "Id" uuid NOT NULL,
    "SourceKey" character varying(64) NOT NULL,
    "ChannelId" uuid NOT NULL,
    "ProjectId" uuid NOT NULL,
    "InboundAgentId" uuid NOT NULL,
    "SourceSessionId" uuid NOT NULL,
    "PromptSequence" bigint NOT NULL,
    "FirstTextSequence" bigint NOT NULL,
    "LastTextSequence" bigint NOT NULL,
    "SendKind" character varying(32) NOT NULL,
    "SourceTaskId" uuid,
    "ProfileName" character varying(100) NOT NULL,
    "ConverterAgentId" uuid NOT NULL,
    "PromptRevision" character varying(64) NOT NULL,
    "PromptText" text NOT NULL,
    "Trigger" character varying(32) NOT NULL,
    "MaxPending" integer NOT NULL,
    "InputPath" character varying(2048) NOT NULL,
    "InputSha256" character varying(64) NOT NULL,
    "OutputPath" character varying(2048),
    "OutputSha256" character varying(64),
    "ConversionTaskId" uuid,
    "State" integer NOT NULL,
    "Version" bigint NOT NULL,
    "LeaseOwner" uuid,
    "LeaseUntil" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL,
    "DeadlineAt" timestamp with time zone NOT NULL,
    "PublishedAt" timestamp with time zone,
    "PublicationAttempts" integer NOT NULL,
    "FailureReason" character varying(500),
    "ConversionOutcome" character varying(32),
    CONSTRAINT "PK_ChannelOutboundDeliveries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ChannelOutboundDeliveries_ChatChannels_ChannelId" FOREIGN KEY ("ChannelId") REFERENCES "ChatChannels" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_SessionQueuedMessages_ChannelOutboundDeliveryId" ON "SessionQueuedMessages" ("ChannelOutboundDeliveryId");

CREATE UNIQUE INDEX "IX_AgentTasks_OutboundDeliveryId" ON "AgentTasks" ("OutboundDeliveryId") WHERE "OutboundDeliveryId" IS NOT NULL;

CREATE INDEX "IX_ChannelOutboundDeliveries_ChannelId_CreatedAt" ON "ChannelOutboundDeliveries" ("ChannelId", "CreatedAt");

CREATE UNIQUE INDEX "IX_ChannelOutboundDeliveries_SourceKey" ON "ChannelOutboundDeliveries" ("SourceKey");

CREATE INDEX "IX_ChannelOutboundDeliveries_State_LeaseUntil" ON "ChannelOutboundDeliveries" ("State", "LeaseUntil");

ALTER TABLE "AgentTasks" ADD CONSTRAINT "FK_AgentTasks_ChannelOutboundDeliveries_OutboundDeliveryId" FOREIGN KEY ("OutboundDeliveryId") REFERENCES "ChannelOutboundDeliveries" ("Id") ON DELETE RESTRICT;

ALTER TABLE "SessionQueuedMessages" ADD CONSTRAINT "FK_SessionQueuedMessages_ChannelOutboundDeliveries_ChannelOutb~" FOREIGN KEY ("ChannelOutboundDeliveryId") REFERENCES "ChannelOutboundDeliveries" ("Id") ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260927195749_AddChannelOutboundDelivery', '9.0.21');

CREATE TABLE "AgentTaskDecisionQuestions" (
    "Id" uuid NOT NULL,
    "AgentTaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "AgentSessionId" uuid NOT NULL,
    "RequestId" uuid NOT NULL,
    "CanonicalPayloadJson" text NOT NULL,
    "PayloadHash" character varying(64) NOT NULL,
    "PolicyVersion" integer,
    "PolicyHash" character varying(64),
    "GrantId" character varying(64),
    "Disposition" integer NOT NULL,
    "Reason" character varying(64) NOT NULL,
    "Answer" character varying(500),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTaskDecisionQuestions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_AgentTaskDecisionQuestions_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_AgentTaskDecisionQuestions_AgentTasks_AgentTaskId" FOREIGN KEY ("AgentTaskId") REFERENCES "AgentTasks" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentTaskDecisionQuestions_AgentSessionId" ON "AgentTaskDecisionQuestions" ("AgentSessionId");

CREATE UNIQUE INDEX "IX_AgentTaskDecisionQuestions_AgentTaskId_Attempt_RequestId" ON "AgentTaskDecisionQuestions" ("AgentTaskId", "Attempt", "RequestId");

CREATE INDEX "IX_AgentTaskDecisionQuestions_AgentTaskId_CreatedAt" ON "AgentTaskDecisionQuestions" ("AgentTaskId", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928074154_AddAgentTaskDecisionQuestions', '9.0.21');

CREATE TABLE "HostBudgets" (
    "HostId" character varying(64) NOT NULL,
    "MaxInFlight" integer,
    "Reason" character varying(400) NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "Revision" integer NOT NULL,
    CONSTRAINT "PK_HostBudgets" PRIMARY KEY ("HostId")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928091422_AddHostBudgets', '9.0.21');

ALTER TABLE "ExpectationNudges" ADD "AnswerDueAt" timestamp with time zone;

ALTER TABLE "ExpectationNudges" ADD "AnsweredSequence" bigint;

ALTER TABLE "ExpectationNudges" ADD "AttemptStartedAt" timestamp with time zone;

ALTER TABLE "ExpectationNudges" ADD "ConfigDigest" character varying(64) NOT NULL DEFAULT '';

ALTER TABLE "ExpectationNudges" ADD "OperatorClaimExpiresAt" timestamp with time zone;

ALTER TABLE "ExpectationNudges" ADD "OperatorClaimToken" uuid;

ALTER TABLE "ExpectationNudges" ADD "OperatorFirstDueAt" timestamp with time zone;

ALTER TABLE "ExpectationNudges" ADD "OperatorLastAttemptAt" timestamp with time zone;

ALTER TABLE "ExpectationNudges" ADD "OperatorPageBody" text;

ALTER TABLE "ExpectationNudges" ADD "OperatorPageConversationId" character varying(300);

ALTER TABLE "ExpectationNudges" ADD "OperatorPageDigest" character varying(64);

ALTER TABLE "ExpectationNudges" ADD "OperatorPageProvider" character varying(100);

ALTER TABLE "ExpectationNudges" ADD "OperatorPublicationOrdinal" integer NOT NULL DEFAULT 0;

ALTER TABLE "ExpectationNudges" ADD "ReceiptSequence" bigint;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928194025_ExtendExpectationWatchdog', '9.0.21');

ALTER TABLE "AgentTaskEvents" ADD "AgentSessionId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928195039_AddAgentTaskDispatchSessionEvidence', '9.0.21');

ALTER TABLE "ExpectationWatchStates" ADD "NoteOutboxCursorAt" timestamp with time zone;

ALTER TABLE "ExpectationWatchStates" ADD "NoteOutboxCursorId" uuid;

ALTER TABLE "ExpectationWatchStates" ADD "NoteQueueCursorAt" timestamp with time zone;

ALTER TABLE "ExpectationWatchStates" ADD "NoteQueueCursorId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928204726_AddExpectationNoteCursors', '9.0.21');

ALTER TABLE "Projects" ADD "DefaultWorkerWorkspace" text;

ALTER TABLE "AgentTasks" ADD "WorkspaceSource" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260928211739_Card0458WorkerWorkspaceDefault', '9.0.21');

ALTER TABLE "TranscriptEntries" ADD "ApiErrorTimeZoneId" character varying(100);

ALTER TABLE "ApiErrorRecoveries" ADD "ResetAtUtc" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260930084325_AddQuotaRefusalEvidence', '9.0.21');

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20260930180023_QuotaRecoveryXminConcurrency', '9.0.21');

ALTER TABLE "StageOutcomes" ADD "ReviewedSourceClean" boolean;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261001052023_AddReviewSourceClean', '9.0.21');

ALTER TABLE "AgentTaskLandRequests" ADD "LastWriterAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandRequests" ADD "LastWriterOperation" character varying(80);

ALTER TABLE "AgentTaskLandRequests" ADD "LastWriterToken" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "RecoveryWitnessRequestId" uuid;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261002061449_AddLandRequestWriterProvenance', '9.0.21');

ALTER TABLE "AgentTaskEvents" ADD "InputBody" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261002101556_AddAgentTaskEventInputBody', '9.0.21');

CREATE TABLE "HostCleanupHolds" (
    "Id" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "HostId" character varying(64) NOT NULL,
    "StorageId" character varying(200) NOT NULL,
    "CanonicalPath" character varying(4000),
    "TaskId" uuid,
    "OwnerGeneration" character varying(200),
    "UnresolvedTaskPrefix" character varying(64),
    "Reason" character varying(400) NOT NULL,
    "Creator" character varying(200) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "ExpiresAt" timestamp with time zone NOT NULL,
    "DisposedAt" timestamp with time zone,
    "DispositionReason" character varying(400),
    "Revision" uuid NOT NULL,
    CONSTRAINT "PK_HostCleanupHolds" PRIMARY KEY ("Id")
);

CREATE TABLE "HostCleanupRuns" (
    "Id" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "HostId" character varying(64) NOT NULL,
    "StorageId" character varying(200) NOT NULL,
    "RunnerStoreId" character varying(200) NOT NULL,
    "ProcessBootId" character varying(200) NOT NULL,
    "SourceSha" character varying(64) NOT NULL,
    "ConfigDigest" character varying(64) NOT NULL,
    "PlanDigest" character varying(64) NOT NULL,
    "ReceiptDigest" character varying(64),
    "LocalDate" date NOT NULL,
    "Daily" boolean NOT NULL,
    "Execute" boolean NOT NULL,
    "Complete" boolean NOT NULL,
    "Status" character varying(64) NOT NULL,
    "PlannedAt" timestamp with time zone NOT NULL,
    "FinishedAt" timestamp with time zone,
    "SampledAt" timestamp with time zone,
    "SampleComplete" boolean NOT NULL,
    "NamespaceAllocatedBytes" bigint,
    "DiskCapacityBytes" bigint,
    "FreeBytesBefore" bigint,
    "FreeBytesAfter" bigint,
    "AttemptLimit" integer NOT NULL,
    "ByteLimit" bigint NOT NULL,
    "Attempts" integer NOT NULL,
    "ReservedBytes" bigint NOT NULL,
    "ReclaimedBytes" bigint NOT NULL,
    "EligibleWorktreeBytes" bigint NOT NULL,
    "NextCursor" character varying(1000),
    "InvalidationPending" boolean NOT NULL,
    CONSTRAINT "PK_HostCleanupRuns" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_HostCleanupRuns_Budget" CHECK ("AttemptLimit" > 0 AND "ByteLimit" > 0 AND "Attempts" >= 0 AND "Attempts" <= "AttemptLimit" AND "ReservedBytes" >= 0 AND "ReservedBytes" <= "ByteLimit" AND "ReclaimedBytes" >= 0 AND "EligibleWorktreeBytes" >= 0)
);

CREATE TABLE "HostMaintenanceActivities" (
    "StorageId" character varying(200) NOT NULL,
    "HostId" character varying(64) NOT NULL,
    "Epoch" bigint NOT NULL,
    "CustodyReconciled" boolean NOT NULL,
    "MaintenanceIntentId" uuid,
    "MaintenanceKind" character varying(64),
    "MaintenanceRequestedAt" timestamp with time zone,
    "CleanupOperationId" uuid,
    "WorkerStoreId" character varying(200),
    "WorkerBootId" character varying(200),
    "WorkerPid" integer,
    "WorkerStartToken" bigint,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "Revision" uuid NOT NULL,
    CONSTRAINT "PK_HostMaintenanceActivities" PRIMARY KEY ("StorageId")
);

CREATE TABLE "HostCleanupCandidates" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Ordinal" integer NOT NULL,
    "CanonicalPath" character varying(4000) NOT NULL,
    "StorageId" character varying(200) NOT NULL,
    "FileId" character varying(200),
    "OwnerGeneration" character varying(200),
    "TaskId" uuid,
    "SessionId" uuid,
    "Family" character varying(64) NOT NULL,
    "Worktree" boolean NOT NULL,
    "Disposition" character varying(32) NOT NULL,
    "ReasonCode" character varying(64) NOT NULL,
    "ContentClass" character varying(32) NOT NULL,
    "ExistingOwner" character varying(64) NOT NULL,
    "OwnerRefusalCode" character varying(64),
    "Branch" character varying(300),
    "SourceSha" character varying(64),
    "PushedSha" character varying(64),
    "TargetSha" character varying(64),
    "NewestWriteAt" timestamp with time zone,
    "ScanComplete" boolean NOT NULL,
    "LogicalBytes" bigint,
    "AllocatedBytes" bigint,
    "ReservedBytes" bigint,
    "Outcome" character varying(64),
    "ReclaimedBytes" bigint NOT NULL,
    CONSTRAINT "PK_HostCleanupCandidates" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_HostCleanupCandidates_WorktreeInventory" CHECK ("ReclaimedBytes" >= 0 AND (NOT "Worktree" OR ("ReclaimedBytes" = 0 AND "ReservedBytes" IS NULL AND ("Outcome" IS NULL OR "Outcome" = 'inventory_only')))),
    CONSTRAINT "FK_HostCleanupCandidates_HostCleanupRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "HostCleanupRuns" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_HostCleanupCandidates_RunId_Ordinal" ON "HostCleanupCandidates" ("RunId", "Ordinal");

CREATE INDEX "IX_HostCleanupHolds_BoardId_StorageId_DisposedAt" ON "HostCleanupHolds" ("BoardId", "StorageId", "DisposedAt");

CREATE INDEX "IX_HostCleanupRuns_BoardId_HostId_PlannedAt" ON "HostCleanupRuns" ("BoardId", "HostId", "PlannedAt");

CREATE UNIQUE INDEX "IX_HostCleanupRuns_StorageId_LocalDate" ON "HostCleanupRuns" ("StorageId", "LocalDate") WHERE "Daily" = TRUE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261002145938_AddHostCleanup', '9.0.21');

CREATE TABLE "CardWorktreeCleanups" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "DoneRevisionId" uuid NOT NULL,
    "DoneAt" timestamp with time zone NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "LastDiscoveredAt" timestamp with time zone,
    CONSTRAINT "PK_CardWorktreeCleanups" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardWorktreeCleanups_CardRevisions_DoneRevisionId" FOREIGN KEY ("DoneRevisionId") REFERENCES "CardRevisions" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardWorktreeCleanups_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "CardWorktreeCleanupTargets" (
    "Id" uuid NOT NULL,
    "CleanupId" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "TaskAttempt" integer NOT NULL,
    "WorkspaceIdentity" character varying(64) NOT NULL,
    "RepositoryPath" character varying(1000) NOT NULL,
    "WorktreePath" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "RetirementId" uuid,
    "LandingOperationId" uuid,
    "ExclusionReason" character varying(100),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardWorktreeCleanupTargets" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardWorktreeCleanupTargets_AgentTaskLandings_LandingOperati~" FOREIGN KEY ("LandingOperationId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardWorktreeCleanupTargets_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardWorktreeCleanupTargets_CardWorktreeCleanups_CleanupId" FOREIGN KEY ("CleanupId") REFERENCES "CardWorktreeCleanups" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardWorktreeCleanupTargets_TaskWorktreeRetirements_Retireme~" FOREIGN KEY ("RetirementId") REFERENCES "TaskWorktreeRetirements" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "CardWorktreeCleanupEndpoints" (
    "Id" uuid NOT NULL,
    "TargetId" uuid NOT NULL,
    "EndpointIdentity" character varying(64) NOT NULL,
    "RunnerId" character varying(200),
    "RunnerStoreId" character varying(200),
    "RepositoryPath" character varying(1000) NOT NULL,
    "WorktreePath" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "SourceSha" character varying(64),
    "CommonDirectory" character varying(1000),
    "GitDirectory" character varying(1000),
    "ReportDigest" character varying(64),
    "OperationId" uuid,
    "RequestDigest" character varying(64),
    "IntentAt" timestamp with time zone,
    "State" integer NOT NULL,
    "Reason" character varying(100),
    "Attempts" integer NOT NULL,
    "NextAttemptAt" timestamp with time zone,
    "Retryable" boolean NOT NULL,
    "DirectoryRemoved" boolean,
    "RegistrationRemoved" boolean,
    "BranchRemoved" boolean,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ConcurrencyToken" uuid NOT NULL,
    CONSTRAINT "PK_CardWorktreeCleanupEndpoints" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardWorktreeCleanupEndpoints_CardWorktreeCleanupTargets_Tar~" FOREIGN KEY ("TargetId") REFERENCES "CardWorktreeCleanupTargets" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_CardWorktreeCleanupEndpoints_OperationId" ON "CardWorktreeCleanupEndpoints" ("OperationId");

CREATE UNIQUE INDEX "IX_CardWorktreeCleanupEndpoints_TargetId_EndpointIdentity" ON "CardWorktreeCleanupEndpoints" ("TargetId", "EndpointIdentity");

CREATE UNIQUE INDEX "IX_CardWorktreeCleanups_CardId_DoneRevisionId" ON "CardWorktreeCleanups" ("CardId", "DoneRevisionId");

CREATE INDEX "IX_CardWorktreeCleanups_DoneRevisionId" ON "CardWorktreeCleanups" ("DoneRevisionId");

CREATE UNIQUE INDEX "IX_CardWorktreeCleanupTargets_CleanupId_TaskId_TaskAttempt_Wor~" ON "CardWorktreeCleanupTargets" ("CleanupId", "TaskId", "TaskAttempt", "WorkspaceIdentity");

CREATE INDEX "IX_CardWorktreeCleanupTargets_LandingOperationId" ON "CardWorktreeCleanupTargets" ("LandingOperationId");

CREATE INDEX "IX_CardWorktreeCleanupTargets_RetirementId" ON "CardWorktreeCleanupTargets" ("RetirementId");

CREATE INDEX "IX_CardWorktreeCleanupTargets_TaskId" ON "CardWorktreeCleanupTargets" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261004011911_CompletedCardWorktreeCleanup', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "ChannelReplyDiscoveryClosedAt" timestamp with time zone;

ALTER TABLE "ChannelOutboundDeliveries" ADD "CaptureJson" text;

ALTER TABLE "ChannelOutboundDeliveries" ADD "FailureEpisode" integer NOT NULL DEFAULT 0;

ALTER TABLE "ChannelOutboundDeliveries" ADD "FailureReportedEpisode" integer NOT NULL DEFAULT 0;

ALTER TABLE "ChannelOutboundDeliveries" ADD "MetadataAppliedAt" timestamp with time zone;

ALTER TABLE "ChannelOutboundDeliveries" ADD "NextAttemptAt" timestamp with time zone;

ALTER TABLE "ChannelOutboundDeliveries" ADD "PreparationAttempts" integer NOT NULL DEFAULT 0;

ALTER TABLE "ChannelOutboundDeliveries" ADD "PreparationDeadlineAt" timestamp with time zone;

ALTER TABLE "ChannelOutboundDeliveries" ADD "PublicationAttemptBudgetBase" integer NOT NULL DEFAULT 0;

ALTER TABLE "ChannelOutboundDeliveries" ADD "ReservedThroughSequence" bigint;

ALTER TABLE "ChannelOutboundDeliveries" ADD "RootDeliveryId" uuid;

ALTER TABLE "ChannelOutboundDeliveries" ADD "TailClosedAt" timestamp with time zone;

UPDATE "ChannelOutboundDeliveries"
SET "MetadataAppliedAt" = COALESCE("PublishedAt", "CreatedAt")
WHERE "State" = 4;

CREATE INDEX "IX_ChannelOutboundDeliveries_MetadataRepair" ON "ChannelOutboundDeliveries" ("PublishedAt", "Id") WHERE "State" = 4 AND "MetadataAppliedAt" IS NULL;

CREATE UNIQUE INDEX "IX_ChannelOutboundDeliveries_RootIdentity" ON "ChannelOutboundDeliveries" ("SourceSessionId", "PromptSequence", "ChannelId") WHERE "CaptureJson" IS NOT NULL AND "RootDeliveryId" IS NULL AND "SendKind" IN ('main', 'machine');

CREATE INDEX "IX_ChannelOutboundDeliveries_RootLookup" ON "ChannelOutboundDeliveries" ("SourceSessionId", "PromptSequence", "ChannelId");

CREATE INDEX "IX_ChannelOutboundDeliveries_State_NextAttemptAt" ON "ChannelOutboundDeliveries" ("State", "NextAttemptAt");

CREATE UNIQUE INDEX "IX_ChannelOutboundDeliveries_TailStart" ON "ChannelOutboundDeliveries" ("RootDeliveryId", "FirstTextSequence") WHERE "RootDeliveryId" IS NOT NULL;

ALTER TABLE "ChannelOutboundDeliveries" ADD CONSTRAINT "FK_ChannelOutboundDeliveries_ChannelOutboundDeliveries_RootDel~" FOREIGN KEY ("RootDeliveryId") REFERENCES "ChannelOutboundDeliveries" ("Id") ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261004231302_ExtendChannelOutboundRecovery', '9.0.21');

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswer" text;

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswerAcceptedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswerId" uuid;

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswerReleaseId" uuid;

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswerRoundId" uuid;

ALTER TABLE "AgentTasks" ADD "ReleasedSeatAnswerTargetAttempt" integer;

CREATE TABLE "RunnerSeatReleases" (
    "Id" uuid NOT NULL,
    "RunnerId" character varying(200) NOT NULL,
    "RunnerStoreId" uuid NOT NULL,
    "SessionId" uuid NOT NULL,
    "AcceptedStartedAt" timestamp with time zone NOT NULL,
    "TaskId" uuid,
    "Attempt" integer,
    "AgentId" uuid,
    "SettlementEventId" uuid,
    "SettlementRevision" uuid,
    "SettledAt" timestamp with time zone,
    "State" integer NOT NULL,
    "Revision" bigint NOT NULL,
    "ActionId" uuid,
    "ReasonCode" character varying(64) NOT NULL,
    "OutcomeCode" character varying(64),
    "ObservationToken" character varying(200),
    "BindingIdentity" character varying(200),
    "FileRevision" character varying(200),
    "TranscriptRevision" bigint,
    "FirstStableObservedAt" timestamp with time zone,
    "LastObservedAt" timestamp with time zone,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "ConfirmedAt" timestamp with time zone,
    CONSTRAINT "PK_RunnerSeatReleases" PRIMARY KEY ("Id")
);

CREATE UNIQUE INDEX "IX_RunnerSeatReleases_ActionId" ON "RunnerSeatReleases" ("ActionId");

CREATE UNIQUE INDEX "IX_RunnerSeatReleases_RunnerId_RunnerStoreId_SessionId_Accepte~" ON "RunnerSeatReleases" ("RunnerId", "RunnerStoreId", "SessionId", "AcceptedStartedAt");

CREATE INDEX "IX_RunnerSeatReleases_State_UpdatedAt" ON "RunnerSeatReleases" ("State", "UpdatedAt");

CREATE INDEX "IX_RunnerSeatReleases_TaskId_Attempt" ON "RunnerSeatReleases" ("TaskId", "Attempt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261005121558_AddRunnerSeatReleases', '9.0.21');

CREATE TABLE "AgentTaskParks" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "BlockEventId" uuid NOT NULL,
    "TaskConcurrencyToken" uuid NOT NULL,
    "AgentId" uuid,
    "SessionId" uuid,
    "RunnerId" character varying(200),
    "RunnerStoreId" uuid,
    "AcceptedStartedAt" timestamp with time zone,
    "Workspace" integer NOT NULL,
    "WorktreeId" uuid,
    "WorktreePath" text,
    "RemoteWorktreePath" text,
    "FullRef" character varying(1024),
    "BaselineSha" character varying(64),
    "RepositoryIdentity" character varying(200),
    "EndpointFingerprint" character varying(200),
    "SourceSha" character varying(64),
    "VerifiedRemoteSha" character varying(64),
    "PublicationReceiptId" uuid,
    "PublicationReceiptDigest" character varying(64),
    "RunnerSeatReleaseId" uuid,
    "ReportReference" text,
    "ReportDigest" character varying(64),
    "TranscriptSequence" bigint,
    "BlockedAt" timestamp with time zone NOT NULL,
    "CompletedAt" timestamp with time zone,
    "State" integer NOT NULL,
    "HeldFromState" integer,
    "ReasonCode" character varying(64) NOT NULL,
    "Revision" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "PublishedAt" timestamp with time zone,
    "ReleasePendingAt" timestamp with time zone,
    "ParkedAt" timestamp with time zone,
    "NextAttemptAt" timestamp with time zone,
    "SyncState" integer NOT NULL,
    "SyncSourceSha" character varying(64),
    "SyncReasonCode" character varying(64),
    "SyncAttempts" integer NOT NULL,
    "SyncNextAttemptAt" timestamp with time zone,
    "SourceReadyAt" timestamp with time zone,
    "ResumeInputEventId" uuid,
    "ResumeAttempt" integer,
    "ResumeSessionId" uuid,
    "ResumePendingAt" timestamp with time zone,
    "ResumedAt" timestamp with time zone,
    CONSTRAINT "PK_AgentTaskParks" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_AgentTaskParks_AgentId" ON "AgentTaskParks" ("AgentId");

CREATE UNIQUE INDEX "IX_AgentTaskParks_PublicationReceiptId" ON "AgentTaskParks" ("PublicationReceiptId");

CREATE INDEX "IX_AgentTaskParks_RunnerSeatReleaseId" ON "AgentTaskParks" ("RunnerSeatReleaseId");

CREATE INDEX "IX_AgentTaskParks_State_NextAttemptAt" ON "AgentTaskParks" ("State", "NextAttemptAt");

CREATE INDEX "IX_AgentTaskParks_SyncState_SyncNextAttemptAt" ON "AgentTaskParks" ("SyncState", "SyncNextAttemptAt");

CREATE UNIQUE INDEX "IX_AgentTaskParks_TaskId_Attempt_BlockEventId" ON "AgentTaskParks" ("TaskId", "Attempt", "BlockEventId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261005222935_AddAgentTaskParks', '9.0.21');

CREATE TABLE "HostOccupancySamples" (
    "Id" uuid NOT NULL,
    "HostId" character varying(200) NOT NULL,
    "SampledAt" timestamp with time zone NOT NULL,
    "InventoryState" character varying(32) NOT NULL,
    "InventoryReason" character varying(256),
    "InFlight" integer NOT NULL,
    "DispatchedWorking" integer NOT NULL,
    "Sessions" integer NOT NULL,
    "PendingLaunch" integer NOT NULL,
    "InFlightMirrors" integer NOT NULL,
    "IdleSeats" integer NOT NULL,
    "PooledWarmSeats" integer NOT NULL,
    "OrphanSlots" integer NOT NULL,
    "EffectiveLimit" integer,
    "DeclaredCapacity" integer,
    "OldestIdleSince" timestamp with time zone,
    CONSTRAINT "PK_HostOccupancySamples" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_HostOccupancySamples_HostId_SampledAt" ON "HostOccupancySamples" ("HostId", "SampledAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261006064548_AddHostOccupancySamples', '9.0.21');

ALTER TABLE "AgentTaskParks" ADD "LegacyDiscovery" boolean NOT NULL DEFAULT FALSE;

CREATE TABLE "BlockedTaskParkReclaimCursors" (
    "Id" integer NOT NULL,
    "AfterTaskId" uuid,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_BlockedTaskParkReclaimCursors" PRIMARY KEY ("Id")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261006154102_AddBlockedTaskParkLegacyReclaim', '9.0.21');

CREATE TABLE "AgentTaskSyncDebts" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "SettlementEventId" uuid NOT NULL,
    "RunnerId" character varying(200),
    "WorktreePath" text,
    "RemoteWorktreePath" text,
    "RepositoryPath" character varying(1000),
    "FullRef" character varying(1024),
    "BaselineSha" character varying(64),
    "SourceSha" character varying(64),
    "DesktopBeforeSha" character varying(64),
    "EndpointFingerprint" character varying(200),
    "State" integer NOT NULL,
    "ReasonCode" character varying(64) NOT NULL,
    "Attempts" integer NOT NULL,
    "NextAttemptAt" timestamp with time zone,
    "SourceReadyAt" timestamp with time zone,
    "ConfirmedSha" character varying(64),
    "Revision" bigint NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_AgentTaskSyncDebts" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_AgentTaskSyncDebts_State_NextAttemptAt" ON "AgentTaskSyncDebts" ("State", "NextAttemptAt");

CREATE UNIQUE INDEX "IX_AgentTaskSyncDebts_TaskId_Attempt" ON "AgentTaskSyncDebts" ("TaskId", "Attempt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261006212209_AddAgentTaskSyncDebts', '9.0.21');

CREATE TABLE "DispatchConcurrencySettings" (
    "Id" uuid NOT NULL,
    "ScopeKey" character varying(64) NOT NULL,
    "ProjectId" uuid,
    "SchemaVersion" integer NOT NULL,
    "OverridesJson" jsonb NOT NULL,
    "SeedJson" jsonb,
    "Revision" bigint NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "LastReason" character varying(400) NOT NULL,
    "LastProvenance" character varying(32) NOT NULL,
    "LastCallerTaskId" uuid,
    CONSTRAINT "PK_DispatchConcurrencySettings" PRIMARY KEY ("Id")
);

CREATE TABLE "DispatchConcurrencyRevisions" (
    "Id" uuid NOT NULL,
    "SettingsId" uuid NOT NULL,
    "Revision" bigint NOT NULL,
    "PreviousRevision" bigint,
    "SnapshotJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "Reason" character varying(400) NOT NULL,
    "Provenance" character varying(32) NOT NULL,
    "CallerTaskId" uuid,
    CONSTRAINT "PK_DispatchConcurrencyRevisions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_DispatchConcurrencyRevisions_DispatchConcurrencySettings_Se~" FOREIGN KEY ("SettingsId") REFERENCES "DispatchConcurrencySettings" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_DispatchConcurrencyRevisions_SettingsId_Revision" ON "DispatchConcurrencyRevisions" ("SettingsId", "Revision");

CREATE UNIQUE INDEX "IX_DispatchConcurrencySettings_ScopeKey" ON "DispatchConcurrencySettings" ("ScopeKey");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261010081006_AddDispatchConcurrencySettings', '9.0.21');

ALTER TABLE "AgentSessions" ADD "OrchestratorInstructionsVersion" character varying(16);

CREATE TABLE "OrchestratorInstructionsStates" (
    "Id" character varying(32) NOT NULL,
    "Revision" bigint NOT NULL,
    "Version" character varying(16) NOT NULL,
    "Body" text NOT NULL,
    "SnapshotJson" text NOT NULL,
    "PreviousSnapshotJson" text,
    "WrittenAt" timestamp with time zone NOT NULL,
    "WrittenPath" character varying(1000) NOT NULL,
    "LastReason" character varying(200),
    "LastWriteError" character varying(2000),
    CONSTRAINT "PK_OrchestratorInstructionsStates" PRIMARY KEY ("Id")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261010150049_AddOrchestratorInstructions', '9.0.21');

ALTER TABLE "CardWorktreeCleanupEndpoints" ADD "ImmutableRequest" bytea;

ALTER TABLE "CardWorktreeCleanupEndpoints" ADD "ImportedReceipt" bytea;

ALTER TABLE "CardWorktreeCleanupEndpoints" ADD "MirrorBindingId" uuid;

CREATE TABLE "TaskWorktreeMirrorBindings" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "PreparationId" uuid NOT NULL,
    "RunnerId" character varying(200) NOT NULL,
    "RunnerStoreId" character varying(200) NOT NULL,
    "BindingId" uuid NOT NULL,
    "RepositoryIdentity" character varying(1000) NOT NULL,
    "CommonDirectory" character varying(1000) NOT NULL,
    "GitDirectory" character varying(1000) NOT NULL,
    "WorktreePath" character varying(1000) NOT NULL,
    "SourceFullRef" character varying(400) NOT NULL,
    "CreationBaselineSha" character varying(64) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_TaskWorktreeMirrorBindings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TaskWorktreeMirrorBindings_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE RESTRICT
);

CREATE INDEX "IX_CardWorktreeCleanupEndpoints_MirrorBindingId" ON "CardWorktreeCleanupEndpoints" ("MirrorBindingId");

CREATE UNIQUE INDEX "IX_TaskWorktreeMirrorBindings_PreparationId" ON "TaskWorktreeMirrorBindings" ("PreparationId");

CREATE UNIQUE INDEX "IX_TaskWorktreeMirrorBindings_Task_Attempt_Store_Binding" ON "TaskWorktreeMirrorBindings" ("TaskId", "Attempt", "RunnerStoreId", "BindingId");

ALTER TABLE "CardWorktreeCleanupEndpoints" ADD CONSTRAINT "FK_CardWorktreeCleanupEndpoints_TaskWorktreeMirrorBindings_Mir~" FOREIGN KEY ("MirrorBindingId") REFERENCES "TaskWorktreeMirrorBindings" ("Id") ON DELETE RESTRICT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261012075920_AddTaskWorktreeMirrorBinding', '9.0.21');

ALTER TABLE "WorktreeResidueRunCandidates" ADD "AcceptedAt" timestamp with time zone;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "ActionKey" character varying(400);

ALTER TABLE "WorktreeResidueRunCandidates" ADD "CardId" uuid;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "DoneRevisionId" uuid;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "EndpointId" uuid;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "EndpointIdentity" character varying(64);

ALTER TABLE "WorktreeResidueRunCandidates" ADD "EndpointState" integer;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "NextAttemptAt" timestamp with time zone;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "OperationId" uuid;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "RequestDigest" character varying(64);

ALTER TABLE "WorktreeResidueRunCandidates" ADD "Retryable" boolean;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "RunnerId" character varying(200);

ALTER TABLE "WorktreeResidueRunCandidates" ADD "RunnerStoreId" character varying(200);

ALTER TABLE "WorktreeResidueRunCandidates" ADD "TargetId" uuid;

ALTER TABLE "WorktreeResidueRunCandidates" ADD "TaskAttempt" integer;

ALTER TABLE "WorktreeResidueCandidateCursors" ADD "EvidenceDigest" character varying(64);

ALTER TABLE "CardWorktreeCleanupEndpoints" ADD "EvidenceDigest" character varying(64);

CREATE UNIQUE INDEX "IX_WorktreeResidueRunCandidates_RunId_ActionKey" ON "WorktreeResidueRunCandidates" ("RunId", "ActionKey") WHERE "ActionKey" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261012112137_AddCardCleanupScheduling', '9.0.21');

ALTER TABLE "CardRevisions" ADD "RelatedCardId" uuid;

ALTER TABLE "CardRevisions" ADD "RelatedCardIdentifier" character varying(100);

ALTER TABLE "CardRevisions" ADD "RelationshipKind" integer;

CREATE TABLE "CardRelationships" (
    "Id" uuid NOT NULL,
    "CardId" uuid NOT NULL,
    "RelatedCardId" uuid NOT NULL,
    "Kind" integer NOT NULL,
    "Reason" text,
    "CreatedBy" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardRelationships" PRIMARY KEY ("Id"),
    CONSTRAINT "CK_CardRelationships_NotSelf" CHECK ("CardId" <> "RelatedCardId"),
    CONSTRAINT "FK_CardRelationships_Cards_CardId" FOREIGN KEY ("CardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_CardRelationships_Cards_RelatedCardId" FOREIGN KEY ("RelatedCardId") REFERENCES "Cards" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_CardRelationships_CardId_RelatedCardId_Kind" ON "CardRelationships" ("CardId", "RelatedCardId", "Kind");

CREATE INDEX "IX_CardRelationships_RelatedCardId" ON "CardRelationships" ("RelatedCardId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261014001722_AddCardRelationships', '9.0.21');

ALTER TABLE "ComplexityChains" ADD "ConcurrencyToken" uuid NOT NULL DEFAULT (gen_random_uuid());

ALTER TABLE "ComplexityChains" ALTER COLUMN "ConcurrencyToken" DROP DEFAULT;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015090000_AddComplexityChainConcurrencyToken', '9.0.21');

CREATE TABLE "CardCompletionAcceptances" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "CardId" uuid NOT NULL,
    "BoardId" uuid NOT NULL,
    "ProjectId" uuid,
    "Revision" integer NOT NULL,
    "ExpectedCardToken" uuid NOT NULL,
    "WorkflowRunId" uuid,
    "PipelineDefinitionRevisionId" uuid,
    "CurrentStageId" uuid,
    "WorkflowUpdatedAt" timestamp with time zone,
    "ImplementationTaskId" uuid NOT NULL,
    "RepositoryPath" text NOT NULL,
    "SourceRef" text NOT NULL,
    "ReviewedSourceSha" text NOT NULL,
    "ReviewEvidenceId" uuid NOT NULL,
    "OperationId" uuid,
    "LandedSha" text,
    "PolicyRevision" text NOT NULL,
    "DecisionRevision" text NOT NULL,
    "AcceptanceItemsJson" text NOT NULL,
    "DeploymentItemsJson" text NOT NULL,
    "EmptyObligationsDecisionJson" text,
    "CompanionObligationJson" text NOT NULL,
    "ReadyForRelease" boolean NOT NULL,
    "Actor" text NOT NULL,
    "RecordedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardCompletionAcceptances" PRIMARY KEY ("Id")
);

CREATE TABLE "PipelineHandoffActions" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "PredecessorTaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "SettlementEventId" uuid NOT NULL,
    "NextStage" integer NOT NULL,
    "CardId" uuid,
    "ProjectId" uuid,
    "WorkflowRunId" uuid,
    "PipelineDefinitionRevisionId" uuid,
    "CurrentStageId" uuid,
    "WorkflowUpdatedAt" timestamp with time zone,
    "NotificationId" uuid,
    "QueueId" uuid,
    "RecipientSessionId" uuid,
    "RecipientGeneration" text,
    "ReceiptSequence" bigint,
    "WireDigest" text,
    "SettledAt" timestamp with time zone,
    "NotifiedAt" timestamp with time zone,
    "ReceivedAt" timestamp with time zone,
    "ConsumedAt" timestamp with time zone,
    "EligibleAt" timestamp with time zone,
    "ChildCreatedAt" timestamp with time zone,
    "ChildDispatchedAt" timestamp with time zone,
    "ReasonCode" text,
    "NextObservationAt" timestamp with time zone,
    "RequestDigest" character varying(64),
    "Actor" text NOT NULL,
    "ChildTaskId" uuid,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_PipelineHandoffActions" PRIMARY KEY ("Id")
);

CREATE TABLE "ReviewEvidenceCorrections" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "ReviewTaskId" uuid NOT NULL,
    "PredecessorOutcomeId" uuid NOT NULL,
    "SubjectTaskId" uuid NOT NULL,
    "ProjectId" uuid,
    "BoardId" uuid,
    "CardId" uuid,
    "ReportDigest" text NOT NULL,
    "SourceSha" text NOT NULL,
    "SourceRef" text NOT NULL,
    "RepositoryPath" text NOT NULL,
    "SelectionPath" text NOT NULL,
    "SelectionCommitSha" text NOT NULL,
    "SelectionSection" text NOT NULL,
    "SelectionDigest" text NOT NULL,
    "RequiredRowsJson" text NOT NULL,
    "CanonicalBundleDigest" character varying(64) NOT NULL,
    "ImportedEvidenceIdentity" text NOT NULL,
    "ProducerIdentity" text NOT NULL,
    "ValidationResultJson" text NOT NULL,
    "Actor" text NOT NULL,
    "Reason" text NOT NULL,
    "RecordedAt" timestamp with time zone NOT NULL,
    "SuccessorOutcomeId" uuid,
    CONSTRAINT "PK_ReviewEvidenceCorrections" PRIMARY KEY ("Id")
);

CREATE TABLE "CardCompletionReceipts" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "CardId" uuid NOT NULL,
    "OperationId" uuid NOT NULL,
    "AcceptanceRevision" integer NOT NULL,
    "AcceptanceId" uuid NOT NULL,
    "ImplementationTaskId" uuid NOT NULL,
    "ReviewEvidenceId" uuid NOT NULL,
    "ReviewedSourceSha" text NOT NULL,
    "LandedSha" text NOT NULL,
    "OriginalCardToken" uuid NOT NULL,
    "ResultCardToken" uuid NOT NULL,
    "MoveRevisionId" uuid NOT NULL,
    "Actor" text NOT NULL,
    "RecordedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardCompletionReceipts" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardCompletionReceipts_CardCompletionAcceptances_Acceptance~" FOREIGN KEY ("AcceptanceId") REFERENCES "CardCompletionAcceptances" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "PipelineHandoffObservations" (
    "Id" uuid NOT NULL,
    "ActionId" uuid NOT NULL,
    "Sequence" bigint NOT NULL,
    "ReasonCode" text NOT NULL,
    "Detail" text NOT NULL,
    "Actor" text NOT NULL,
    "ObservedAt" timestamp with time zone NOT NULL,
    "NextObservationAt" timestamp with time zone,
    CONSTRAINT "PK_PipelineHandoffObservations" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_PipelineHandoffObservations_PipelineHandoffActions_ActionId" FOREIGN KEY ("ActionId") REFERENCES "PipelineHandoffActions" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_CardCompletionAcceptances_CardId_Revision" ON "CardCompletionAcceptances" ("CardId", "Revision");

CREATE INDEX "IX_CardCompletionReceipts_AcceptanceId" ON "CardCompletionReceipts" ("AcceptanceId");

CREATE UNIQUE INDEX "IX_CardCompletionReceipts_Card_Operation_Acceptance" ON "CardCompletionReceipts" ("CardId", "OperationId", "AcceptanceRevision");

CREATE UNIQUE INDEX "IX_PipelineHandoffActions_ChildTaskId" ON "PipelineHandoffActions" ("ChildTaskId");

CREATE UNIQUE INDEX "IX_PipelineHandoffActions_Identity" ON "PipelineHandoffActions" ("PredecessorTaskId", "Attempt", "SettlementEventId", "NextStage", "WorkflowRunId", "PipelineDefinitionRevisionId", "CurrentStageId", "WorkflowUpdatedAt") NULLS NOT DISTINCT;

CREATE UNIQUE INDEX "IX_PipelineHandoffObservations_ActionId_Sequence" ON "PipelineHandoffObservations" ("ActionId", "Sequence");

CREATE UNIQUE INDEX "IX_ReviewEvidenceCorrections_Predecessor_Bundle" ON "ReviewEvidenceCorrections" ("PredecessorOutcomeId", "CanonicalBundleDigest");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015113607_AddPipelineSpeedFoundation', '9.0.21');

CREATE TABLE "SessionRuntimeActions" (
    "Id" uuid NOT NULL,
    "AgentSessionId" uuid NOT NULL,
    "TranscriptEntryId" uuid,
    "AcceptedGeneration" timestamp with time zone,
    "Sequence" bigint NOT NULL,
    "ProducerSequence" bigint NOT NULL,
    "TriggerKind" character varying(40) NOT NULL,
    "TurnBoundary" boolean NOT NULL,
    "Phase" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "DueAt" timestamp with time zone NOT NULL,
    "Attempts" integer NOT NULL,
    "FailureReason" character varying(200),
    "UiProjectionVersion" integer NOT NULL,
    "UiProjectionDelta" bytea NOT NULL,
    CONSTRAINT "PK_SessionRuntimeActions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_SessionRuntimeActions_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE,
    CONSTRAINT "FK_SessionRuntimeActions_TranscriptEntries_TranscriptEntryId" FOREIGN KEY ("TranscriptEntryId") REFERENCES "TranscriptEntries" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_SessionRuntimeActions_AgentSessionId_Sequence_TriggerKind" ON "SessionRuntimeActions" ("AgentSessionId", "Sequence", "TriggerKind");

CREATE INDEX "IX_SessionRuntimeActions_DueAt_AgentSessionId" ON "SessionRuntimeActions" ("DueAt", "AgentSessionId");

CREATE INDEX "IX_SessionRuntimeActions_TranscriptEntryId" ON "SessionRuntimeActions" ("TranscriptEntryId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015181237_SessionRuntimeActions', '9.0.21');

ALTER TABLE "SessionRuntimeActions" ADD "LateConfirmedChannelMessageIds" uuid[] NOT NULL DEFAULT ARRAY[]::uuid[];

ALTER TABLE "SessionQueuedMessages" ADD "ReviewReplyConsumedAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "ReviewThreadId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "RuntimeActionKey" character varying(160);

CREATE INDEX "IX_SessionQueuedMessages_AgentSessionId_ReviewThreadId" ON "SessionQueuedMessages" ("AgentSessionId", "ReviewThreadId") WHERE "ReviewThreadId" IS NOT NULL AND "ReviewReplyConsumedAt" IS NULL;

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_AgentSessionId_RuntimeActionKey" ON "SessionQueuedMessages" ("AgentSessionId", "RuntimeActionKey") WHERE "RuntimeActionKey" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015182600_DurableRuntimeReviewAuthority', '9.0.21');

ALTER TABLE "SessionRuntimeActions" ADD "ManualCompactBoundary" boolean NOT NULL DEFAULT FALSE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015190500_PreserveManualCompactionIntent', '9.0.21');

ALTER TABLE "SessionRuntimeActions" ADD "AcceptedTaskAttempt" integer;

ALTER TABLE "SessionRuntimeActions" ADD "AcceptedTaskId" uuid;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyConversationId" text;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyHandle" text;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyPendingThroughSequence" bigint;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyPromptSequence" bigint;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyProvider" text;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyTailClosedAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "DirectReplyThroughSequence" bigint;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261015195037_RuntimeActionAttemptAndDirectTail', '9.0.21');

CREATE TABLE "KeepSixOrchestrators" (
    "AgentId" uuid NOT NULL,
    "Enabled" boolean NOT NULL,
    "Target" integer NOT NULL,
    "Provenance" character varying(32) NOT NULL,
    "Reason" character varying(400) NOT NULL,
    "Revision" bigint NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    "EnabledAt" timestamp with time zone,
    "HoldReason" character varying(200),
    "HoldUntil" timestamp with time zone,
    "LastReminderEnqueuedAt" timestamp with time zone,
    "OutstandingMessageId" uuid,
    "LastAcknowledgedAt" timestamp with time zone,
    CONSTRAINT "PK_KeepSixOrchestrators" PRIMARY KEY ("AgentId"),
    CONSTRAINT "FK_KeepSixOrchestrators_Agents_AgentId" FOREIGN KEY ("AgentId") REFERENCES "Agents" ("Id") ON DELETE CASCADE
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261017101834_AddKeepSixOrchestrator', '9.0.21');

CREATE INDEX "IX_AgentTasks_ProjectId_Status" ON "AgentTasks" ("ProjectId", "Status");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261018165854_AddAgentTaskProjectStatusIndex', '9.0.21');

ALTER TABLE "AgentSupervisionStates" ADD "AutomaticFreshAlertedHoldAt" timestamp with time zone;

ALTER TABLE "AgentSupervisionStates" ADD "AutomaticFreshConsumed" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentSupervisionStates" ADD "AutomaticResumeFailures" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentSupervisionStates" ADD "LastAutomaticResumeSessionId" uuid;

ALTER TABLE "AgentSupervisionStates" ADD "LastAutomaticResumeStartedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261020142734_AddStandingAutomaticFreshRecovery', '9.0.21');

ALTER TABLE "SessionRuntimeActions" ADD "ConversationKey" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261022015609_AddRuntimeActionConversationKey', '9.0.21');

ALTER TABLE "Projects" ADD "ProviderEndpointsJson" jsonb NOT NULL DEFAULT '{}';

ALTER TABLE "Agents" ADD "ProviderEndpointJson" jsonb;

ALTER TABLE "Agents" ADD "ProviderEndpointMode" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261022074212_AddProviderEndpoints', '9.0.21');

ALTER TABLE "WorktreeResidueCandidateCursors" ADD "LastOutcomeKey" character varying(200);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261022095749_AddWorktreeResidueCursorLastOutcome', '9.0.21');

ALTER TABLE "Agents" ADD "PoolProviderProjectionJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261022110953_AddPoolProviderProjection', '9.0.21');

ALTER TABLE "Agents" ADD "PoolClaudeEffort" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261023023903_AddPoolClaudeEffort', '9.0.21');

ALTER TABLE "Cards" ADD "EstimateDays" numeric(6,2);

ALTER TABLE "CardRevisions" ADD "EstimateDays" numeric(6,2);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261023030321_AddCardEstimateDays', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "FirstWithheldAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "LastWithheldAt" timestamp with time zone;

ALTER TABLE "SessionQueuedMessages" ADD "LastWithholdReason" character varying(200);

ALTER TABLE "SessionQueuedMessages" ADD "WithholdCount" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261028010624_AddSessionQueuedMessageWithholdRecord', '9.0.21');

ALTER TABLE "AgentSessions" ADD "CodexTokenCountAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261028170715_AddAgentSessionCodexTokenCount', '9.0.21');

ALTER TABLE "AgentTasks" ADD "CeilingAcknowledgedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "CeilingHeldAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "CeilingHoldAttempt" integer;

ALTER TABLE "AgentTasks" ADD "CeilingHoldDispatchedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "CeilingHoldEpisodeId" uuid;

ALTER TABLE "AgentTasks" ADD "CeilingHoldSessionId" uuid;

ALTER TABLE "AgentTasks" ADD "CeilingHoldSessionStartedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "CeilingOperatorExtended" boolean NOT NULL DEFAULT FALSE;

ALTER TABLE "AgentTasks" ADD "NextCeilingMinutes" double precision;

ALTER TABLE "AgentTasks" ADD "RequestedCeilingMinutes" integer;

ALTER TABLE "AgentTasks" ADD "RequestedCeilingReason" character varying(1000);

ALTER TABLE "AgentTasks" ADD "ResolvedCeilingMinutes" integer;

ALTER TABLE "AgentTasks" ADD "ResolvedCeilingSource" character varying(80);

CREATE TABLE "TaskSupervisionNotices" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "SourceEventId" uuid NOT NULL,
    "Purpose" integer NOT NULL,
    "EpisodeId" uuid,
    "SessionId" uuid,
    "SessionStartedAt" timestamp with time zone,
    "DispatchedAt" timestamp with time zone,
    "ParentSessionId" uuid,
    "ParentStartedAt" timestamp with time zone,
    "RecipientSessionId" uuid,
    "RecipientStartedAt" timestamp with time zone,
    "RecipientFloor" bigint NOT NULL,
    "Body" character varying(4000) NOT NULL,
    "Digest" character varying(64) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    "State" integer NOT NULL,
    "ReasonCode" character varying(200),
    "NextAttemptAt" timestamp with time zone NOT NULL,
    "QueueMessageId" uuid,
    "ToldAt" timestamp with time zone,
    "ConfirmingPromptSequence" bigint,
    "FailureFrontier" bigint NOT NULL,
    "ReportFloor" bigint NOT NULL,
    "ScanFrontier" bigint NOT NULL,
    "ReportText" character varying(16000),
    "ReportDigest" character varying(64),
    "ReportFromSequence" bigint,
    "ReportThroughSequence" bigint,
    "ReportForwardedAt" timestamp with time zone,
    CONSTRAINT "PK_TaskSupervisionNotices" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_TaskSupervisionNotices_NextAttemptAt_Id" ON "TaskSupervisionNotices" ("NextAttemptAt", "Id");

CREATE UNIQUE INDEX "IX_TaskSupervisionNotices_PurposeIdentity" ON "TaskSupervisionNotices" ("TaskId", "Attempt", "SourceEventId", "Purpose");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261030114738_AddTaskCeilingSupervision', '9.0.21');

ALTER TABLE "RunAttempts" ADD "ExitSignal" integer;

ALTER TABLE "AgentSessions" ADD "ExitSignal" integer;

ALTER TABLE "AgentSessions" ADD "ExitStopIntentJson" character varying(4096);

ALTER TABLE "AgentIncidents" ADD "ExitSignal" integer;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261030141651_AddSessionExitSignalEvidence', '9.0.21');

ALTER TABLE "SessionQueuedMessages" ADD "SourceTaskSupervisionNoticeId" uuid;

CREATE UNIQUE INDEX "IX_SessionQueuedMessages_SourceTaskSupervisionNoticeId" ON "SessionQueuedMessages" ("SourceTaskSupervisionNoticeId") WHERE "SourceTaskSupervisionNoticeId" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261030143219_AddTaskSupervisionQueuePurpose', '9.0.21');

ALTER TABLE "TaskSupervisionNotices" ADD "ReportTranscriptStableSince" timestamp with time zone;

ALTER TABLE "TaskSupervisionNotices" ADD "NextReportScanAt" timestamp with time zone;

ALTER TABLE "TaskSupervisionNotices" ADD "ReportScanAttempts" integer;

ALTER TABLE "TaskSupervisionNotices" ADD "ReportWatchCloseReason" character varying(200);

ALTER TABLE "TaskSupervisionNotices" ADD "ReportWatchClosedAt" timestamp with time zone;

CREATE INDEX "IX_TaskSupervisionNotices_NextReportScanAt_Id" ON "TaskSupervisionNotices" ("NextReportScanAt", "Id") WHERE "Purpose" = 1 AND "ReportWatchClosedAt" IS NULL AND "ReportForwardedAt" IS NULL;

CREATE INDEX "IX_TaskSupervisionNotices_RecipientSessionId" ON "TaskSupervisionNotices" ("RecipientSessionId");

CREATE INDEX "IX_TaskSupervisionNotices_SessionId" ON "TaskSupervisionNotices" ("SessionId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261030214946_CloseTaskSupervisionReportWatches', '9.0.21');

ALTER TABLE "AgentTasks" ADD "RemoteWorkspaceSlotGeneration" integer;

ALTER TABLE "AgentTasks" ADD "RemoteWorkspaceSlotId" text;

ALTER TABLE "AgentTasks" ADD "RemoteWorkspaceSlotReleasedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "WorkspaceColdReset" boolean NOT NULL DEFAULT FALSE;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261102070901_Card0824WorkspaceSlots', '9.0.21');

ALTER TABLE "AgentTaskLandings" ADD "BranchDeletionAt" timestamp with time zone;

ALTER TABLE "AgentTaskLandings" ADD "BranchDeletionDetail" character varying(400);

ALTER TABLE "AgentTaskLandings" ADD "BranchDeletionReason" character varying(80);

ALTER TABLE "AgentTaskLandings" ADD "BranchDeletionState" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandings" ADD "RunnerRefsDeletedAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261103210620_Card0824BranchDeletion', '9.0.21');

ALTER TABLE "ChannelInbounds" ADD "InputWithheldIncidentAt" timestamp with time zone;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261105024334_ChannelInboundInputWithheld', '9.0.21');

CREATE INDEX "IX_SessionQueuedMessages_AgedChannelWithhold" ON "SessionQueuedMessages" ("FirstWithheldAt", "Id") WHERE "Origin" = 1 AND "Status" = 0 AND "DeliveryAttempts" = 0 AND "LastDeliveryStartedAt" IS NULL AND "LastDeliveryBaselineSequence" IS NULL AND "DeliveryVerdict" IS NULL AND "WithholdCount" > 0 AND "FirstWithheldAt" IS NOT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261105052528_ChannelQueuedWithholdScanIndex', '9.0.21');

ALTER TABLE "AgentTasks" ADD "DesktopWorkspaceKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTasks" ADD "TaskRefWorkspaceBindingId" uuid;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceDesktopWorkspaceKindSnapshot" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandRequests" ADD "SourceTaskRefWorkspaceBindingIdSnapshot" uuid;

ALTER TABLE "AgentTaskLandings" ALTER COLUMN "GitDirectory" DROP NOT NULL;

ALTER TABLE "AgentTaskLandings" ADD "SourceDesktopWorkspaceKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "AgentTaskLandings" ADD "SourceTaskRefWorkspaceBindingId" uuid;

CREATE TABLE "TaskRefWorkspaceBindings" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "RepositoryPath" character varying(1000) NOT NULL,
    "CommonDirectory" character varying(1000) NOT NULL,
    "IdentityPath" character varying(1000) NOT NULL,
    "Branch" character varying(300) NOT NULL,
    "FullRef" character varying(400) NOT NULL,
    "SelectedBaseSha" character varying(64) NOT NULL,
    "SelectedBaseRef" character varying(400) NOT NULL,
    "SelectedBaseSource" integer NOT NULL,
    "SelectedBaseTaskId" uuid,
    "PreparationState" integer NOT NULL,
    "Revision" bigint NOT NULL,
    CONSTRAINT "PK_TaskRefWorkspaceBindings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_TaskRefWorkspaceBindings_AgentTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "AgentTasks" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_TaskRefWorkspaceBindings_RepositoryPath_FullRef" ON "TaskRefWorkspaceBindings" ("RepositoryPath", "FullRef");

CREATE UNIQUE INDEX "IX_TaskRefWorkspaceBindings_TaskId" ON "TaskRefWorkspaceBindings" ("TaskId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261105110702_Card0824RefOnlyDesktopCoordinates', '9.0.21');

ALTER TABLE "CardWorktreeCleanupTargets" ADD "DesktopCleanupDisposition" integer NOT NULL DEFAULT 0;

ALTER TABLE "CardWorktreeCleanupTargets" ADD "DesktopWorkspaceKind" integer NOT NULL DEFAULT 0;

ALTER TABLE "CardWorktreeCleanupTargets" ADD "TaskRefWorkspaceBindingId" uuid;

ALTER TABLE "AgentTaskLandings" ADD "DesktopCleanupDisposition" integer NOT NULL DEFAULT 0;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261105121558_Card0824RefOnlyDesktopCleanup', '9.0.21');

ALTER TABLE "AgentTaskSyncDebts" ADD "WorkspaceSnapshotJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261106005946_AddRefOnlySettlementDebtWorkspaceSnapshot', '9.0.21');

ALTER TABLE "AgentTaskParks" ADD "WorkspaceSnapshotJson" text;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261106032116_AddRefOnlyParkWorkspaceSnapshot', '9.0.21');

ALTER TABLE "AgentTaskEvents" ADD "LoadAttempt" integer;

ALTER TABLE "AgentTaskEvents" ADD "LoadDispatchedAt" timestamp with time zone;

ALTER TABLE "AgentTaskEvents" ADD "LoadQueuedAt" timestamp with time zone;

ALTER TABLE "AgentTaskEvents" ADD "LoadRunnerId" text;

ALTER TABLE "AgentTaskEvents" ADD "LoadSessionId" uuid;

ALTER TABLE "AgentTaskEvents" ADD "LoadStatus" integer;

CREATE TABLE "AgentTaskLoadWindows" (
    "Id" uuid NOT NULL,
    "TaskId" uuid NOT NULL,
    "Attempt" integer NOT NULL,
    "PhysicalHostKey" character varying(128) NOT NULL,
    "RunnerBootId" uuid NOT NULL,
    "WindowOrdinal" integer NOT NULL,
    "StartEventId" uuid NOT NULL,
    "EndEventId" uuid,
    "StartedAt" timestamp with time zone NOT NULL,
    "EndedAt" timestamp with time zone,
    "DetailsJson" text NOT NULL,
    "Complete" boolean NOT NULL,
    CONSTRAINT "PK_AgentTaskLoadWindows" PRIMARY KEY ("Id")
);

CREATE TABLE "HostLoadHourlyRollups" (
    "Id" bigint GENERATED BY DEFAULT AS IDENTITY,
    "PhysicalHostKey" character varying(128) NOT NULL,
    "SourceEpoch" uuid NOT NULL,
    "HourUtc" timestamp with time zone NOT NULL,
    "Metric" character varying(128) NOT NULL,
    "HistogramJson" text NOT NULL,
    "StatisticsJson" text NOT NULL,
    CONSTRAINT "PK_HostLoadHourlyRollups" PRIMARY KEY ("Id")
);

CREATE TABLE "HostLoadIngestCursors" (
    "RunnerId" character varying(64) NOT NULL,
    "RunnerStoreId" uuid NOT NULL,
    "Cursor" text,
    "GapsJson" text NOT NULL,
    "Complete" boolean NOT NULL,
    "CommittedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_HostLoadIngestCursors" PRIMARY KEY ("RunnerId")
);

CREATE TABLE "HostLoadObservedEvents" (
    "EventId" uuid NOT NULL,
    "ObservedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_HostLoadObservedEvents" PRIMARY KEY ("EventId")
);

CREATE TABLE "HostLoadSampleIdentities" (
    "RunnerStoreId" uuid NOT NULL,
    "BootId" uuid NOT NULL,
    "Sequence" bigint NOT NULL,
    "PayloadHash" character varying(64) NOT NULL,
    "IngestedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_HostLoadSampleIdentities" PRIMARY KEY ("RunnerStoreId", "BootId", "Sequence")
);

CREATE TABLE "HostLoadSamples" (
    "Id" bigint GENERATED BY DEFAULT AS IDENTITY,
    "RunnerStoreId" uuid NOT NULL,
    "BootId" uuid NOT NULL,
    "Sequence" bigint NOT NULL,
    "RunnerId" character varying(64) NOT NULL,
    "PhysicalHostKey" character varying(128),
    "SourceEpoch" uuid,
    "SampledAt" timestamp with time zone NOT NULL,
    "IngestedAt" timestamp with time zone NOT NULL,
    "DerivedAt" timestamp with time zone,
    "IsPrimary" boolean NOT NULL,
    "PayloadJson" text NOT NULL,
    "CountersJson" text,
    CONSTRAINT "PK_HostLoadSamples" PRIMARY KEY ("Id")
);

CREATE TABLE "HostLoadTaskMetricBuckets" (
    "WindowId" uuid NOT NULL,
    "HourUtc" timestamp with time zone NOT NULL,
    "Metric" character varying(128) NOT NULL,
    "HistogramJson" text NOT NULL,
    CONSTRAINT "PK_HostLoadTaskMetricBuckets" PRIMARY KEY ("WindowId", "HourUtc", "Metric"),
    CONSTRAINT "FK_HostLoadTaskMetricBuckets_AgentTaskLoadWindows_WindowId" FOREIGN KEY ("WindowId") REFERENCES "AgentTaskLoadWindows" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_AgentTaskEvents_LoadObservation" ON "AgentTaskEvents" ("At", "Id") WHERE "LoadAttempt" IS NOT NULL;

CREATE INDEX "IX_AgentTaskLoadWindows_EndedAt" ON "AgentTaskLoadWindows" ("EndedAt");

CREATE INDEX "IX_AgentTaskLoadWindows_PhysicalHostKey_StartedAt_EndedAt" ON "AgentTaskLoadWindows" ("PhysicalHostKey", "StartedAt", "EndedAt");

CREATE UNIQUE INDEX "IX_AgentTaskLoadWindows_TaskId_Attempt_PhysicalHostKey_RunnerB~" ON "AgentTaskLoadWindows" ("TaskId", "Attempt", "PhysicalHostKey", "RunnerBootId", "WindowOrdinal");

CREATE INDEX "IX_HostLoadHourlyRollups_PhysicalHostKey_HourUtc_Id" ON "HostLoadHourlyRollups" ("PhysicalHostKey", "HourUtc", "Id");

CREATE UNIQUE INDEX "IX_HostLoadHourlyRollups_PhysicalHostKey_SourceEpoch_HourUtc_M~" ON "HostLoadHourlyRollups" ("PhysicalHostKey", "SourceEpoch", "HourUtc", "Metric");

CREATE INDEX "IX_HostLoadObservedEvents_ObservedAt" ON "HostLoadObservedEvents" ("ObservedAt");

CREATE INDEX "IX_HostLoadSampleIdentities_IngestedAt" ON "HostLoadSampleIdentities" ("IngestedAt");

CREATE INDEX "IX_HostLoadSamples_PendingDerived" ON "HostLoadSamples" ("Id") WHERE "DerivedAt" IS NULL;

CREATE INDEX "IX_HostLoadSamples_PhysicalHostKey_SampledAt_Id" ON "HostLoadSamples" ("PhysicalHostKey", "SampledAt", "Id");

CREATE UNIQUE INDEX "IX_HostLoadSamples_RunnerStoreId_BootId_Sequence" ON "HostLoadSamples" ("RunnerStoreId", "BootId", "Sequence");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261107034430_HostLoadTelemetryS1', '9.0.21');

ALTER TABLE "HostLoadSamples" ADD "CreatedTransactionId" bigint NOT NULL DEFAULT (pg_current_xact_id()::text::bigint);

ALTER TABLE "HostLoadHourlyRollups" ADD "CreatedTransactionId" bigint NOT NULL DEFAULT (pg_current_xact_id()::text::bigint);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261107040142_HostLoadSnapshotMembership', '9.0.21');

CREATE TABLE "HostLoadRetentionStates" (
    "Id" integer NOT NULL,
    "Backlog" boolean NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_HostLoadRetentionStates" PRIMARY KEY ("Id")
);

CREATE INDEX "IX_HostLoadSamples_DerivedAge" ON "HostLoadSamples" ("SampledAt", "Id") WHERE "DerivedAt" IS NOT NULL;

CREATE INDEX "IX_HostLoadHourlyRollups_Age" ON "HostLoadHourlyRollups" ("HourUtc", "Id");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261107104114_HostLoadRetentionCatchup', '9.0.21');

COMMIT;

DO $retry$
BEGIN
    IF to_regclass('"IX_TranscriptEntries_AgentSessionId_Kind_Sequence_invalid"') IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_AgentSessionId_Kind_Sequence_invalid"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        RAISE EXCEPTION 'Unexpected relation at migration cleanup name: IX_TranscriptEntries_AgentSessionId_Kind_Sequence_invalid';
    END IF;
    IF EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = to_regclass('"IX_TranscriptEntries_AgentSessionId_Kind_Sequence"')
          AND indrelid = '"TranscriptEntries"'::regclass AND NOT indisvalid
    ) THEN
        ALTER INDEX "IX_TranscriptEntries_AgentSessionId_Kind_Sequence" RENAME TO "IX_TranscriptEntries_AgentSessionId_Kind_Sequence_invalid";
    END IF;
END
$retry$;

DROP INDEX CONCURRENTLY IF EXISTS "IX_TranscriptEntries_AgentSessionId_Kind_Sequence_invalid";

CREATE INDEX CONCURRENTLY IF NOT EXISTS "IX_TranscriptEntries_AgentSessionId_Kind_Sequence"
ON "TranscriptEntries" ("AgentSessionId", "Kind", "Sequence");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261108121426_Card1773TranscriptPromptStampIndex', '9.0.21');

START TRANSACTION;
CREATE TABLE "CardCompletionShadowEvents" (
    "Id" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL,
    "CardId" uuid NOT NULL,
    "AcceptanceId" uuid NOT NULL,
    "OperationId" uuid NOT NULL,
    "ProposedClose" boolean NOT NULL,
    "ExpectedClose" boolean,
    "Adjudicator" character varying(200),
    "AdjudicatedAt" timestamp with time zone,
    "Actor" character varying(200) NOT NULL,
    "RecordedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_CardCompletionShadowEvents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_CardCompletionShadowEvents_AgentTaskLandings_OperationId" FOREIGN KEY ("OperationId") REFERENCES "AgentTaskLandings" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_CardCompletionShadowEvents_CardCompletionAcceptances_Accept~" FOREIGN KEY ("AcceptanceId") REFERENCES "CardCompletionAcceptances" ("Id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_CardCompletionShadowEvents_AcceptanceId" ON "CardCompletionShadowEvents" ("AcceptanceId");

CREATE INDEX "IX_CardCompletionShadowEvents_CardId" ON "CardCompletionShadowEvents" ("CardId");

CREATE INDEX "IX_CardCompletionShadowEvents_OperationId" ON "CardCompletionShadowEvents" ("OperationId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261110213738_Card1294ShadowCohort', '9.0.21');

SET LOCAL lock_timeout = '5s';

CREATE TABLE "SessionTranscriptSummaries" (
    "AgentSessionId" uuid NOT NULL,
    "SchemaVersion" integer NOT NULL DEFAULT 1,
    "Valid" boolean NOT NULL DEFAULT FALSE,
    "NextBackfillAttemptAt" timestamp with time zone,
    "Count" bigint NOT NULL,
    "NewestEffectiveTimestamp" timestamp with time zone,
    "LastSequence" bigint NOT NULL,
    "LastEntryId" uuid,
    "LastKind" character varying(40),
    "LastTimestamp" timestamp with time zone,
    "LastCreatedAt" timestamp with time zone,
    "EndSequence" bigint,
    "EndTimestamp" timestamp with time zone,
    "HasActivity" boolean NOT NULL,
    "HasNullTimestampActivity" boolean NOT NULL,
    "ActivityTimestamp" timestamp with time zone,
    "LastTurnEndSequence" bigint,
    "LastTurnTitleSequence" bigint,
    "LastUserPromptSequence" bigint,
    CONSTRAINT "PK_SessionTranscriptSummaries" PRIMARY KEY ("AgentSessionId"),
    CONSTRAINT "FK_SessionTranscriptSummaries_AgentSessions_AgentSessionId" FOREIGN KEY ("AgentSessionId") REFERENCES "AgentSessions" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_SessionTranscriptSummaries_Incomplete" ON "SessionTranscriptSummaries" ("NextBackfillAttemptAt", "AgentSessionId") WHERE NOT "Valid" OR "SchemaVersion" <> 1;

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

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261114063858_AddSessionTranscriptSummaries', '9.0.21');

SET LOCAL lock_timeout = '5s';

ALTER TABLE "AgentTaskLandings" ADD "VerificationFailingProjects" character varying(2000);

ALTER TABLE "AgentTaskLandings" ADD "VerificationFailureOutput" text;

ALTER TABLE "AgentTaskLandings" ADD "VerificationFailureStep" character varying(40);

CREATE INDEX "IX_AgentTaskLandings_TargetBuildFailure" ON "AgentTaskLandings" ("TargetBeforeSha", "UpdatedAt") WHERE "VerificationFailureStep" = 'build';

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261119045705_AddLandVerificationFailure', '9.0.21');

SET LOCAL lock_timeout = '5s';

ALTER TABLE "AgentTasks" ADD "RequestedModelAlias" character varying(80);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261120091515_AddRequestedModelAlias', '9.0.21');

CREATE TABLE "ReviewSubjects" (
    "Id" uuid NOT NULL,
    "Host" character varying(32) NOT NULL,
    "Repo" character varying(256) NOT NULL,
    "PrNumber" integer,
    "Title" character varying(1000) NOT NULL,
    "Url" character varying(2000),
    "AuthorLogin" character varying(200) NOT NULL,
    "AuthorDisplayName" character varying(200),
    "OpenedByLogin" character varying(200) NOT NULL,
    "AuthorResolvedBy" character varying(200),
    "BaseRef" character varying(500) NOT NULL,
    "HeadRef" character varying(500) NOT NULL,
    "BaseSha" character varying(64) NOT NULL,
    "HeadSha" character varying(64) NOT NULL,
    "OwnerTeams" text[] NOT NULL,
    "OwnerUsers" text[] NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewSubjects" PRIMARY KEY ("Id")
);

CREATE TABLE "ReviewWorkflowRevisions" (
    "Id" uuid NOT NULL,
    "Name" character varying(200) NOT NULL,
    "Hash" character varying(64) NOT NULL,
    "GraphJson" jsonb NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewWorkflowRevisions" PRIMARY KEY ("Id")
);

CREATE TABLE "ReviewRuns" (
    "Id" uuid NOT NULL,
    "SubjectId" uuid NOT NULL,
    "Status" character varying(32) NOT NULL,
    "Stage" character varying(32) NOT NULL,
    "Round" integer NOT NULL,
    "BotOnlyRounds" integer NOT NULL,
    "NeedsHumanApproval" boolean,
    "WaitingOn" character varying(32),
    "CostUsd" numeric(18,6) NOT NULL,
    "Categories" text[] NOT NULL,
    "BlastReach" integer,
    "BlastExternalContract" integer,
    "BlastData" integer,
    "BlastRollbackAtRelease" integer,
    "BlastReversalAfterMonths" integer,
    "BlastExposure" integer,
    "WorkflowName" character varying(200) NOT NULL,
    "WorkflowRevisionId" uuid,
    "WorkflowHash" character varying(64),
    "SteerPrompt" text,
    "BaseTipSha" character varying(64),
    "StartedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewRuns" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewRuns_ReviewSubjects_SubjectId" FOREIGN KEY ("SubjectId") REFERENCES "ReviewSubjects" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ReviewRuns_ReviewWorkflowRevisions_WorkflowRevisionId" FOREIGN KEY ("WorkflowRevisionId") REFERENCES "ReviewWorkflowRevisions" ("Id") ON DELETE RESTRICT
);

CREATE TABLE "ReviewContextPacks" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Iteration" integer NOT NULL,
    "GroupKey" character varying(200) NOT NULL,
    "Hash" character varying(64) NOT NULL,
    "PrefixHash" character varying(64) NOT NULL,
    "Content" text NOT NULL,
    "TokenEstimate" integer NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewContextPacks" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewContextPacks_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewFindings" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Key" character varying(32) NOT NULL,
    "CheckId" character varying(100),
    "CheckWhy" text,
    "Severity" character varying(32) NOT NULL,
    "Flags" text[] NOT NULL,
    "BypassesRoundBar" boolean NOT NULL,
    "Confidence" double precision NOT NULL,
    "FilePath" character varying(1000) NOT NULL,
    "LineStart" integer,
    "LineEnd" integer,
    "Anchor" text NOT NULL,
    "Title" character varying(1000) NOT NULL,
    "Body" text NOT NULL,
    "Suggestion" text,
    "Hunk" text,
    "Status" character varying(32) NOT NULL,
    "RoundRaised" integer NOT NULL,
    "Posted" boolean NOT NULL,
    "SyncState" character varying(32) NOT NULL,
    "ExternalThreadUrl" character varying(2000),
    "ExternalCommentId" character varying(100),
    "ExternalThreadId" character varying(200),
    "CreatedAt" timestamp with time zone NOT NULL,
    "UpdatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewFindings" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewFindings_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewGates" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Kind" character varying(32) NOT NULL,
    "NodeId" character varying(200),
    "Iteration" integer NOT NULL,
    "Status" character varying(32) NOT NULL,
    "TeamKey" character varying(200),
    "AssigneeLogin" character varying(200),
    "AssigneeDisplayName" character varying(200),
    "OpenedAt" timestamp with time zone NOT NULL,
    "DecidedAt" timestamp with time zone,
    "Decision" character varying(32),
    "DecidedBy" character varying(200),
    "SteerPrompt" text,
    "Reasons" text[] NOT NULL,
    CONSTRAINT "PK_ReviewGates" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewGates_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewIterations" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Iteration" integer NOT NULL,
    "Round" integer NOT NULL,
    "Trigger" character varying(64) NOT NULL,
    "BaseSha" character varying(64),
    "HeadSha" character varying(64),
    "StartedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewIterations" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewIterations_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewNodeExecutions" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "NodeId" character varying(200) NOT NULL,
    "Iteration" integer NOT NULL,
    "Sequence" integer NOT NULL,
    "Kind" character varying(32) NOT NULL,
    "Status" character varying(32) NOT NULL,
    "ItemKey" character varying(200),
    "Outcome" character varying(100),
    "Provider" character varying(200),
    "Model" character varying(200),
    "Transport" character varying(32),
    "InputTokens" bigint NOT NULL,
    "OutputTokens" bigint NOT NULL,
    "CostUsd" numeric(18,6) NOT NULL,
    "CostBasis" character varying(32),
    "InputsHash" character varying(64),
    "StartedAt" timestamp with time zone,
    "CompletedAt" timestamp with time zone,
    "Summary" text,
    "OutputJson" jsonb,
    CONSTRAINT "PK_ReviewNodeExecutions" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewNodeExecutions_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewPackLedgerEntries" (
    "Id" uuid NOT NULL,
    "RunId" uuid NOT NULL,
    "Iteration" integer NOT NULL,
    "Path" character varying(1000) NOT NULL,
    "Source" character varying(64) NOT NULL,
    "Reason" character varying(1000) NOT NULL,
    "Score" double precision NOT NULL,
    "Tokens" integer NOT NULL,
    "Included" boolean NOT NULL,
    CONSTRAINT "PK_ReviewPackLedgerEntries" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewPackLedgerEntries_ReviewRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ReviewRuns" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewFindingEvents" (
    "Id" uuid NOT NULL,
    "FindingId" uuid NOT NULL,
    "Action" character varying(32) NOT NULL,
    "ActorLogin" character varying(200) NOT NULL,
    "ActorDisplayName" character varying(200),
    "ReasonCategory" character varying(32),
    "Scope" character varying(32),
    "Text" text,
    "SyncState" character varying(32) NOT NULL,
    "CreatedAt" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewFindingEvents" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewFindingEvents_ReviewFindings_FindingId" FOREIGN KEY ("FindingId") REFERENCES "ReviewFindings" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ReviewGatePasses" (
    "Id" uuid NOT NULL,
    "GateId" uuid NOT NULL,
    "Login" character varying(200) NOT NULL,
    "Reason" character varying(2000) NOT NULL,
    "At" timestamp with time zone NOT NULL,
    CONSTRAINT "PK_ReviewGatePasses" PRIMARY KEY ("Id"),
    CONSTRAINT "FK_ReviewGatePasses_ReviewGates_GateId" FOREIGN KEY ("GateId") REFERENCES "ReviewGates" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_ReviewContextPacks_RunId_Iteration_GroupKey" ON "ReviewContextPacks" ("RunId", "Iteration", "GroupKey");

CREATE INDEX "IX_ReviewFindingEvents_FindingId_CreatedAt" ON "ReviewFindingEvents" ("FindingId", "CreatedAt");

CREATE UNIQUE INDEX "IX_ReviewFindings_RunId_Key" ON "ReviewFindings" ("RunId", "Key");

CREATE INDEX "IX_ReviewFindings_RunId_Status" ON "ReviewFindings" ("RunId", "Status");

CREATE INDEX "IX_ReviewGatePasses_GateId_At" ON "ReviewGatePasses" ("GateId", "At");

CREATE INDEX "IX_ReviewGates_RunId" ON "ReviewGates" ("RunId");

CREATE INDEX "IX_ReviewGates_Status_OpenedAt" ON "ReviewGates" ("Status", "OpenedAt");

CREATE UNIQUE INDEX "IX_ReviewIterations_RunId_Iteration" ON "ReviewIterations" ("RunId", "Iteration");

CREATE INDEX "IX_ReviewNodeExecutions_RunId_Iteration" ON "ReviewNodeExecutions" ("RunId", "Iteration");

CREATE INDEX "IX_ReviewPackLedgerEntries_RunId_Iteration" ON "ReviewPackLedgerEntries" ("RunId", "Iteration");

CREATE INDEX "IX_ReviewRuns_Status_UpdatedAt" ON "ReviewRuns" ("Status", "UpdatedAt");

CREATE INDEX "IX_ReviewRuns_SubjectId" ON "ReviewRuns" ("SubjectId");

CREATE INDEX "IX_ReviewRuns_WorkflowRevisionId" ON "ReviewRuns" ("WorkflowRevisionId");

CREATE INDEX "IX_ReviewSubjects_Host_Repo_PrNumber" ON "ReviewSubjects" ("Host", "Repo", "PrNumber");

CREATE UNIQUE INDEX "IX_ReviewWorkflowRevisions_Hash" ON "ReviewWorkflowRevisions" ("Hash");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261122173647_AddReviewEngine', '9.0.21');

SET LOCAL lock_timeout = '5s';

ALTER TABLE "AgentTasks" ADD "ReceivedReportCompletedAt" timestamp with time zone;

ALTER TABLE "AgentTasks" ADD "ReceivedReportPromptSequence" bigint;

ALTER TABLE "AgentTasks" ADD "ReceivedReportSessionId" uuid;

UPDATE "AgentTasks"
SET "ReceivedReportCompletedAt" = "CompletedAt", "ReceivedReportSessionId" = "ParentSessionId"
WHERE "ParentSessionId" IS NOT NULL AND "CompletedAt" IS NOT NULL
  AND "LastPolledResultAt" IS NOT NULL AND "LastPolledResultAt" >= "CompletedAt"
  AND "LastPolledResultHash" = encode(sha256(convert_to(btrim(regexp_replace(
      replace(replace(COALESCE(NULLIF("Result", ''), "FailureReason"), E'\r\n', E'\n'), E'\r', E'\n'),
      E'[ \t\f]+(\n|$)', E'\\1', 'g'), E' \t\n\f'), 'UTF8')), 'hex');

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261125151517_AddCallerReportSettlementReceipt', '9.0.21');

SET LOCAL lock_timeout = '5s';

ALTER TABLE "ReviewNodeExecutions" ADD "Warnings" text[];

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261128054109_AddReviewNodeExecutionWarnings', '9.0.21');

COMMIT;
