using Antiphon.Server.Domain.Agents;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public partial class AppDbContext : DbContext
{
    /// <summary>
    /// The assembly that holds this context's migrations (server/Migrations, compiled by src/Antiphon.Server.Migrations). Every
    /// options builder that migrates or reads the migrations names it: EF otherwise looks in this context's own assembly.
    /// </summary>
    public const string MigrationsAssembly = "Antiphon.Server.Migrations";

    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.AddInterceptors(RunnerBindingWriteInterceptor.Instance, DatabaseReachability.Interceptor);
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserAvatarUpload> UserAvatarUploads => Set<UserAvatarUpload>();
    public DbSet<AvatarIconReservation> AvatarIconReservations => Set<AvatarIconReservation>();
    public DbSet<WorkflowTemplate> WorkflowTemplates => Set<WorkflowTemplate>();
    public DbSet<LlmProvider> LlmProviders => Set<LlmProvider>();
    public DbSet<ModelRouting> ModelRoutings => Set<ModelRouting>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<Stage> Stages => Set<Stage>();
    public DbSet<GateDecision> GateDecisions => Set<GateDecision>();
    public DbSet<StageExecution> StageExecutions => Set<StageExecution>();
    public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();
    public DbSet<CostLedgerEntry> CostLedgerEntries => Set<CostLedgerEntry>();
    public DbSet<TemplateGroup> TemplateGroups => Set<TemplateGroup>();
    public DbSet<Board> Boards => Set<Board>();
    public DbSet<GitHubReviewPickup> GitHubReviewPickups => Set<GitHubReviewPickup>();
    public DbSet<BoardColumn> BoardColumns => Set<BoardColumn>();
    public DbSet<Card> Cards => Set<Card>();
    public DbSet<Agent> Agents => Set<Agent>();
    public DbSet<AgentBundleAttachment> AgentBundleAttachments => Set<AgentBundleAttachment>();
    public DbSet<CardRevision> CardRevisions => Set<CardRevision>();
    public DbSet<CardWorkflowRun> CardWorkflowRuns => Set<CardWorkflowRun>();
    public DbSet<CardWorkflowStage> CardWorkflowStages => Set<CardWorkflowStage>();
    public DbSet<PipelineDefinition> PipelineDefinitions => Set<PipelineDefinition>();
    public DbSet<PipelineDefinitionRevision> PipelineDefinitionRevisions => Set<PipelineDefinitionRevision>();
    public DbSet<AgentSession> AgentSessions => Set<AgentSession>();
    public DbSet<TaskSupervisionNotice> TaskSupervisionNotices => Set<TaskSupervisionNotice>();
    public DbSet<TranscriptEntry> TranscriptEntries => Set<TranscriptEntry>();
    public DbSet<TranscriptNullUuidIdentity> TranscriptNullUuidIdentities => Set<TranscriptNullUuidIdentity>();
    public DbSet<SessionTranscriptSummary> SessionTranscriptSummaries => Set<SessionTranscriptSummary>();
    public DbSet<SessionCompactionFacts> SessionCompactionFacts => Set<SessionCompactionFacts>();
    public DbSet<SessionRuntimeAction> SessionRuntimeActions => Set<SessionRuntimeAction>();
    public DbSet<ApiErrorRecovery> ApiErrorRecoveries => Set<ApiErrorRecovery>();
    public DbSet<SessionQueuedMessage> SessionQueuedMessages => Set<SessionQueuedMessage>();
    public DbSet<RemoteControlModalEpisode> RemoteControlModalEpisodes => Set<RemoteControlModalEpisode>();
    public DbSet<RunAttempt> RunAttempts => Set<RunAttempt>();
    public DbSet<Worktree> Worktrees => Set<Worktree>();
    public DbSet<TaskRefWorkspaceBinding> TaskRefWorkspaceBindings => Set<TaskRefWorkspaceBinding>();
    public DbSet<BoardWorkflowDefinition> BoardWorkflowDefinitions => Set<BoardWorkflowDefinition>();
    public DbSet<ExternalIssueRef> ExternalIssueRefs => Set<ExternalIssueRef>();
    public DbSet<CardComment> CardComments => Set<CardComment>();
    public DbSet<CardRelationship> CardRelationships => Set<CardRelationship>();
    public DbSet<RetrySchedule> RetrySchedules => Set<RetrySchedule>();
    public DbSet<TokenUsage> TokenUsages => Set<TokenUsage>();
    public DbSet<ArtifactSectionReview> ArtifactSectionReviews => Set<ArtifactSectionReview>();
    public DbSet<ChatChannel> ChatChannels => Set<ChatChannel>();
    public DbSet<ChannelOutboundDelivery> ChannelOutboundDeliveries => Set<ChannelOutboundDelivery>();
    public DbSet<ChannelInbound> ChannelInbounds => Set<ChannelInbound>();
    public DbSet<ChannelIngressIncident> ChannelIngressIncidents => Set<ChannelIngressIncident>();
    public DbSet<AgentSupervisionState> AgentSupervisionStates => Set<AgentSupervisionState>();
    public DbSet<CheckCompactionRecovery> CheckCompactionRecoveries => Set<CheckCompactionRecovery>();
    public DbSet<LegacyCheckNotePublication> LegacyCheckNotePublications => Set<LegacyCheckNotePublication>();
    public DbSet<AgentIncident> AgentIncidents => Set<AgentIncident>();
    public DbSet<HostBudget> HostBudgets => Set<HostBudget>();
    public DbSet<OrchestratorInstructionsState> OrchestratorInstructionsStates => Set<OrchestratorInstructionsState>();
    public DbSet<KeepSixOrchestrator> KeepSixOrchestrators => Set<KeepSixOrchestrator>();
    public DbSet<HostCleanupRun> HostCleanupRuns => Set<HostCleanupRun>();
    public DbSet<HostCleanupCandidate> HostCleanupCandidates => Set<HostCleanupCandidate>();
    public DbSet<HostCleanupHold> HostCleanupHolds => Set<HostCleanupHold>();
    public DbSet<HostMaintenanceActivity> HostMaintenanceActivities => Set<HostMaintenanceActivity>();
    public DbSet<FileReviewState> FileReviewStates => Set<FileReviewState>();
    public DbSet<FileSectionReview> FileSectionReviews => Set<FileSectionReview>();
    public DbSet<AgentReviewCheckpoint> AgentReviewCheckpoints => Set<AgentReviewCheckpoint>();
    public DbSet<ReviewThread> ReviewThreads => Set<ReviewThread>();
    public DbSet<ReviewComment> ReviewComments => Set<ReviewComment>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<WorkspaceDiskAlertState> WorkspaceDiskAlertStates => Set<WorkspaceDiskAlertState>();
    /// <summary>CARD-2896: retention deletes old finished task trees. A new query whose decision depends on an old task merely existing
    /// (counted, listed or "any" by card, agent, branch...) must get an entry in <see cref="TaskReferenceInventory.ExistenceDependencies"/>; no test finds it.</summary>
    public DbSet<AgentTask> AgentTasks => Set<AgentTask>();
    public DbSet<AgentTaskLanding> AgentTaskLandings => Set<AgentTaskLanding>();
    public DbSet<VerificationExecution> VerificationExecutions => Set<VerificationExecution>();
    public DbSet<AgentTaskLandRequest> AgentTaskLandRequests => Set<AgentTaskLandRequest>();
    public DbSet<AgentTaskLandNotification> AgentTaskLandNotifications => Set<AgentTaskLandNotification>();
    public DbSet<AgentTaskAdmissionRetry> AgentTaskAdmissionRetries => Set<AgentTaskAdmissionRetry>();
    public DbSet<AgentTaskAdmissionAlert> AgentTaskAdmissionAlerts => Set<AgentTaskAdmissionAlert>();
    public DbSet<AgentTaskDispatchWarningIntent> AgentTaskDispatchWarningIntents => Set<AgentTaskDispatchWarningIntent>();
    public DbSet<WorktreeCleanupAttempt> WorktreeCleanupAttempts => Set<WorktreeCleanupAttempt>();
    public DbSet<TaskWorktreeRetirement> TaskWorktreeRetirements => Set<TaskWorktreeRetirement>();
    public DbSet<CardWorktreeCleanup> CardWorktreeCleanups => Set<CardWorktreeCleanup>();
    public DbSet<CardWorktreeCleanupTarget> CardWorktreeCleanupTargets => Set<CardWorktreeCleanupTarget>();
    public DbSet<CardWorktreeCleanupEndpoint> CardWorktreeCleanupEndpoints => Set<CardWorktreeCleanupEndpoint>();
    public DbSet<TaskWorktreeMirrorBinding> TaskWorktreeMirrorBindings => Set<TaskWorktreeMirrorBinding>();
    public DbSet<TaskWorktreeRetirementAttempt> TaskWorktreeRetirementAttempts => Set<TaskWorktreeRetirementAttempt>();
    public DbSet<WorktreeResidueRun> WorktreeResidueRuns => Set<WorktreeResidueRun>();
    public DbSet<WorktreeResidueRunCandidate> WorktreeResidueRunCandidates => Set<WorktreeResidueRunCandidate>();
    public DbSet<WorktreeResidueCandidateCursor> WorktreeResidueCandidateCursors => Set<WorktreeResidueCandidateCursor>();
    public DbSet<WorkspaceUseReservation> WorkspaceUseReservations => Set<WorkspaceUseReservation>();
    public DbSet<AgentTaskEvent> AgentTaskEvents => Set<AgentTaskEvent>();
    public DbSet<AgentTaskDecisionQuestion> AgentTaskDecisionQuestions => Set<AgentTaskDecisionQuestion>();
    public DbSet<StageOutcome> StageOutcomes => Set<StageOutcome>();
    public DbSet<AgentTuiProfile> AgentTuiProfiles => Set<AgentTuiProfile>();
    public DbSet<AgentTuiProfileRevision> AgentTuiProfileRevisions => Set<AgentTuiProfileRevision>();
    public DbSet<AgentTuiSecret> AgentTuiSecrets => Set<AgentTuiSecret>();
    public DbSet<AgentTuiModel> AgentTuiModels => Set<AgentTuiModel>();
    public DbSet<AgentTuiValidationRun> AgentTuiValidationRuns => Set<AgentTuiValidationRun>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<SubscriptionUsageSample> SubscriptionUsageSamples => Set<SubscriptionUsageSample>();
    public DbSet<SubscriptionQuotaObservation> SubscriptionQuotaObservations => Set<SubscriptionQuotaObservation>();
    public DbSet<ModelAvailabilityHold> ModelAvailabilityHolds => Set<ModelAvailabilityHold>();
    public DbSet<RoutingPin> RoutingPins => Set<RoutingPin>();
    public DbSet<RunnerRoutingSettings> RunnerRoutingSettings => Set<RunnerRoutingSettings>();
    public DbSet<RunnerKindDefault> RunnerKindDefaults => Set<RunnerKindDefault>();
    public DbSet<RunnerRoutingRevision> RunnerRoutingRevisions => Set<RunnerRoutingRevision>();
    public DbSet<DispatchConcurrencySettings> DispatchConcurrencySettings => Set<DispatchConcurrencySettings>();
    public DbSet<DispatchConcurrencyRevision> DispatchConcurrencyRevisions => Set<DispatchConcurrencyRevision>();
    public DbSet<StandingSpecialistRouting> StandingSpecialistRoutings => Set<StandingSpecialistRouting>();
    public DbSet<StandingSpecialistCandidateState> StandingSpecialistCandidateStates => Set<StandingSpecialistCandidateState>();
    public DbSet<StandingSpecialistHealth> StandingSpecialistHealths => Set<StandingSpecialistHealth>();
    public DbSet<SpecialistRequest> SpecialistRequests => Set<SpecialistRequest>();
    public DbSet<SpecialistAttempt> SpecialistAttempts => Set<SpecialistAttempt>();
    public DbSet<ComplexityChain> ComplexityChains => Set<ComplexityChain>();
    public DbSet<Schedule> Schedules => Set<Schedule>();
    public DbSet<ScheduleFire> ScheduleFires => Set<ScheduleFire>();
    public DbSet<DiagnosisRecord> Diagnoses => Set<DiagnosisRecord>();
    public DbSet<OutputDistillationRecord> OutputDistillations => Set<OutputDistillationRecord>();
    public DbSet<WorktreeHealthFinding> WorktreeHealthFindings => Set<WorktreeHealthFinding>();
    public DbSet<DelegationCapability> DelegationCapabilities => Set<DelegationCapability>();
    public DbSet<DelegationCapabilityEvent> DelegationCapabilityEvents => Set<DelegationCapabilityEvent>();
    public DbSet<CapacityRecoveryWait> CapacityRecoveryWaits => Set<CapacityRecoveryWait>();
    public DbSet<CapacityRecoveryWaitHold> CapacityRecoveryWaitHolds => Set<CapacityRecoveryWaitHold>();
    public DbSet<CapacityRecoveryProviderState> CapacityRecoveryProviderStates => Set<CapacityRecoveryProviderState>();
    public DbSet<AgentPinnedInstruction> AgentPinnedInstructions => Set<AgentPinnedInstruction>();
    public DbSet<AgentPinnedInstructionState> AgentPinnedInstructionStates => Set<AgentPinnedInstructionState>();
    public DbSet<AgentPinReconciliation> AgentPinReconciliations => Set<AgentPinReconciliation>();
    public DbSet<AgentPinProjection> AgentPinProjections => Set<AgentPinProjection>();
    public DbSet<AgentPinOperation> AgentPinOperations => Set<AgentPinOperation>();
    public DbSet<AgentPinCleanupRecord> AgentPinCleanupRecords => Set<AgentPinCleanupRecord>();
    public DbSet<ExpectationWatchState> ExpectationWatchStates => Set<ExpectationWatchState>();
    public DbSet<ExpectationEpisode> ExpectationEpisodes => Set<ExpectationEpisode>();
    public DbSet<ExpectationNudge> ExpectationNudges => Set<ExpectationNudge>();
    public DbSet<SessionRunnerState> SessionRunnerStates => Set<SessionRunnerState>();
    public DbSet<RunnerSeatRelease> RunnerSeatReleases => Set<RunnerSeatRelease>();
    public DbSet<AgentTaskPark> AgentTaskParks => Set<AgentTaskPark>();
    public DbSet<BlockedTaskParkReclaimCursor> BlockedTaskParkReclaimCursors => Set<BlockedTaskParkReclaimCursor>();
    public DbSet<TranscriptQueueDuplicateCheck> TranscriptQueueDuplicateChecks => Set<TranscriptQueueDuplicateCheck>();
    public DbSet<HostOccupancySample> HostOccupancySamples => Set<HostOccupancySample>();
    public DbSet<AgentTaskSyncDebt> AgentTaskSyncDebts => Set<AgentTaskSyncDebt>();
    public DbSet<TaskRetentionMark> TaskRetentionMarks => Set<TaskRetentionMark>();
    public DbSet<TaskRetentionArchive> TaskRetentionArchives => Set<TaskRetentionArchive>();
    public DbSet<WorkerTaskEnd> WorkerTaskEnds => Set<WorkerTaskEnd>();
    public DbSet<ReviewEvidenceCorrection> ReviewEvidenceCorrections => Set<ReviewEvidenceCorrection>();
    public DbSet<PipelineHandoffAction> PipelineHandoffActions => Set<PipelineHandoffAction>();
    public DbSet<PipelineHandoffObservation> PipelineHandoffObservations => Set<PipelineHandoffObservation>();
    public DbSet<CardCompletionAcceptance> CardCompletionAcceptances => Set<CardCompletionAcceptance>();
    public DbSet<CardCompletionReceipt> CardCompletionReceipts => Set<CardCompletionReceipt>();
    public DbSet<CardCompletionShadowEvent> CardCompletionShadowEvents => Set<CardCompletionShadowEvent>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (RuntimeActionTaskFence is not null)
            throw new InvalidOperationException("Deferred task writes require the asynchronous identity fence.");
        PrepareTrackedChanges();
        SnapshotHostLoadEvents();
        var bindingWrites = RunnerBindingWrites();
        var saved = base.SaveChanges(acceptAllChangesOnSuccess);
        NotifyBindingWrites(bindingWrites);
        return saved;
    }

    internal sealed record ActionTaskFence(Guid TaskId, int Attempt, Guid SessionId, DateTime Generation);
    internal ActionTaskFence? RuntimeActionTaskFence { get; set; }

    internal async Task LockTaskAndFenceAsync(Guid taskId, CancellationToken ct)
    {
        var locks = new EfRowLocks(this);
        var fence = RuntimeActionTaskFence;
        var other = fence?.TaskId ?? taskId;
        if (other.CompareTo(taskId) < 0) (taskId, other) = (other, taskId);
        await locks.LockForNoKeyUpdateAsync<AgentTask>(taskId, ct);
        if (other != taskId) await locks.LockForNoKeyUpdateAsync<AgentTask>(other, ct);
        if (fence is not null) await locks.LockForNoKeyUpdateAsync<AgentSession>(fence.SessionId, ct);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        PrepareTrackedChanges();
        SnapshotHostLoadEvents();
        var bindingWrites = RunnerBindingWrites();
        if (RuntimeActionTaskFence is not { } fence)
        {
            var savedDirect = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            NotifyBindingWrites(bindingWrites);
            return savedDirect;
        }
        // Only the bound deferred-task scope opts in. Hold SQL locks over this save,
        // never over report preparation, parent delivery or other external effects.
        await using var transaction = Database.CurrentTransaction is null
            ? await Database.BeginTransactionAsync(cancellationToken) : null;
        await LockTaskAndFenceAsync(fence.TaskId, cancellationToken);
        var tracked = ChangeTracker.Entries<AgentTask>().Single(e => e.Entity.Id == fence.TaskId);
        var status = tracked.Property(t => t.Status).OriginalValue;
        var token = tracked.Property(t => t.ConcurrencyToken).OriginalValue;
        if (!await AgentTasks.AsNoTracking().AnyAsync(t => t.Id == fence.TaskId && t.Attempt == fence.Attempt
                && t.AgentSessionId == fence.SessionId && t.Status == status && t.ConcurrencyToken == token, cancellationToken)
            || !await AgentSessions.AsNoTracking().AnyAsync(s => s.Id == fence.SessionId && s.StartedAt == fence.Generation, cancellationToken))
            throw new DbUpdateConcurrencyException("Deferred runtime task identity changed before commit.");
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        NotifyBindingWrites(bindingWrites);
        return saved;
    }

    private List<Guid> RunnerBindingWrites()
    {
        var ids = new List<Guid>();
        foreach (var entry in ChangeTracker.Entries<AgentSession>())
        {
            if (entry.State != EntityState.Modified)
                continue;
            if (entry.Property(s => s.RunnerId).IsModified
                || entry.Property(s => s.RunnerStoreId).IsModified
                || entry.Property(s => s.RunnerCwd).IsModified)
                ids.Add(entry.Entity.Id);
        }

        return ids;
    }

    private static void NotifyBindingWrites(List<Guid> ids)
    {
        foreach (var id in ids)
            RunnerBindingInvalidation.Notify(id);
    }

    private void PrepareTrackedChanges()
    {
        ChangeTracker.DetectChanges();
        foreach (var entry in ChangeTracker.Entries<AgentTask>().Where(e => e.State == EntityState.Modified))
        {
            var task = entry.Entity;
            if (task.CeilingHoldEpisodeId is not null && task.CeilingAcknowledgedAt is null
                && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled or AgentTaskStatus.Blocked)
                task.CeilingAcknowledgedAt = task.CompletedAt ?? DateTime.UtcNow;
        }
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State == EntityState.Modified && entry.Entity is Agent { Status: not AgentStatus.Stopped } agent
                && entry.Property(nameof(Agent.Status)).IsModified)
            {
                // An archive may have committed after this agent was loaded with two nulls. Force both
                // columns into the status UPDATE so even that start restores visibility atomically.
                agent.WorkerArchiveMarkedAt = null;
                agent.WorkerArchivedAt = null;
                entry.Property(nameof(Agent.WorkerArchiveMarkedAt)).IsModified = true;
                entry.Property(nameof(Agent.WorkerArchivedAt)).IsModified = true;
            }
            if (entry.State is EntityState.Modified or EntityState.Deleted
                && entry.Entity is ReviewEvidenceCorrection or PipelineHandoffObservation or CardCompletionAcceptance or CardCompletionReceipt)
                throw new InvalidOperationException($"{entry.Metadata.ClrType.Name} is append-only.");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        ConfigureHostLoadModel(modelBuilder);
        ConfigureReviewEngineModel(modelBuilder);
        ConfigureByoaModel(modelBuilder);
        ConfigureSettingsModel(modelBuilder);
        CardGrillModel.Configure(modelBuilder);
        AskModel.Configure(modelBuilder);
        TeamHomeModel.Configure(modelBuilder);
        ChangeModel.Configure(modelBuilder);

        modelBuilder.Entity<SessionQueuedMessage>().HasIndex(m => m.SourceTaskSupervisionNoticeId)
            .IsUnique().HasFilter("\"SourceTaskSupervisionNoticeId\" IS NOT NULL");

        modelBuilder.Entity<TaskSupervisionNotice>(entity =>
        {
            entity.HasKey(n => n.Id);
            entity.HasIndex(n => new { n.TaskId, n.Attempt, n.SourceEventId, n.Purpose }).IsUnique()
                .HasDatabaseName("IX_TaskSupervisionNotices_PurposeIdentity");
            entity.HasIndex(n => new { n.NextAttemptAt, n.Id });
            entity.HasIndex(n => n.SessionId);
            entity.HasIndex(n => n.RecipientSessionId);
            entity.HasIndex(n => new { n.NextReportScanAt, n.Id })
                .HasFilter("\"Purpose\" = 1 AND \"ReportWatchClosedAt\" IS NULL AND \"ReportForwardedAt\" IS NULL");
            entity.Property(n => n.Body).HasMaxLength(4000);
            entity.Property(n => n.Digest).HasMaxLength(64);
            entity.Property(n => n.ReportDigest).HasMaxLength(64);
            entity.Property(n => n.ReasonCode).HasMaxLength(200);
            entity.Property(n => n.ReportWatchCloseReason).HasMaxLength(200);
            entity.Property(n => n.ReportText).HasMaxLength(16000);
            foreach (var name in new[] { nameof(TaskSupervisionNotice.TaskId), nameof(TaskSupervisionNotice.Attempt),
                         nameof(TaskSupervisionNotice.SourceEventId), nameof(TaskSupervisionNotice.Purpose),
                         nameof(TaskSupervisionNotice.EpisodeId), nameof(TaskSupervisionNotice.SessionId),
                         nameof(TaskSupervisionNotice.SessionStartedAt), nameof(TaskSupervisionNotice.DispatchedAt),
                         nameof(TaskSupervisionNotice.ParentSessionId), nameof(TaskSupervisionNotice.ParentStartedAt),
                         nameof(TaskSupervisionNotice.RecipientSessionId), nameof(TaskSupervisionNotice.RecipientStartedAt),
                         nameof(TaskSupervisionNotice.RecipientFloor), nameof(TaskSupervisionNotice.Body),
                         nameof(TaskSupervisionNotice.Digest), nameof(TaskSupervisionNotice.CreatedAt),
                         nameof(TaskSupervisionNotice.FailureFrontier), nameof(TaskSupervisionNotice.ReportFloor),
                         nameof(TaskSupervisionNotice.ReportText), nameof(TaskSupervisionNotice.ReportDigest),
                         nameof(TaskSupervisionNotice.ReportFromSequence), nameof(TaskSupervisionNotice.ReportThroughSequence) })
                entity.Property(name).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });

        modelBuilder.Entity<ReviewEvidenceCorrection>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CanonicalBundleDigest).HasMaxLength(64);
            entity.HasIndex(x => new { x.PredecessorOutcomeId, x.CanonicalBundleDigest }).IsUnique()
                .HasDatabaseName("IX_ReviewEvidenceCorrections_Predecessor_Bundle");
        });
        modelBuilder.Entity<PipelineHandoffAction>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RequestDigest).HasMaxLength(64);
            entity.HasIndex(x => new { x.PredecessorTaskId, x.Attempt, x.SettlementEventId, x.NextStage,
                    x.WorkflowRunId, x.PipelineDefinitionRevisionId, x.CurrentStageId, x.WorkflowUpdatedAt })
                .IsUnique().AreNullsDistinct(false).HasDatabaseName("IX_PipelineHandoffActions_Identity");
            entity.HasIndex(x => x.ChildTaskId).IsUnique();
        });
        modelBuilder.Entity<PipelineHandoffObservation>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.ActionId, x.Sequence }).IsUnique();
            entity.HasOne<PipelineHandoffAction>().WithMany().HasForeignKey(x => x.ActionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CardCompletionAcceptance>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.CardId, x.Revision }).IsUnique();
        });
        modelBuilder.Entity<CardCompletionReceipt>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.CardId, x.OperationId, x.AcceptanceRevision }).IsUnique()
                .HasDatabaseName("IX_CardCompletionReceipts_Card_Operation_Acceptance");
            entity.HasOne<CardCompletionAcceptance>().WithMany().HasForeignKey(x => x.AcceptanceId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CardCompletionShadowEvent>(entity =>
        {
            entity.ToTable("CardCompletionShadowEvents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Actor).HasMaxLength(200);
            entity.Property(x => x.Adjudicator).HasMaxLength(200);
            entity.HasIndex(x => x.AcceptanceId).IsUnique()
                .HasDatabaseName("IX_CardCompletionShadowEvents_AcceptanceId");
            entity.HasIndex(x => x.CardId).HasDatabaseName("IX_CardCompletionShadowEvents_CardId");
            entity.HasOne<CardCompletionAcceptance>().WithMany().HasForeignKey(x => x.AcceptanceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(x => x.OperationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentTaskPark>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Revision).IsConcurrencyToken();
            entity.Property(p => p.RunnerId).HasMaxLength(200);
            entity.Property(p => p.FullRef).HasMaxLength(1024);
            entity.Property(p => p.RepositoryIdentity).HasMaxLength(200);
            entity.Property(p => p.EndpointFingerprint).HasMaxLength(200);
            entity.Property(p => p.BaselineSha).HasMaxLength(64);
            entity.Property(p => p.SourceSha).HasMaxLength(64);
            entity.Property(p => p.VerifiedRemoteSha).HasMaxLength(64);
            entity.Property(p => p.SyncSourceSha).HasMaxLength(64);
            entity.Property(p => p.ReportDigest).HasMaxLength(64);
            entity.Property(p => p.PublicationReceiptDigest).HasMaxLength(64);
            entity.Property(p => p.ReasonCode).HasMaxLength(64);
            entity.Property(p => p.SyncReasonCode).HasMaxLength(64);
            entity.HasIndex(p => new { p.TaskId, p.Attempt, p.BlockEventId }).IsUnique();
            entity.HasIndex(p => new { p.State, p.NextAttemptAt });
            entity.HasIndex(p => new { p.SyncState, p.SyncNextAttemptAt });
            entity.HasIndex(p => p.AgentId);
            entity.HasIndex(p => p.RunnerSeatReleaseId);
            entity.HasIndex(p => p.PublicationReceiptId).IsUnique();
            entity.Property(p => p.LegacyDiscovery).HasDefaultValue(false);
        });

        modelBuilder.Entity<TaskRetentionMark>(entity =>
        {
            entity.ToTable("TaskRetentionMarks");
            entity.HasKey(m => m.RootTaskId);
            entity.Property(m => m.Fingerprint).IsRequired().HasMaxLength(64);
            entity.Property(m => m.InventoryVersion).IsRequired().HasMaxLength(64);
            entity.Property(m => m.DeleteRefusal).HasMaxLength(200);
            entity.HasIndex(m => m.DeleteAfter);
        });

        modelBuilder.Entity<WorkerTaskEnd>(entity =>
        {
            entity.HasKey(e => e.TaskId);
            entity.HasIndex(e => e.AgentId);
            entity.HasIndex(e => e.SessionId);
        });

        modelBuilder.Entity<TaskRetentionArchive>(entity =>
        {
            entity.ToTable("TaskRetentionArchives");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.MigrationId).IsRequired().HasMaxLength(150);
            entity.Property(a => a.ProductVersion).IsRequired().HasMaxLength(100);
            entity.Property(a => a.InventoryVersion).IsRequired().HasMaxLength(64);
            entity.Property(a => a.Manifest).IsRequired().HasColumnType("jsonb");
            entity.Property(a => a.Payload).IsRequired();
            entity.Property(a => a.RestoredBy).HasMaxLength(200);
            entity.HasIndex(a => a.RootTaskId);
            entity.HasIndex(a => a.ArchivedAt);
            entity.HasIndex(a => new { a.ArchivedAt, a.Id }).HasFilter("\"WorkerEndsRecorded\" IS NULL");
        });

        modelBuilder.Entity<AgentTaskSyncDebt>(entity =>
        {
            entity.ToTable("AgentTaskSyncDebts");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Revision).IsConcurrencyToken();
            entity.Property(d => d.RunnerId).HasMaxLength(200);
            entity.Property(d => d.RepositoryPath).HasMaxLength(1000);
            entity.Property(d => d.FullRef).HasMaxLength(1024);
            entity.Property(d => d.BaselineSha).HasMaxLength(64);
            entity.Property(d => d.SourceSha).HasMaxLength(64);
            entity.Property(d => d.DesktopBeforeSha).HasMaxLength(64);
            entity.Property(d => d.ConfirmedSha).HasMaxLength(64);
            entity.Property(d => d.EndpointFingerprint).HasMaxLength(200);
            entity.Property(d => d.ReasonCode).IsRequired().HasMaxLength(64);
            entity.HasIndex(d => new { d.TaskId, d.Attempt }).IsUnique();
            entity.HasIndex(d => new { d.State, d.NextAttemptAt });
        });

        modelBuilder.Entity<BlockedTaskParkReclaimCursor>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).ValueGeneratedNever();
        });

        // GitHub #394: the duplicate-queue-row pass's state per ended session; it goes with the session.
        modelBuilder.Entity<TranscriptQueueDuplicateCheck>(entity =>
        {
            entity.HasKey(c => c.AgentSessionId);
            entity.HasOne<AgentSession>().WithMany().HasForeignKey(c => c.AgentSessionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HostOccupancySample>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.HostId).HasMaxLength(200);
            entity.Property(s => s.InventoryState).HasMaxLength(32);
            entity.Property(s => s.InventoryReason).HasMaxLength(256);
            entity.HasIndex(s => new { s.HostId, s.SampledAt });
        });

        modelBuilder.Entity<RunnerSeatRelease>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.RunnerId).HasMaxLength(200);
            entity.Property(r => r.ReasonCode).HasMaxLength(64);
            entity.Property(r => r.OutcomeCode).HasMaxLength(64);
            entity.Property(r => r.ObservationToken).HasMaxLength(200);
            entity.Property(r => r.BindingIdentity).HasMaxLength(200);
            entity.Property(r => r.FileRevision).HasMaxLength(200);
            entity.Property(r => r.Revision).IsConcurrencyToken();
            entity.HasIndex(r => new { r.RunnerId, r.RunnerStoreId, r.SessionId, r.AcceptedStartedAt }).IsUnique();
            entity.HasIndex(r => new { r.State, r.UpdatedAt });
            entity.HasIndex(r => new { r.TaskId, r.Attempt });
            entity.HasIndex(r => r.ActionId).IsUnique();
        });

        modelBuilder.Entity<HostCleanupRun>(entity =>
        {
            entity.ToTable("HostCleanupRuns", table =>
            {
                table.HasCheckConstraint("CK_HostCleanupRuns_Budget",
                    "\"AttemptLimit\" > 0 AND \"ByteLimit\" > 0 AND \"Attempts\" >= 0 AND \"Attempts\" <= \"AttemptLimit\" AND \"ReservedBytes\" >= 0 AND \"ReservedBytes\" <= \"ByteLimit\" AND \"ReclaimedBytes\" >= 0 AND \"EligibleWorktreeBytes\" >= 0");
            });
            entity.HasKey(run => run.Id);
            entity.Property(run => run.HostId).IsRequired().HasMaxLength(64);
            entity.Property(run => run.StorageId).IsRequired().HasMaxLength(200);
            entity.Property(run => run.RunnerStoreId).IsRequired().HasMaxLength(200);
            entity.Property(run => run.ProcessBootId).IsRequired().HasMaxLength(200);
            entity.Property(run => run.SourceSha).IsRequired().HasMaxLength(64);
            entity.Property(run => run.ConfigDigest).IsRequired().HasMaxLength(64);
            entity.Property(run => run.PlanDigest).IsRequired().HasMaxLength(64);
            entity.Property(run => run.ReceiptDigest).HasMaxLength(64);
            entity.Property(run => run.Status).IsRequired().HasMaxLength(64);
            entity.Property(run => run.NextCursor).HasMaxLength(1000);
            entity.HasIndex(run => new { run.StorageId, run.LocalDate }).IsUnique()
                .HasFilter("\"Daily\" = TRUE");
            entity.HasIndex(run => new { run.BoardId, run.HostId, run.PlannedAt });
        });

        modelBuilder.Entity<HostCleanupCandidate>(entity =>
        {
            entity.ToTable("HostCleanupCandidates", table =>
                table.HasCheckConstraint("CK_HostCleanupCandidates_WorktreeInventory",
                    "\"ReclaimedBytes\" >= 0 AND (NOT \"Worktree\" OR (\"ReclaimedBytes\" = 0 AND \"ReservedBytes\" IS NULL AND (\"Outcome\" IS NULL OR \"Outcome\" = 'inventory_only')))"));
            entity.HasKey(candidate => candidate.Id);
            entity.Property(candidate => candidate.CanonicalPath).IsRequired().HasMaxLength(4000);
            entity.Property(candidate => candidate.StorageId).IsRequired().HasMaxLength(200);
            entity.Property(candidate => candidate.FileId).HasMaxLength(200);
            entity.Property(candidate => candidate.OwnerGeneration).HasMaxLength(200);
            entity.Property(candidate => candidate.Family).IsRequired().HasMaxLength(64);
            entity.Property(candidate => candidate.Disposition).IsRequired().HasMaxLength(32);
            entity.Property(candidate => candidate.ReasonCode).IsRequired().HasMaxLength(64);
            entity.Property(candidate => candidate.ContentClass).IsRequired().HasMaxLength(32);
            entity.Property(candidate => candidate.ExistingOwner).IsRequired().HasMaxLength(64);
            entity.Property(candidate => candidate.OwnerRefusalCode).HasMaxLength(64);
            entity.Property(candidate => candidate.Branch).HasMaxLength(300);
            entity.Property(candidate => candidate.SourceSha).HasMaxLength(64);
            entity.Property(candidate => candidate.PushedSha).HasMaxLength(64);
            entity.Property(candidate => candidate.TargetSha).HasMaxLength(64);
            entity.Property(candidate => candidate.Outcome).HasMaxLength(64);
            entity.HasIndex(candidate => new { candidate.RunId, candidate.Ordinal }).IsUnique();
            entity.HasOne(candidate => candidate.Run).WithMany(run => run.Candidates)
                .HasForeignKey(candidate => candidate.RunId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<HostCleanupHold>(entity =>
        {
            entity.ToTable("HostCleanupHolds");
            entity.HasKey(hold => hold.Id);
            entity.Property(hold => hold.HostId).IsRequired().HasMaxLength(64);
            entity.Property(hold => hold.StorageId).IsRequired().HasMaxLength(200);
            entity.Property(hold => hold.CanonicalPath).HasMaxLength(4000);
            entity.Property(hold => hold.OwnerGeneration).HasMaxLength(200);
            entity.Property(hold => hold.UnresolvedTaskPrefix).HasMaxLength(64);
            entity.Property(hold => hold.Reason).IsRequired().HasMaxLength(400);
            entity.Property(hold => hold.Creator).IsRequired().HasMaxLength(200);
            entity.Property(hold => hold.DispositionReason).HasMaxLength(400);
            entity.Property(hold => hold.Revision).IsConcurrencyToken();
            entity.HasIndex(hold => new { hold.BoardId, hold.StorageId, hold.DisposedAt });
        });

        modelBuilder.Entity<HostMaintenanceActivity>(entity =>
        {
            entity.ToTable("HostMaintenanceActivities");
            entity.HasKey(activity => activity.StorageId);
            entity.Property(activity => activity.StorageId).HasMaxLength(200);
            entity.Property(activity => activity.HostId).IsRequired().HasMaxLength(64);
            entity.Property(activity => activity.MaintenanceKind).HasMaxLength(64);
            entity.Property(activity => activity.WorkerStoreId).HasMaxLength(200);
            entity.Property(activity => activity.WorkerBootId).HasMaxLength(200);
            entity.Property(activity => activity.Revision).IsConcurrencyToken();
        });

        modelBuilder.Entity<HostBudget>(entity =>
        {
            entity.ToTable("HostBudgets");
            entity.HasKey(b => b.HostId);
            entity.Property(b => b.HostId).HasMaxLength(64);
            entity.Property(b => b.Reason).IsRequired().HasMaxLength(400);
            entity.Property(b => b.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<OrchestratorInstructionsState>(entity =>
        {
            entity.ToTable("OrchestratorInstructionsStates");
            entity.HasKey(state => state.Id);
            entity.Property(state => state.Id).HasMaxLength(32);
            entity.Property(state => state.Version).IsRequired().HasMaxLength(16);
            entity.Property(state => state.Body).IsRequired();
            entity.Property(state => state.SnapshotJson).IsRequired();
            entity.Property(state => state.WrittenAt).IsRequired();
            entity.Property(state => state.WrittenPath).IsRequired().HasMaxLength(1000);
            entity.Property(state => state.LastReason).HasMaxLength(200);
            entity.Property(state => state.LastWriteError).HasMaxLength(2000);
        });

        modelBuilder.Entity<KeepSixOrchestrator>(entity =>
        {
            entity.ToTable("KeepSixOrchestrators");
            entity.HasKey(row => row.AgentId);
            entity.Property(row => row.Provenance).IsRequired().HasMaxLength(32);
            entity.Property(row => row.Reason).IsRequired().HasMaxLength(KeepSixOrchestrator.ReasonMaxLength);
            entity.Property(row => row.HoldReason).HasMaxLength(KeepSixOrchestrator.HoldReasonMaxLength);
            entity.Property(row => row.UpdatedAt).IsRequired();
            entity.Property(row => row.Revision).IsConcurrencyToken();
            entity.HasOne(row => row.Agent)
                .WithMany()
                .HasForeignKey(row => row.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SessionRunnerState>(entity =>
        {
            entity.ToTable("SessionRunnerStates");
            entity.HasKey(s => s.RunnerId);
            entity.Property(s => s.RunnerId).HasMaxLength(64);
            entity.Property(s => s.DrainReason).HasMaxLength(200);
            entity.Property(s => s.RedirectTo).HasMaxLength(64);
            entity.Property(s => s.RetireReason).HasMaxLength(200);
            entity.Property(s => s.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<FileReviewState>(entity =>
        {
            entity.ToTable("FileReviewStates");
            entity.HasKey(f => f.Id);
            entity.Property(f => f.Path).IsRequired().HasMaxLength(1024);
            entity.Property(f => f.ContentHash).IsRequired().HasMaxLength(64);
            entity.Property(f => f.UpdatedAt).IsRequired();
            entity.HasIndex(f => new { f.AgentId, f.Path }).IsUnique()
                .HasDatabaseName("IX_FileReviewStates_AgentId_Path");
            entity.HasOne(f => f.Agent)
                .WithMany()
                .HasForeignKey(f => f.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FileSectionReview>(entity =>
        {
            entity.ToTable("FileSectionReviews");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Path).IsRequired().HasMaxLength(1024);
            entity.Property(s => s.SectionKey).IsRequired().HasMaxLength(300);
            entity.Property(s => s.ContentHash).IsRequired().HasMaxLength(64);
            entity.Property(s => s.UpdatedAt).IsRequired();
            entity.HasIndex(s => new { s.AgentId, s.Path, s.SectionKey }).IsUnique()
                .HasDatabaseName("IX_FileSectionReviews_AgentId_Path_SectionKey");
            entity.HasOne(s => s.Agent)
                .WithMany()
                .HasForeignKey(s => s.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentReviewCheckpoint>(entity =>
        {
            entity.ToTable("AgentReviewCheckpoints");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.CommitSha).HasMaxLength(64);
            entity.Property(c => c.Reason).IsRequired().HasMaxLength(500);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.HasIndex(c => new { c.AgentId, c.CreatedAt })
                .HasDatabaseName("IX_AgentReviewCheckpoints_AgentId_CreatedAt");
            entity.HasOne(c => c.Agent)
                .WithMany()
                .HasForeignKey(c => c.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReviewThread>(entity =>
        {
            entity.ToTable("ReviewThreads");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Path).IsRequired().HasMaxLength(1024);
            entity.Property(t => t.Snippet).HasMaxLength(2000);
            entity.Property(t => t.CreatedAt).IsRequired();
            entity.Property(t => t.UpdatedAt).IsRequired();
            entity.HasIndex(t => new { t.AgentId, t.Status }).HasDatabaseName("IX_ReviewThreads_AgentId_Status");
            entity.HasIndex(t => new { t.AgentId, t.Path }).HasDatabaseName("IX_ReviewThreads_AgentId_Path");
            entity.HasOne(t => t.Agent)
                .WithMany()
                .HasForeignKey(t => t.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ReviewComment>(entity =>
        {
            entity.ToTable("ReviewComments");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Body).IsRequired();
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.HasIndex(c => new { c.ThreadId, c.CreatedAt }).HasDatabaseName("IX_ReviewComments_ThreadId_CreatedAt");
            entity.HasOne(c => c.Thread)
                .WithMany(t => t.Comments)
                .HasForeignKey(c => c.ThreadId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentSupervisionState>(entity =>
        {
            entity.ToTable("AgentSupervisionStates");
            entity.Property(s => s.HerdrConsecutiveFailures).HasDefaultValue(0);
            entity.Property(s => s.ContinuityResumeFailures).HasDefaultValue(0);
            entity.Property(s => s.AutomaticResumeFailures).HasDefaultValue(0);
            entity.Property(s => s.AutomaticFreshConsumed).HasDefaultValue(false);
            entity.Property(s => s.ContinuityEvidence).HasMaxLength(1000);
            entity.HasKey(s => s.AgentId);
            entity.Property(s => s.UpdatedAt).IsRequired();

            entity.HasOne(s => s.Agent)
                .WithOne()
                .HasForeignKey<AgentSupervisionState>(s => s.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Alert>(entity =>
        {
            entity.ToTable("Alerts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Source).IsRequired().HasMaxLength(Alert.SourceMaxLength);
            entity.Property(a => a.Title).IsRequired().HasMaxLength(Alert.TitleMaxLength);
            entity.Property(a => a.Detail).HasMaxLength(Alert.DetailMaxLength);
            entity.Property(a => a.DedupKey).IsRequired().HasMaxLength(Alert.DedupKeyMaxLength);
            entity.Property(a => a.CreatedAt).IsRequired();

            entity.HasIndex(a => a.CreatedAt).HasDatabaseName("IX_Alerts_CreatedAt");
            entity.HasIndex(a => new { a.DedupKey, a.CreatedAt }).HasDatabaseName("IX_Alerts_DedupKey_CreatedAt");
        });

        modelBuilder.Entity<WorkspaceDiskAlertState>(entity =>
        {
            entity.HasKey(state => new { state.RunnerId, state.VolumePath, state.Severity });
            entity.Property(state => state.RunnerId).HasMaxLength(WorkspaceDiskAlertState.RunnerIdMaxLength);
            entity.Property(state => state.VolumePath).HasMaxLength(WorkspaceDiskAlertState.VolumePathMaxLength);
            entity.Property(state => state.PendingTitle).HasMaxLength(Alert.TitleMaxLength);
            entity.Property(state => state.PendingDetail).HasMaxLength(Alert.DetailMaxLength);
            entity.Property(state => state.PendingDedupKey).HasMaxLength(Alert.DedupKeyMaxLength);
            entity.HasIndex(state => state.PendingAlertId).IsUnique().HasFilter("\"PendingAlertId\" IS NOT NULL");
            entity.HasIndex(state => new { state.NextAttemptAt, state.PendingAlertId })
                .HasFilter("\"PendingAlertId\" IS NOT NULL");
            entity.HasIndex(state => new { state.RunnerId, state.VolumePath, state.Severity })
                .HasDatabaseName("IX_WorkspaceDiskAlertStates_Drained")
                .HasFilter("\"PendingAlertId\" IS NULL");
        });

        modelBuilder.Entity<AgentIncident>(entity =>
        {
            entity.ToTable("AgentIncidents");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Message).IsRequired().HasMaxLength(AgentIncident.MessageMaxLength);
            entity.Property(i => i.FailureReason).HasMaxLength(AgentIncident.FailureReasonMaxLength);
            entity.Property(i => i.CreatedAt).IsRequired();

            entity.HasIndex(i => new { i.AgentId, i.CreatedAt })
                .HasDatabaseName("IX_AgentIncidents_AgentId_CreatedAt");

            entity.HasOne(i => i.Agent)
                .WithMany()
                .HasForeignKey(i => i.AgentId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatChannel>(entity =>
        {
            entity.ToTable("ChatChannels");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Provider).IsRequired().HasMaxLength(50);
            entity.Property(c => c.ExternalId).IsRequired().HasMaxLength(200);
            entity.Property(c => c.Title).HasMaxLength(500);
            entity.Property(c => c.OutboundAgentProfile).HasMaxLength(100);
            entity.Property(c => c.ReplyHandle).HasMaxLength(500);
            entity.Property(c => c.LastMessagePreview).HasMaxLength(500);
            entity.Property(c => c.LastAuthor).HasMaxLength(200);
            entity.Property(c => c.LastReplyPreview).HasMaxLength(500);
            entity.Property(c => c.DigestEnabled).IsRequired().HasDefaultValue(false);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.Property(c => c.UpdatedAt).IsRequired();

            // Upsert key: one row per provider conversation.
            entity.HasIndex(c => new { c.Provider, c.ExternalId }).IsUnique();

            entity.HasOne(c => c.Agent)
                .WithMany()
                .HasForeignKey(c => c.AgentId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChannelOutboundDelivery>(entity =>
        {
            entity.ToTable("ChannelOutboundDeliveries");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.SourceKey).IsRequired().HasMaxLength(64);
            entity.HasIndex(d => d.SourceKey).IsUnique();
            entity.HasIndex(d => new { d.ChannelId, d.CreatedAt });
            entity.HasIndex(d => new { d.State, d.LeaseUntil });
            entity.Property(d => d.CaptureJson).HasColumnType("text");
            entity.HasIndex(d => new { d.SourceSessionId, d.PromptSequence, d.ChannelId })
                .HasDatabaseName("IX_ChannelOutboundDeliveries_RootLookup");
            entity.HasIndex(d => new { d.SourceSessionId, d.PromptSequence, d.ChannelId }, "RootIdentity")
                .IsUnique().HasDatabaseName("IX_ChannelOutboundDeliveries_RootIdentity")
                .HasFilter("\"CaptureJson\" IS NOT NULL AND \"RootDeliveryId\" IS NULL AND \"SendKind\" IN ('main', 'machine')");
            entity.HasIndex(d => new { d.RootDeliveryId, d.FirstTextSequence }).IsUnique()
                .HasFilter("\"RootDeliveryId\" IS NOT NULL")
                .HasDatabaseName("IX_ChannelOutboundDeliveries_TailStart");
            entity.HasOne<ChannelOutboundDelivery>().WithMany().HasForeignKey(d => d.RootDeliveryId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(d => new { d.State, d.NextAttemptAt });
            entity.HasIndex(d => new { d.PublishedAt, d.Id })
                .HasFilter("\"State\" = 4 AND \"MetadataAppliedAt\" IS NULL")
                .HasDatabaseName("IX_ChannelOutboundDeliveries_MetadataRepair");
            entity.Property(d => d.ProfileName).IsRequired().HasMaxLength(100);
            entity.Property(d => d.PromptRevision).IsRequired().HasMaxLength(64);
            entity.Property(d => d.PromptText).IsRequired().HasColumnType("text");
            entity.Property(d => d.Trigger).IsRequired().HasMaxLength(32);
            entity.Property(d => d.SendKind).IsRequired().HasMaxLength(32);
            entity.Property(d => d.InputPath).IsRequired().HasMaxLength(2048);
            entity.Property(d => d.InputSha256).IsRequired().HasMaxLength(64);
            entity.Property(d => d.OutputPath).HasMaxLength(2048);
            entity.Property(d => d.OutputSha256).HasMaxLength(64);
            entity.Property(d => d.FailureReason).HasMaxLength(500);
            entity.Property(d => d.Version).IsConcurrencyToken();
            entity.Property(d => d.ConversionOutcome).HasMaxLength(32);
            entity.HasOne(d => d.Channel).WithMany().HasForeignKey(d => d.ChannelId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ChannelInbound>(entity =>
        {
            entity.ToTable("ChannelInbounds");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Provider).IsRequired().HasMaxLength(50);
            entity.Property(i => i.ConversationId).IsRequired().HasMaxLength(200);
            entity.Property(i => i.NativeMessageId).IsRequired().HasMaxLength(200);
            entity.Property(i => i.EnvelopeJson).HasColumnType("text");
            entity.Property(i => i.AcceptanceSequence).UseIdentityByDefaultColumn();
            entity.HasIndex(i => new { i.Provider, i.ConversationId, i.NativeMessageId }).IsUnique();
            entity.HasIndex(i => new { i.AgentId, i.QueueMessageId, i.AcceptanceSequence });
            entity.HasIndex(i => i.QueueMessageId);
        });

        modelBuilder.Entity<ChannelIngressIncident>(entity =>
        {
            entity.ToTable("ChannelIngressIncidents");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Provider).IsRequired().HasMaxLength(50);
            entity.Property(i => i.ConversationId).IsRequired().HasMaxLength(200);
            entity.Property(i => i.OriginalMessageId).IsRequired().HasMaxLength(200);
            entity.Property(i => i.Topic).IsRequired().HasMaxLength(200);
            entity.Property(i => i.AcknowledgementError).HasMaxLength(1000);
            entity.Property(i => i.AppHostHealth).HasMaxLength(200);
            entity.Property(i => i.CreatedAt).IsRequired();
            entity.HasIndex(i => i.DetectedAt);
            entity.HasIndex(i => new { i.Topic, i.Partition, i.Offset }).IsUnique()
                .HasDatabaseName("IX_ChannelIngressIncidents_Topic_Partition_Offset");
        });

        // Enable JSONB column support for flexible config storage
        // Individual entity configurations will use .HasColumnType("jsonb") on properties

        // GitHub #290: uploaded avatar pictures (one per person) and the icons operators keep out of the random pick.
        modelBuilder.Entity<UserAvatarUpload>(entity =>
        {
            entity.ToTable("UserAvatarUploads");
            entity.HasKey(u => u.UserId);
            entity.HasOne<User>().WithMany().HasForeignKey(u => u.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(u => u.ContentType).HasMaxLength(32);
            entity.Property(u => u.Sha256).HasMaxLength(64);
            entity.Property(u => u.Status).HasMaxLength(16);
            entity.Property(u => u.UploadedBy).HasMaxLength(100);
            entity.Property(u => u.ReviewedBy).HasMaxLength(100);
            entity.HasIndex(u => u.Status);
        });

        modelBuilder.Entity<AvatarIconReservation>(entity =>
        {
            entity.ToTable("AvatarIconReservations");
            entity.HasKey(r => r.Key);
            entity.Property(r => r.Key).HasMaxLength(40);
            entity.Property(r => r.Note).HasMaxLength(200);
            entity.Property(r => r.ReservedBy).HasMaxLength(100);
        });

        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.UserName).IsRequired().HasMaxLength(100);
            entity.Property(u => u.Email).IsRequired().HasMaxLength(256);
            entity.Property(u => u.IsAdmin).IsRequired();
            entity.Property(u => u.DisplayName).HasMaxLength(200);
            entity.Property(u => u.IdentitySource).HasMaxLength(64);
            entity.Property(u => u.ShortAlias).HasMaxLength(16);
            entity.Property(u => u.AvatarIcon).HasMaxLength(40);
            entity.Property(u => u.AvatarSource).HasMaxLength(16);
            entity.Property(u => u.AvatarUploadSha).HasMaxLength(64);
            entity.Property(u => u.CreatedAt).IsRequired();

            entity.HasIndex(u => u.UserName).IsUnique();
            entity.HasIndex(u => u.Email).IsUnique();

            // Seed default admin user (must match CurrentUserMiddleware.DefaultAdminId)
            entity.HasData(new User
            {
                Id = new Guid("a0000000-0000-0000-0000-000000000001"),
                UserName = "admin",
                Email = "admin@antiphon.local",
                IsAdmin = true,
                IsOperator = true,
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
        });

        modelBuilder.Entity<TemplateGroup>(entity =>
        {
            entity.ToTable("TemplateGroups");
            entity.HasKey(g => g.Id);
            entity.Property(g => g.Name).IsRequired().HasMaxLength(200);
            entity.Property(g => g.Description).IsRequired().HasMaxLength(2000);
            entity.Property(g => g.IsBuiltIn).IsRequired();
            entity.Property(g => g.CreatedAt).IsRequired();
            entity.Property(g => g.UpdatedAt).IsRequired();

            entity.HasIndex(g => g.Name).IsUnique().HasDatabaseName("IX_TemplateGroups_Name");
        });

        modelBuilder.Entity<WorkflowTemplate>(entity =>
        {
            entity.ToTable("WorkflowTemplates");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Name).IsRequired().HasMaxLength(200);
            entity.Property(t => t.Description).HasMaxLength(2000);
            entity.Property(t => t.YamlDefinition).IsRequired();
            entity.Property(t => t.IsBuiltIn).IsRequired();
            entity.Property(t => t.CreatedAt).IsRequired();
            entity.Property(t => t.UpdatedAt).IsRequired();

            entity.HasIndex(t => t.Name).IsUnique();

            entity.HasOne(t => t.TemplateGroup)
                .WithMany(g => g.Templates)
                .HasForeignKey(t => t.TemplateGroupId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<LlmProvider>(entity =>
        {
            entity.ToTable("LlmProviders");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Name).IsRequired().HasMaxLength(200);
            entity.Property(p => p.ProviderType).IsRequired();
            entity.Property(p => p.ApiKey).HasMaxLength(500);
            entity.Property(p => p.BaseUrl).HasMaxLength(500);
            entity.Property(p => p.IsEnabled).IsRequired();
            entity.Property(p => p.DefaultModel).HasMaxLength(200);
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.Property(p => p.UpdatedAt).IsRequired();

            entity.HasIndex(p => p.Name).IsUnique();

            entity.HasMany(p => p.ModelRoutings)
                .WithOne(r => r.Provider)
                .HasForeignKey(r => r.ProviderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ModelRouting>(entity =>
        {
            entity.ToTable("ModelRoutings");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.StageName).IsRequired().HasMaxLength(200);
            entity.Property(r => r.ModelName).IsRequired().HasMaxLength(200);
            entity.Property(r => r.ProviderId).IsRequired();
            entity.Property(r => r.CreatedAt).IsRequired();
            entity.Property(r => r.WorkflowTemplateId);

            // Composite unique: same stage name can exist for different templates
            entity.HasIndex(r => new { r.WorkflowTemplateId, r.StageName })
                .IsUnique()
                .HasDatabaseName("IX_ModelRoutings_WorkflowTemplateId_StageName");

            entity.HasOne(r => r.WorkflowTemplate)
                .WithMany()
                .HasForeignKey(r => r.WorkflowTemplateId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.Property(p => p.RepositoryVisibility).HasConversion<string>().HasDefaultValue(RepositoryVisibility.Unknown);
            entity.ToTable("Projects");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Name).IsRequired().HasMaxLength(200);
            entity.Property(p => p.GitRepositoryUrl).IsRequired().HasMaxLength(500);
            entity.Property(p => p.LocalRepositoryPath).HasMaxLength(1000);
            entity.Property(p => p.BaseBranch).IsRequired().HasMaxLength(200).HasDefaultValue("master");
            entity.Property(p => p.ConstitutionPath).IsRequired().HasMaxLength(500)
                .HasDefaultValue("AGENTS.md;CLAUDE.md;README.md");
            entity.Property(p => p.GitHubIntegrationEnabled).IsRequired();
            entity.Property(p => p.NotificationsEnabled).IsRequired();
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.Property(p => p.UpdatedAt).IsRequired();
            entity.Property(p => p.ArchivedReason).HasColumnType("text");
            entity.Property(p => p.ArchivedBy).HasMaxLength(200);
            entity.Property(p => p.DefaultLaunchEnvJson)
                .IsRequired()
                .HasColumnType("jsonb")
                .HasDefaultValue("{}");
            // CARD-0167 S2. Same shape as DefaultLaunchEnvJson: the default states that every
            // project predating the column had no provider endpoint.
            entity.Property(p => p.ProviderEndpointsJson)
                .IsRequired()
                .HasColumnType("jsonb")
                .HasDefaultValue("{}");
            entity.Property(p => p.OrchestratorWorkspaceAcknowledgedAt).IsRequired(false);
            entity.Property(p => p.CommitOnSettle).IsRequired(false);
            entity.Property(p => p.DefaultWorkerWorkspace).HasConversion<string>().HasColumnType("text").IsRequired(false);
            entity.HasIndex(p => p.DefaultPipelineDefinitionId).HasDatabaseName("IX_Projects_DefaultPipelineDefinitionId");
            entity.HasOne(p => p.DefaultPipelineDefinition).WithMany()
                .HasForeignKey(p => p.DefaultPipelineDefinitionId).OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(p => p.Name).IsUnique();
        });

        modelBuilder.Entity<Workflow>(entity =>
        {
            entity.ToTable("Workflows");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.Name).IsRequired().HasMaxLength(200);
            entity.Property(w => w.Description).HasMaxLength(2000);
            entity.Property(w => w.TemplateId).IsRequired();
            entity.Property(w => w.ProjectId).IsRequired();
            entity.Property(w => w.Status).IsRequired();
            entity.Property(w => w.InitialContext).IsRequired();
            entity.Property(w => w.FeatureName).HasMaxLength(200);
            entity.Property(w => w.GitBranchName).IsRequired().HasMaxLength(500);
            entity.Property(w => w.CreatedAt).IsRequired();
            entity.Property(w => w.UpdatedAt).IsRequired();

            entity.HasIndex(w => w.ProjectId).HasDatabaseName("IX_Workflows_ProjectId");
            entity.HasIndex(w => w.TemplateId).HasDatabaseName("IX_Workflows_TemplateId");
            entity.HasIndex(w => w.Status).HasDatabaseName("IX_Workflows_Status");
            entity.HasIndex(w => new { w.ProjectId, w.FeatureName })
                .HasDatabaseName("IX_Workflows_ProjectId_FeatureName");

            entity.HasOne(w => w.Template)
                .WithMany()
                .HasForeignKey(w => w.TemplateId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(w => w.Project)
                .WithMany()
                .HasForeignKey(w => w.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(w => w.CurrentStage)
                .WithMany()
                .HasForeignKey(w => w.CurrentStageId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Stage>(entity =>
        {
            entity.ToTable("Stages");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.WorkflowId).IsRequired();
            entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Description).HasMaxLength(2000);
            entity.Property(s => s.StageOrder).IsRequired();
            entity.Property(s => s.Status).IsRequired();
            entity.Property(s => s.ExecutorType).IsRequired().HasMaxLength(100);
            entity.Property(s => s.ModelName).HasMaxLength(200);
            entity.Property(s => s.GateRequired).IsRequired();
            entity.Property(s => s.CurrentVersion).IsRequired().HasDefaultValue(1);
            entity.Property(s => s.CreatedAt).IsRequired();

            entity.HasIndex(s => s.WorkflowId).HasDatabaseName("IX_Stages_WorkflowId");
            entity.HasIndex(s => new { s.WorkflowId, s.StageOrder })
                .IsUnique()
                .HasDatabaseName("IX_Stages_WorkflowId_StageOrder");

            entity.HasOne(s => s.Workflow)
                .WithMany(w => w.Stages)
                .HasForeignKey(s => s.WorkflowId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GateDecision>(entity =>
        {
            entity.ToTable("GateDecisions");
            entity.HasKey(g => g.Id);
            entity.Property(g => g.StageId).IsRequired();
            entity.Property(g => g.WorkflowId).IsRequired();
            entity.Property(g => g.Action).IsRequired();
            entity.Property(g => g.Feedback).HasMaxLength(4000);
            entity.Property(g => g.DecidedBy).IsRequired();
            entity.Property(g => g.CreatedAt).IsRequired();

            entity.HasIndex(g => g.StageId).HasDatabaseName("IX_GateDecisions_StageId");
            entity.HasIndex(g => g.WorkflowId).HasDatabaseName("IX_GateDecisions_WorkflowId");

            entity.HasOne(g => g.Stage)
                .WithMany(s => s.GateDecisions)
                .HasForeignKey(g => g.StageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(g => g.Workflow)
                .WithMany(w => w.GateDecisions)
                .HasForeignKey(g => g.WorkflowId)
                .OnDelete(DeleteBehavior.NoAction);

            entity.HasOne(g => g.DecidedByUser)
                .WithMany()
                .HasForeignKey(g => g.DecidedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<StageExecution>(entity =>
        {
            entity.ToTable("StageExecutions");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.StageId).IsRequired();
            entity.Property(e => e.WorkflowId).IsRequired();
            entity.Property(e => e.Version).IsRequired();
            entity.Property(e => e.Status).IsRequired();
            entity.Property(e => e.StartedAt).IsRequired();
            entity.Property(e => e.ErrorDetails).HasMaxLength(4000);
            entity.Property(e => e.GitTagName).HasMaxLength(500);
            entity.Property(e => e.TokensIn).IsRequired();
            entity.Property(e => e.TokensOut).IsRequired();
            entity.Property(e => e.EstimatedCostUsd).IsRequired().HasPrecision(18, 6);

            entity.HasIndex(e => e.StageId).HasDatabaseName("IX_StageExecutions_StageId");
            entity.HasIndex(e => e.WorkflowId).HasDatabaseName("IX_StageExecutions_WorkflowId");
            entity.HasIndex(e => new { e.StageId, e.Version })
                .IsUnique()
                .HasDatabaseName("IX_StageExecutions_StageId_Version");

            entity.HasOne(e => e.Stage)
                .WithMany(s => s.StageExecutions)
                .HasForeignKey(e => e.StageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Workflow)
                .WithMany(w => w.StageExecutions)
                .HasForeignKey(e => e.WorkflowId)
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<AuditRecord>(entity =>
        {
            entity.ToTable("AuditRecords");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.EventType).IsRequired();
            entity.Property(a => a.ModelName).HasMaxLength(200);
            entity.Property(a => a.TokensIn).IsRequired();
            entity.Property(a => a.TokensOut).IsRequired();
            entity.Property(a => a.CostUsd).IsRequired().HasPrecision(18, 6);
            entity.Property(a => a.DurationMs).IsRequired();
            entity.Property(a => a.ClientIp).HasMaxLength(100);
            entity.Property(a => a.GitTagName).HasMaxLength(500);
            entity.Property(a => a.Summary).IsRequired().HasMaxLength(2000);
            entity.Property(a => a.FullContent).HasColumnType("jsonb");
            entity.Property(a => a.CreatedAt).IsRequired();

            entity.HasIndex(a => a.WorkflowId).HasDatabaseName("IX_AuditRecords_WorkflowId");
            entity.HasIndex(a => a.StageId).HasDatabaseName("IX_AuditRecords_StageId");
            entity.HasIndex(a => a.CreatedAt).HasDatabaseName("IX_AuditRecords_CreatedAt");
            entity.HasIndex(a => a.EventType).HasDatabaseName("IX_AuditRecords_EventType");

            entity.HasOne(a => a.Workflow)
                .WithMany()
                .HasForeignKey(a => a.WorkflowId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.Stage)
                .WithMany()
                .HasForeignKey(a => a.StageId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.StageExecution)
                .WithMany()
                .HasForeignKey(a => a.StageExecutionId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.User)
                .WithMany()
                .HasForeignKey(a => a.UserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CostLedgerEntry>(entity =>
        {
            entity.ToTable("CostLedgerEntries");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.WorkflowId).IsRequired();
            entity.Property(c => c.StageId).IsRequired();
            entity.Property(c => c.ModelName).IsRequired().HasMaxLength(200);
            entity.Property(c => c.TokensIn).IsRequired();
            entity.Property(c => c.TokensOut).IsRequired();
            entity.Property(c => c.CostUsd).IsRequired().HasPrecision(18, 6);
            entity.Property(c => c.DurationMs).IsRequired();
            entity.Property(c => c.CreatedAt).IsRequired();

            entity.HasIndex(c => c.WorkflowId).HasDatabaseName("IX_CostLedgerEntries_WorkflowId");
            entity.HasIndex(c => c.StageId).HasDatabaseName("IX_CostLedgerEntries_StageId");
            entity.HasIndex(c => c.CreatedAt).HasDatabaseName("IX_CostLedgerEntries_CreatedAt");

            entity.HasOne(c => c.Workflow)
                .WithMany()
                .HasForeignKey(c => c.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.Stage)
                .WithMany()
                .HasForeignKey(c => c.StageId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.StageExecution)
                .WithMany()
                .HasForeignKey(c => c.StageExecutionId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(c => c.AuditRecord)
                .WithMany()
                .HasForeignKey(c => c.AuditRecordId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<GitHubReviewPickup>(entity =>
        {
            entity.HasKey(p => new { p.Repository, p.IssueNumber, p.EventId });
            entity.HasIndex(p => p.TaskId).IsUnique();
            entity.HasIndex(p => p.AdmittedAtUtc);
            entity.Property(p => p.Disposition).IsConcurrencyToken();
        });

        modelBuilder.Entity<Board>(entity =>
        {
            entity.Property(b => b.SyncCardFiles).HasDefaultValue(false);
            entity.Property(b => b.CardFilesDirectorySlug).HasMaxLength(60);
            entity.Property(b => b.CardFilesRepositoryPath).HasMaxLength(1000);
            entity.ToTable("Boards");
            entity.HasKey(b => b.Id);
            entity.Property(b => b.ProjectId).IsRequired();
            entity.Property(b => b.Name).IsRequired().HasMaxLength(200);
            entity.Property(b => b.Description).HasMaxLength(2000);
            entity.Property(b => b.TrackerKind).IsRequired();
            entity.Property(b => b.TrackerActivatedAt);
            entity.Property(b => b.TrackerCommentsPulledAt);
            entity.Property(b => b.MaxConcurrentSessions).IsRequired();
            entity.Property(b => b.CreatedAt).IsRequired();
            entity.Property(b => b.UpdatedAt).IsRequired();
            entity.Property(b => b.ArchivedReason).HasColumnType("text");
            entity.Property(b => b.ArchivedBy).HasMaxLength(200);

            entity.HasIndex(b => b.ProjectId).HasDatabaseName("IX_Boards_ProjectId");
            entity.HasIndex(b => b.PipelineDefinitionId).HasDatabaseName("IX_Boards_PipelineDefinitionId");
            entity.HasOne(b => b.PipelineDefinition).WithMany()
                .HasForeignKey(b => b.PipelineDefinitionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(b => new { b.ProjectId, b.Name })
                .IsUnique()
                .HasDatabaseName("IX_Boards_ProjectId_Name");

            entity.HasOne(b => b.Project)
                .WithMany(p => p.Boards)
                .HasForeignKey(b => b.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<BoardColumn>(entity =>
        {
            entity.ToTable("BoardColumns");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.BoardId).IsRequired();
            entity.Property(c => c.StateKey).IsRequired().HasMaxLength(100);
            entity.Property(c => c.Name).IsRequired().HasMaxLength(200);
            entity.Property(c => c.ColumnOrder).IsRequired();
            entity.Property(c => c.CardStatus).IsRequired();
            entity.Property(c => c.IsActive).IsRequired();
            entity.Property(c => c.IsTerminal).IsRequired();
            entity.Property(c => c.MaxConcurrentSessions);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.Property(c => c.UpdatedAt).IsRequired();

            entity.HasIndex(c => new { c.BoardId, c.StateKey })
                .IsUnique()
                .HasDatabaseName("IX_BoardColumns_BoardId_StateKey");
            entity.HasIndex(c => new { c.BoardId, c.ColumnOrder })
                .IsUnique()
                .HasDatabaseName("IX_BoardColumns_BoardId_ColumnOrder");

            entity.HasOne(c => c.Board)
                .WithMany(b => b.Columns)
                .HasForeignKey(c => c.BoardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTuiProfile>(entity =>
        {
            entity.ToTable("AgentTuiProfiles", table =>
                table.HasCheckConstraint(
                    "CK_AgentTuiProfiles_Kind_Valid",
                    "\"Kind\" IN (0, 1, 2, 3, 4)"));
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).ValueGeneratedNever();
            entity.Property(p => p.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(p => p.Kind).IsRequired();
            entity.Property(p => p.IsEnabled).IsRequired();
            entity.Property(p => p.IsDefault).IsRequired();
            entity.Property(p => p.Source).IsRequired();
            entity.Property(p => p.SourceDefinitionName).HasMaxLength(200);
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.Property(p => p.UpdatedAt).IsRequired();

            entity.HasIndex(p => p.DisplayName)
                .IsUnique()
                .HasDatabaseName("IX_AgentTuiProfiles_DisplayName");

            entity.HasOne(p => p.ActiveRevision)
                .WithMany()
                .HasForeignKey(p => new { p.Id, p.ActiveRevisionId })
                .HasPrincipalKey(r => new { r.ProfileId, r.Id })
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<AgentTuiProfileRevision>(entity =>
        {
            entity.ToTable("AgentTuiProfileRevisions", table =>
            {
                table.HasCheckConstraint(
                    "CK_AgentTuiProfileRevisions_RevisionNumber_Positive",
                    "\"RevisionNumber\" > 0");
                table.HasCheckConstraint(
                    "CK_AgentTuiProfileRevisions_AuthenticationMode_Valid",
                    "\"AuthenticationMode\" IN (0, 1)");
            });
            entity.HasKey(r => r.Id);
            entity.HasAlternateKey(r => new { r.ProfileId, r.Id })
                .HasName("AK_AgentTuiProfileRevisions_ProfileId_Id");
            entity.Property(r => r.ProfileId).IsRequired();
            entity.Property(r => r.RevisionNumber).IsRequired();
            entity.Property(r => r.Executable).IsRequired().HasMaxLength(2000);
            entity.Property(r => r.ArgumentsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.DiscoveryArgumentsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.VersionArgumentsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.WorkingDirectory).HasMaxLength(1000);
            entity.Property(r => r.AuthenticationMode).IsRequired();
            entity.Property(r => r.NonSecretEnvironmentJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.SecretEnvironmentNamesJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.ModelArgumentName).HasMaxLength(100);
            entity.Property(r => r.Guidance).IsRequired().HasMaxLength(4000);
            entity.Property(r => r.CreatedAt).IsRequired();

            entity.HasIndex(r => new { r.ProfileId, r.RevisionNumber })
                .IsUnique()
                .HasDatabaseName("IX_AgentTuiProfileRevisions_ProfileId_RevisionNumber");

            entity.HasOne(r => r.Profile)
                .WithMany(p => p.Revisions)
                .HasForeignKey(r => r.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTuiSecret>(entity =>
        {
            entity.ToTable("AgentTuiSecrets");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.ProfileId).IsRequired();
            entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Ciphertext).IsRequired();
            entity.Property(s => s.ProtectionVersion).IsRequired().HasMaxLength(100);
            entity.Property(s => s.CreatedAt).IsRequired();
            entity.Property(s => s.UpdatedAt).IsRequired();

            entity.HasIndex(s => new { s.ProfileId, s.Name })
                .IsUnique()
                .HasDatabaseName("IX_AgentTuiSecrets_ProfileId_Name");

            entity.HasOne(s => s.Profile)
                .WithMany(p => p.Secrets)
                .HasForeignKey(s => s.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // CARD-0106 S1. Two FILTERED unique indexes, not one composite: a project-scoped key and a
        // global key may deliberately share a name (that IS the override feature), while a duplicate
        // WITHIN a scope is a conflict. Filtered rather than leaning on PG15+ NULLS NOT DISTINCT, so
        // the constraint holds on every server version this deployment could land on.
        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.ToTable("ApiKeys");
            entity.HasKey(k => k.Id);
            entity.Property(k => k.Name).IsRequired().HasMaxLength(128);
            entity.Property(k => k.Ciphertext).IsRequired();
            entity.Property(k => k.ProtectionVersion).IsRequired().HasMaxLength(100);
            entity.Property(k => k.CreatedAt).IsRequired();
            entity.Property(k => k.UpdatedAt).IsRequired();

            entity.HasIndex(k => k.Name)
                .IsUnique()
                .HasFilter("\"ProjectId\" IS NULL")
                .HasDatabaseName("IX_ApiKeys_Name_Global");
            entity.HasIndex(k => new { k.ProjectId, k.Name })
                .IsUnique()
                .HasFilter("\"ProjectId\" IS NOT NULL")
                .HasDatabaseName("IX_ApiKeys_ProjectId_Name");

            entity.HasOne(k => k.Project)
                .WithMany(p => p.ApiKeys)
                .HasForeignKey(k => k.ProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTuiModel>(entity =>
        {
            entity.ToTable("AgentTuiModels");
            entity.HasKey(m => m.Id);
            entity.Property(m => m.ProfileId).IsRequired();
            entity.Property(m => m.Identifier).IsRequired().HasMaxLength(500);
            entity.Property(m => m.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(m => m.Family).HasMaxLength(200);
            entity.Property(m => m.Source).IsRequired();
            entity.Property(m => m.Availability).IsRequired();
            entity.Property(m => m.RunnerVersion).HasMaxLength(200);
            entity.Property(m => m.IsSuggestedDefault).IsRequired();
            entity.Property(m => m.CreatedAt).IsRequired();
            entity.Property(m => m.UpdatedAt).IsRequired();

            entity.HasIndex(m => new { m.ProfileId, m.Identifier })
                .IsUnique()
                .HasDatabaseName("IX_AgentTuiModels_ProfileId_Identifier");

            entity.HasOne(m => m.Profile)
                .WithMany(p => p.Models)
                .HasForeignKey(m => m.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTuiValidationRun>(entity =>
        {
            entity.ToTable("AgentTuiValidationRuns");
            entity.HasKey(v => v.Id);
            entity.Property(v => v.ProfileId).IsRequired();
            entity.Property(v => v.ProfileRevisionId).IsRequired();
            entity.Property(v => v.Operation).IsRequired().HasMaxLength(50);
            entity.Property(v => v.Status).IsRequired();
            entity.Property(v => v.ResultsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(v => v.CapabilitiesJson).IsRequired().HasColumnType("jsonb");
            entity.Property(v => v.RunnerVersion).HasMaxLength(200);
            entity.Property(v => v.Summary).HasMaxLength(4000);
            entity.Property(v => v.CreatedAt).IsRequired();

            entity.HasIndex(v => new { v.ProfileId, v.CreatedAt })
                .HasDatabaseName("IX_AgentTuiValidationRuns_ProfileId_CreatedAt");

            entity.HasOne(v => v.Profile)
                .WithMany(p => p.ValidationRuns)
                .HasForeignKey(v => v.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(v => v.ProfileRevision)
                .WithMany()
                .HasForeignKey(v => new { v.ProfileId, v.ProfileRevisionId })
                .HasPrincipalKey(r => new { r.ProfileId, r.Id })
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<Agent>(entity =>
        {
            entity.ToTable("Agents");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Name).IsRequired().HasMaxLength(200);
            entity.Property(a => a.Slug).IsRequired().HasMaxLength(120);
            entity.Property(a => a.WorkingDirectory).IsRequired().HasMaxLength(1000);
            // GitHub #185: who the agent belongs to, for schedule permissions; null is the instance's own.
            entity.Property(a => a.OwnerLogin).HasMaxLength(200);
            // CARD-0604 D-2: the phone-home runner this agent is bound to. Indexed because the
            // dispatcher resolves runner-bound agents by it on every claim.
            entity.Property(a => a.RunnerId).HasMaxLength(64);
            entity.HasIndex(a => a.RunnerId).HasDatabaseName("IX_Agents_RunnerId");
            entity.Property(a => a.Details).IsRequired().HasMaxLength(4000);
            entity.Property(a => a.AssignmentPolicy).IsRequired();
            entity.Property(a => a.Status).IsRequired();
            // NO HasDefaultValue here: a database default makes EF treat the property as
            // value-generated-on-add, so a CLR value equal to default(enum) — which is Frontier=0 —
            // is OMITTED from the INSERT and the database default silently wins. Frontier was the
            // one tier an agent row could not be created with (CARD-0016, live miss 2026-08-09:
            // every Frontier-dispatched delegate row read High). The entity's own initializer
            // keeps High as the default for creators that don't set it.
            entity.Property(a => a.ModelLevel).IsRequired();
            // Same reasoning as ModelLevel above, and it bites harder here: Normal IS 0, so a
            // HasDefaultValue would make EF omit every explicitly-chosen Normal from the INSERT.
            // The migration's column default backfills existing rows; the model never relies on it.
            entity.Property(a => a.ReplyStyle).IsRequired();
            // CARD-0160: PtyHost IS 0, so HasDefaultValue would make EF omit every explicitly-chosen
            // PtyHost from the INSERT. Migration column default backfills existing rows; model never
            // relies on it (same shape as ReplyStyle / ModelLevel).
            entity.Property(a => a.SessionBackend).IsRequired();
            entity.HasIndex(a => a.StandingSpecialistOwnerId);
            entity.Property(a => a.HerdrWorkspaceLabel).HasMaxLength(Agent.HerdrLabelMaxLength);
            entity.Property(a => a.HerdrTabLabel).HasMaxLength(Agent.HerdrLabelMaxLength);
            entity.Property(a => a.HerdrPlacementEditToken).HasDefaultValue(Guid.Empty);
            entity.Property(a => a.HerdrLabelFollowSequence).HasDefaultValue(0L);
            // CARD-0334. Nullable: null means Auto. No HasDefaultValue — Auto is 0, and a
            // database default would make EF omit an explicit Auto from INSERT (same trap as
            // ReplyStyle / ModelLevel). Existing rows stay null, which IS Auto.
            entity.Property(a => a.PolicyRefreshMode);
            // CARD-0262. Unverified IS 0, so no HasDefaultValue — EF would omit an explicit Unverified
            // from INSERT (same trap as ReplyStyle / ModelLevel). The entity initializer is Unverified.
            entity.Property(a => a.PinClaudeImportMode).IsRequired();
            // Unlike the two above, a default IS wanted here — ClaudeCode is 1, not 0, so the EF
            // sentinel (default(AgentKind) == Raw) can never collide with a legitimately chosen
            // value, and the column default is what states the FACT that every pre-CARD-0084 agent
            // row ran Claude. Same shape as AgentTasks.AgentKind, one slice earlier.
            entity.Property(a => a.Kind).IsRequired().HasDefaultValue(AgentKind.ClaudeCode);
            entity.Property(a => a.ModelId).HasMaxLength(500);
            entity.Property(a => a.PersistentSessionId).HasMaxLength(200);
            // CARD-0106 S2. jsonb, like every other JSON column here; the default states the fact
            // that every agent row predating the column carried no launch environment at all.
            entity.Property(a => a.LaunchEnvJson)
                .IsRequired()
                .HasColumnType("jsonb")
                .HasDefaultValue("{}");
            // CARD-0167 S2. Inherit IS 0, so no HasDefaultValue here (the ReplyStyle / ModelLevel
            // trap: EF would omit an explicit Inherit from INSERT). The migration's column default
            // backfills existing rows; the entity initializer is Inherit.
            entity.Property(a => a.ProviderEndpointMode).IsRequired();
            entity.Property(a => a.ProviderEndpointJson).HasColumnType("jsonb");
            entity.Property(a => a.CreatedAt).IsRequired();
            entity.Property(a => a.UpdatedAt).IsRequired();

            entity.HasIndex(a => a.Slug).IsUnique().HasDatabaseName("IX_Agents_Slug");
            entity.HasIndex(a => a.Status).HasDatabaseName("IX_Agents_Status");
            entity.HasIndex(a => a.BoardId).HasDatabaseName("IX_Agents_BoardId");
            entity.HasIndex(a => a.TuiProfileId).HasDatabaseName("IX_Agents_TuiProfileId");

            entity.HasOne(a => a.DefaultWorkflowTemplate)
                .WithMany()
                .HasForeignKey(a => a.DefaultWorkflowTemplateId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.CurrentCard)
                .WithMany()
                .HasForeignKey(a => a.CurrentCardId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.Board)
                .WithMany()
                .HasForeignKey(a => a.BoardId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.TuiProfile)
                .WithMany(p => p.Agents)
                .HasForeignKey(a => a.TuiProfileId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentBundleAttachment>(entity =>
        {
            entity.ToTable("AgentBundleAttachments");
            // Composite natural key: "this agent carries this bundle" is a fact that can only be
            // true once, so the database says so rather than a service checking for duplicates.
            entity.HasKey(a => new { a.AgentId, a.BundleKey });
            // Matches the longest key the catalog's own naming can produce with room to spare; the
            // value is a filename, not prose.
            entity.Property(a => a.BundleKey).IsRequired().HasMaxLength(100);
            entity.Property(a => a.Position).IsRequired();
            entity.Property(a => a.CreatedAt).IsRequired();

            entity.HasOne(a => a.Agent)
                .WithMany(agent => agent.BundleAttachments)
                .HasForeignKey(a => a.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Card>(entity =>
        {
            entity.Property(c => c.PrivateNotes).IsRequired().HasColumnType("text").HasDefaultValue("");
            entity.Property(c => c.CardFileVisibility).HasConversion<string>().HasDefaultValue(CardFileVisibility.Inherit);
            entity.ToTable("Cards");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.BoardId).IsRequired();
            entity.Property(c => c.BoardColumnId).IsRequired();
            entity.Property(c => c.AgentQueuePosition);
            entity.Property(c => c.Identifier).IsRequired().HasMaxLength(100);
            entity.Property(c => c.Title).IsRequired().HasMaxLength(300);
            // CARD-0350: optional short label. Cap matches CardService.MaxAliasLength; invalid
            // input is a 422, not a Postgres 22001.
            entity.Property(c => c.Alias).HasMaxLength(64);
            entity.Property(c => c.OwnerLogin).HasMaxLength(100);
            entity.Property(c => c.CreatedByLogin).HasMaxLength(100);
            entity.HasIndex(c => c.OwnerLogin);
            // text, not varchar(n): the ceiling belongs in CardService.MaxDescriptionLength, where
            // raising it is a one-line change instead of a migration. As varchar(4000) with no
            // application check, an over-long description sailed past validation and came back as a
            // raw 500 from Postgres ("22001: value too long") — the whole point of the fix.
            entity.Property(c => c.Description).HasColumnType("text");
            // Low IS 0. HasDefaultValue(Normal) makes EF omit Low from INSERT and the column
            // default (Normal) silently wins — CARD-0016's Frontier trap on the importance axis.
            // The CARD-0039 migration's column default backfills existing rows; the entity
            // initializer keeps Normal for creators that don't set it.
            entity.Property(c => c.Importance).IsRequired();
            entity.Property(c => c.ImportanceProvenance).IsRequired().HasDefaultValue(CardImportanceProvenance.Auto);
            // CARD-0544: FullOnly on every existing card; only an explicit content edit opts in.
            entity.Property(c => c.CodeVerificationPolicy).IsRequired().HasDefaultValue(CardVerificationPolicy.FullOnly);
            entity.Property(c => c.ReviewVerificationPolicy).IsRequired().HasDefaultValue(CardVerificationPolicy.FullOnly);
            entity.Property(c => c.RequiredPlatform).IsRequired().HasDefaultValue(RequiredPlatform.Any);
            entity.Property(c => c.Urgency).IsRequired().HasDefaultValue(CardUrgency.Normal);
            entity.Property(c => c.DueAt);
            entity.Property(c => c.EstimateDays).HasPrecision(6, 2);
            entity.Property(c => c.UrgentSince);
            // Nullable, no index: every sort is in memory per column (CARD-0098).
            entity.Property(c => c.Position);
            entity.Property(c => c.LabelsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(c => c.Status).IsRequired();
            entity.Property(c => c.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.Property(c => c.UpdatedAt).IsRequired();
            // Same treatment as Description, and for the same live failure: varchar(1000) turned a
            // long close-out reason into a 500 twice while closing CARD-0042 and CARD-0046, and a
            // review verdict had to be hand-trimmed to exactly 1000 characters to fit.
            entity.Property(c => c.TerminalReason).HasColumnType("text");
            entity.Property(c => c.DecisionNotifiedAt);
            entity.Property(c => c.ArchivedReason).HasColumnType("text");
            entity.Property(c => c.ArchivedBy).HasMaxLength(200);
            entity.Property(c => c.AutoDispatchHeldAt);
            entity.Property(c => c.RevisionCount).IsRequired();

            entity.HasIndex(c => c.BoardId).HasDatabaseName("IX_Cards_BoardId");
            entity.HasIndex(c => c.BoardColumnId).HasDatabaseName("IX_Cards_BoardColumnId");
            entity.HasIndex(c => c.OwnerSessionId).HasDatabaseName("IX_Cards_OwnerSessionId");
            entity.HasIndex(c => c.CurrentWorktreeId).HasDatabaseName("IX_Cards_CurrentWorktreeId");
            entity.HasIndex(c => c.AssignedAgentId).HasDatabaseName("IX_Cards_AssignedAgentId");
            entity.HasIndex(c => new { c.AssignedAgentId, c.AgentQueuePosition })
                .HasDatabaseName("IX_Cards_AssignedAgentId_AgentQueuePosition");
            entity.HasIndex(c => c.ActiveWorkflowRunId).HasDatabaseName("IX_Cards_ActiveWorkflowRunId");
            entity.HasIndex(c => new { c.BoardId, c.Identifier })
                .IsUnique()
                .HasDatabaseName("IX_Cards_BoardId_Identifier");
            entity.HasIndex(c => new { c.BoardId, c.Status })
                .HasDatabaseName("IX_Cards_BoardId_Status");

            entity.HasOne(c => c.Board)
                .WithMany(b => b.Cards)
                .HasForeignKey(c => c.BoardId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(c => c.BoardColumn)
                .WithMany(c => c.Cards)
                .HasForeignKey(c => c.BoardColumnId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(c => c.OwnerSession)
                .WithMany()
                .HasForeignKey(c => c.OwnerSessionId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(c => c.CurrentWorktree)
                .WithMany()
                .HasForeignKey(c => c.CurrentWorktreeId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(c => c.AssignedAgent)
                .WithMany(a => a.QueueCards)
                .HasForeignKey(c => c.AssignedAgentId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(c => c.ActiveWorkflowRun)
                .WithOne()
                .HasForeignKey<Card>(c => c.ActiveWorkflowRunId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CardRevision>(entity =>
        {
            entity.Property(r => r.PrivateNotes).HasColumnType("text");
            entity.Property(r => r.CardFileVisibility).HasConversion<string>();
            entity.ToTable("CardRevisions");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CardId).IsRequired();
            entity.Property(r => r.RevisionNumber).IsRequired();
            entity.Property(r => r.Kind).IsRequired();
            entity.Property(r => r.Importance);
            entity.Property(r => r.Urgency);
            entity.Property(r => r.DueAt);
            entity.Property(r => r.EstimateDays).HasPrecision(6, 2);
            entity.Property(r => r.Position);
            entity.Property(r => r.Title).HasMaxLength(300);
            entity.Property(r => r.Alias).HasMaxLength(64);
            // text + application ceiling, matching Cards.Description — a revision holds a copy of
            // exactly that value, so a tighter column here would 500 on the very edit it records.
            entity.Property(r => r.Description).HasColumnType("text");
            entity.Property(r => r.LabelsJson).HasColumnType("jsonb");
            entity.Property(r => r.Reason).HasColumnType("text");
            // Matches Cards.TerminalReason: text, not varchar — a reopen snapshots the same value
            // the card held, and a tighter column here would 500 on the close-out it records.
            entity.Property(r => r.TerminalReason).HasColumnType("text");
            entity.Property(r => r.EditedBy).HasMaxLength(200);
            entity.Property(r => r.EditedByKind).HasConversion<string>().HasMaxLength(20);
            entity.Property(r => r.RelatedCardIdentifier).HasMaxLength(100);
            entity.Property(r => r.CreatedAt).IsRequired();

            entity.HasIndex(r => new { r.CardId, r.RevisionNumber })
                .IsUnique()
                .HasDatabaseName("IX_CardRevisions_CardId_RevisionNumber");

            entity.HasOne(r => r.Card)
                .WithMany(c => c.Revisions)
                .HasForeignKey(r => r.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PipelineDefinition>(entity =>
        {
            entity.ToTable("PipelineDefinitions");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.Name).IsRequired().HasMaxLength(200);
            entity.Property(d => d.Description).HasMaxLength(2000);
            entity.Property(d => d.Source).IsRequired();
            entity.Property(d => d.ArchivedReason).HasMaxLength(2000);
            entity.Property(d => d.ArchivedBy).HasMaxLength(200);
            entity.HasIndex(d => d.Name).IsUnique().HasDatabaseName("IX_PipelineDefinitions_Name");
            entity.HasOne(d => d.ActiveRevision).WithMany()
                .HasForeignKey(d => new { d.Id, d.ActiveRevisionId })
                .HasPrincipalKey(r => new { r.DefinitionId, r.Id })
                .OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<PipelineDefinitionRevision>(entity =>
        {
            entity.ToTable("PipelineDefinitionRevisions", table =>
                table.HasCheckConstraint("CK_PipelineDefinitionRevisions_RevisionNumber_Positive", "\"RevisionNumber\" > 0"));
            entity.HasKey(r => r.Id);
            entity.Property(r => r.StagesJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.ContentHash).IsRequired().HasMaxLength(8).IsFixedLength();
            entity.Property(r => r.ChangeNote).HasMaxLength(400);
            entity.HasIndex(r => new { r.DefinitionId, r.RevisionNumber }).IsUnique()
                .HasDatabaseName("IX_PipelineDefinitionRevisions_DefinitionId_RevisionNumber");
            entity.HasOne(r => r.Definition).WithMany(d => d.Revisions)
                .HasForeignKey(r => r.DefinitionId).OnDelete(DeleteBehavior.Cascade);
            foreach (var name in new[] { nameof(PipelineDefinitionRevision.DefinitionId),
                nameof(PipelineDefinitionRevision.RevisionNumber), nameof(PipelineDefinitionRevision.StagesJson),
                nameof(PipelineDefinitionRevision.ContentHash), nameof(PipelineDefinitionRevision.CreatedAt) })
                entity.Property(name).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });

        modelBuilder.Entity<CardWorkflowRun>(entity =>
        {
            entity.ToTable("CardWorkflowRuns");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CardId).IsRequired();
            entity.Property(r => r.PipelineDefinitionId).IsRequired();
            entity.Property(r => r.PipelineDefinitionRevisionId).IsRequired();
            entity.Property(r => r.PipelineDefinitionRevisionId).Metadata.SetAfterSaveBehavior(
                Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
            entity.Property(r => r.WorkflowName).IsRequired().HasMaxLength(200);
            entity.Property(r => r.Status).IsRequired();
            entity.Property(r => r.FailureReason).HasMaxLength(4000);
            entity.Property(r => r.CreatedAt).IsRequired();
            entity.Property(r => r.UpdatedAt).IsRequired();

            entity.HasIndex(r => r.PipelineDefinitionId).HasDatabaseName("IX_CardWorkflowRuns_PipelineDefinitionId");
            entity.HasIndex(r => r.PipelineDefinitionRevisionId).HasDatabaseName("IX_CardWorkflowRuns_PipelineDefinitionRevisionId");
            entity.HasIndex(r => new { r.CardId, r.Status }).HasDatabaseName("IX_CardWorkflowRuns_CardId_Status");
            entity.HasIndex(r => r.CardId).IsUnique().HasFilter("\"Status\" IN (0, 1)")
                .HasDatabaseName("IX_CardWorkflowRuns_CardId_Open");
            entity.HasIndex(r => new { r.CardId, r.Id })
                .IsUnique()
                .HasDatabaseName("IX_CardWorkflowRuns_CardId_Id");

            entity.HasOne(r => r.Card)
                .WithMany(c => c.WorkflowRuns)
                .HasForeignKey(r => r.CardId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(r => r.PipelineDefinition)
                .WithMany()
                .HasForeignKey(r => r.PipelineDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.PipelineDefinitionRevision)
                .WithMany(revision => revision.Runs)
                .HasForeignKey(r => r.PipelineDefinitionRevisionId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(r => r.CurrentStage)
                .WithMany()
                .HasForeignKey(r => r.CurrentStageId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CardWorkflowStage>(entity =>
        {
            entity.ToTable("CardWorkflowStages");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.CardWorkflowRunId).IsRequired();
            entity.Property(s => s.StageOrder).IsRequired();
            entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Role).IsRequired();
            entity.Property(s => s.BundleKey).IsRequired().HasMaxLength(100);
            entity.Property(s => s.AllowedNextJson).IsRequired().HasColumnType("jsonb");
            entity.Property(s => s.Status).IsRequired();
            entity.Property(s => s.ResultSummary).HasMaxLength(4000);
            entity.Property(s => s.FailureReason).HasMaxLength(4000);
            entity.Property(s => s.CreatedAt).IsRequired();
            entity.Property(s => s.UpdatedAt).IsRequired();

            entity.HasIndex(s => new { s.CardWorkflowRunId, s.StageOrder })
                .IsUnique()
                .HasDatabaseName("IX_CardWorkflowStages_RunId_StageOrder");
            entity.HasIndex(s => new { s.CardWorkflowRunId, s.Role }).IsUnique()
                .HasDatabaseName("IX_CardWorkflowStages_RunId_Role");
            entity.HasIndex(s => new { s.CardWorkflowRunId, s.Id })
                .IsUnique()
                .HasDatabaseName("IX_CardWorkflowStages_RunId_Id");

            entity.HasOne(s => s.CardWorkflowRun)
                .WithMany(r => r.Stages)
                .HasForeignKey(s => s.CardWorkflowRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentSession>(entity =>
        {
            entity.ToTable("AgentSessions", t => t.HasCheckConstraint(
                "CK_AgentSessions_RunnerBinding_AllOrNone",
                """("RunnerId" IS NULL AND "RunnerStoreId" IS NULL AND "RunnerCwd" IS NULL) OR ("RunnerId" IS NOT NULL AND "RunnerStoreId" IS NOT NULL AND "RunnerCwd" IS NOT NULL)"""));
            entity.HasIndex(s => new { s.StandingAgentId, s.CreatedAt });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.CardId).IsRequired(false);
            entity.Property(s => s.DefinitionName).IsRequired().HasMaxLength(100);
            entity.Property(s => s.AgentKind).IsRequired();
            // CARD-0160: snapshot of Agent.SessionBackend at row creation. Same no-HasDefaultValue
            // reasoning as Agents.SessionBackend (0 is a real value).
            entity.Property(s => s.SessionBackend).IsRequired();
            entity.Property(s => s.Status).IsRequired();
            entity.Property(s => s.Cwd).IsRequired().HasMaxLength(1000);
            entity.Property(s => s.RunnerId).HasMaxLength(64);
            entity.Property(s => s.RunnerCwd).HasMaxLength(1000);
            entity.HasIndex(s => s.RunnerId).HasDatabaseName("IX_AgentSessions_RunnerId");
            entity.Property(s => s.PinLaunchHash).HasMaxLength(64);
            entity.Property(s => s.PinLaunchAbsolutePath).HasMaxLength(2000);
            entity.Property(s => s.PinLastNotifiedHash).HasMaxLength(64);
            entity.Property(s => s.Cols).IsRequired();
            entity.Property(s => s.Rows).IsRequired();
            entity.Property(s => s.CreatedAt).IsRequired();
            entity.Property(s => s.StartedAt).IsRequired();
            entity.Property(s => s.LastSeenAt).IsRequired();
            entity.Property(s => s.FailureReason).HasMaxLength(2000);
            entity.Property(s => s.ExitStopIntentJson).HasMaxLength(4096);
            // CARD-0256. Unknown (0) on every pre-existing row — a Stopped session is not
            // evidence of an operator action until a later write records one.
            entity.Property(s => s.TerminationSource).IsRequired()
                .HasDefaultValue(SessionTerminationSource.Unknown);
            // CARD-0324. Null on every pre-existing row — a Failed session is not a
            // sign-in block until a later write records one.
            entity.Property(s => s.LaunchBlock);
            // CARD-0340. Null on every pre-existing row — a Starting session is not a resumed
            // launch until this process stamps it.
            entity.Property(s => s.LaunchResumedAt);
            entity.Property(s => s.DelegationTokenHash).HasMaxLength(64);
            entity.Property(s => s.EffectiveModelId).HasMaxLength(500);
            // Stamps, not text — one "key vhash8" per composed bundle. Generous but bounded: the
            // whole catalog stamped at once is a few hundred characters, and a column that could
            // grow without limit would be a composed-text store by accident.
            entity.Property(s => s.ComposedBundleStamp).HasMaxLength(2000);
            // CARD-0334 S1. Same bound as the bundle stamp; the default file list is a few
            // hundred characters. PolicyNotifiedStamp holds both lines concatenated, so 4000.
            entity.Property(s => s.InstructionFileStamp).HasMaxLength(2000);
            entity.Property(s => s.OrchestratorInstructionsVersion).HasMaxLength(16);
            entity.Property(s => s.PolicyNotifiedStamp).HasMaxLength(4000);

            entity.HasIndex(s => s.DelegationTokenHash)
                .HasDatabaseName("IX_AgentSessions_DelegationTokenHash");
            entity.HasIndex(s => s.CardId).HasDatabaseName("IX_AgentSessions_CardId");
            entity.HasIndex(s => s.WorktreeId).HasDatabaseName("IX_AgentSessions_WorktreeId");
            entity.HasIndex(s => s.TuiProfileRevisionId).HasDatabaseName("IX_AgentSessions_TuiProfileRevisionId");
            entity.HasIndex(s => new { s.CardId, s.Status })
                .HasDatabaseName("IX_AgentSessions_CardId_Status");

            entity.HasOne(s => s.Card)
                .WithMany(c => c.AgentSessions)
                .HasForeignKey(s => s.CardId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(s => s.Worktree)
                .WithMany(w => w.AgentSessions)
                .HasForeignKey(s => s.WorktreeId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(s => s.TuiProfileRevision)
                .WithMany(r => r.Sessions)
                .HasForeignKey(s => s.TuiProfileRevisionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SessionRuntimeAction>(entity =>
        {
            entity.ToTable("SessionRuntimeActions");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.TriggerKind).HasMaxLength(40);
            entity.Property(a => a.FailureReason).HasMaxLength(200);
            entity.Property(a => a.UiProjectionDelta).HasColumnType("bytea");
            entity.HasIndex(a => new { a.AgentSessionId, a.Sequence, a.TriggerKind }).IsUnique();
            entity.HasIndex(a => new { a.DueAt, a.AgentSessionId });
            entity.HasOne<AgentSession>().WithMany().HasForeignKey(a => a.AgentSessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<TranscriptEntry>().WithMany().HasForeignKey(a => a.TranscriptEntryId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SessionTranscriptSummary>(entity =>
        {
            entity.ToTable("SessionTranscriptSummaries");
            entity.HasKey(s => s.AgentSessionId);
            entity.HasOne<AgentSession>().WithMany().HasForeignKey(s => s.AgentSessionId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(s => s.SchemaVersion).HasDefaultValue(1);
            entity.Property(s => s.Valid).HasDefaultValue(false);
            entity.Property(s => s.LastKind).HasMaxLength(40);
            entity.HasIndex(s => new { s.NextBackfillAttemptAt, s.AgentSessionId })
                .HasDatabaseName("IX_SessionTranscriptSummaries_Incomplete")
                .HasFilter("NOT \"Valid\" OR \"SchemaVersion\" <> 1");
        });

        modelBuilder.Entity<SessionCompactionFacts>(entity =>
        {
            entity.ToTable("SessionCompactionFacts");
            entity.HasKey(s => s.AgentSessionId);
            entity.HasOne<AgentSession>().WithMany().HasForeignKey(s => s.AgentSessionId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(s => s.AdditiveKind).HasMaxLength(40);
            entity.Property(s => s.AdditiveModel).HasMaxLength(200);
            entity.Property(s => s.TurnSumKind).HasMaxLength(40);
            entity.Property(s => s.TurnSumModel).HasMaxLength(200);
            entity.Property(s => s.SequenceInvalidatorKind).HasMaxLength(40);
            entity.Property(s => s.TimeInvalidatorKind).HasMaxLength(40);
        });

        modelBuilder.Entity<TranscriptEntry>(entity =>
        {
            entity.ToTable("TranscriptEntries");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.AgentSessionId).IsRequired();
            entity.Property(t => t.Sequence).IsRequired();
            entity.Property(t => t.Kind).IsRequired().HasMaxLength(40);
            entity.Property(t => t.Uuid).HasMaxLength(64);
            entity.Property(t => t.ParentUuid).HasMaxLength(64);
            entity.Property(t => t.Role).HasMaxLength(40);
            entity.Property(t => t.ToolName).HasMaxLength(200);
            entity.Property(t => t.ToolUseId).HasMaxLength(120);
            entity.Property(t => t.StopReason).HasMaxLength(60);
            entity.Property(t => t.ApiCallId).HasMaxLength(120);
            entity.Property(t => t.ApiErrorClass).HasMaxLength(60);
            entity.Property(t => t.Model).HasMaxLength(200);
            entity.Property(t => t.CreatedAt).IsRequired();

            // (AgentSessionId, Sequence) is the natural idempotency key for ingestion.
            entity.HasIndex(t => new { t.AgentSessionId, t.Sequence })
                .IsUnique()
                .HasDatabaseName("IX_TranscriptEntries_AgentSessionId_Sequence");

            // CARD-1773. The park stamp's max UserPrompt/QueuedUserPrompt sequence filters Kind.
            // The unique sequence index has no Kind, so that read heap-fetches the session's range.
            entity.HasIndex(t => new { t.AgentSessionId, t.Kind, t.Sequence })
                .HasDatabaseName("IX_TranscriptEntries_AgentSessionId_Kind_Sequence")
                .IsCreatedConcurrently();

            // UUID is shared by normalized kinds from one native line: deliberately nonunique.
            entity.HasIndex(t => new { t.AgentSessionId, t.Uuid })
                .HasDatabaseName("IX_TranscriptEntries_AgentSessionId_Uuid")
                .IncludeProperties(t => t.Kind)
                .HasFilter("\"Uuid\" IS NOT NULL")
                .IsCreatedConcurrently();

            // A separate MODEL name keeps this partial index from replacing the unique index
            // above on the same properties. Both boundary maxima remain independently indexed.
            entity.HasIndex(t => new { t.AgentSessionId, t.Sequence },
                    "IX_TranscriptEntries_End_AgentSessionId_Sequence")
                .HasDatabaseName("IX_TranscriptEntries_End_AgentSessionId_Sequence")
                .HasFilter(TranscriptWorkingStateQuery.EndPredicate)
                .IsCreatedConcurrently();
            entity.HasIndex(t => new { t.AgentSessionId, t.Timestamp })
                .HasDatabaseName("IX_TranscriptEntries_End_AgentSessionId_Timestamp")
                .HasFilter($"({TranscriptWorkingStateQuery.EndPredicate}) AND \"Timestamp\" IS NOT NULL")
                .IsCreatedConcurrently();

            // CARD-0072: the recovery sweep adopts IsApiError = true TurnEnd rows. Without a
            // partial index that is a growing full-table scan every minute.
            entity.HasIndex(t => t.IsApiError)
                .HasDatabaseName("IX_TranscriptEntries_IsApiError")
                .HasFilter("\"IsApiError\" = true");
            entity.Property(t => t.ApiErrorTimeZoneId).HasMaxLength(100);

            entity.HasOne(t => t.AgentSession)
                .WithMany()
                .HasForeignKey(t => t.AgentSessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // CARD-2395. Primary key only. No foreign key: the identity must outlive a transcript
        // delete, and creating the table must not lock or scan TranscriptEntries.
        modelBuilder.Entity<TranscriptNullUuidIdentity>(entity =>
        {
            entity.ToTable("TranscriptNullUuidIdentities");
            entity.HasKey(e => new { e.AgentSessionId, e.Identity });
            entity.Property(e => e.AgentSessionId).IsRequired();
            entity.Property(e => e.Identity).IsRequired().HasMaxLength(64);
        });

        modelBuilder.Entity<ApiErrorRecovery>(entity =>
        {
            entity.ToTable("ApiErrorRecoveries");
            entity.HasKey(r => r.Id);
            // PostgreSQL's system row version prevents a sweep repair from overwriting a
            // settlement that just resolved this recovery as QuotaBlocked.
            entity.Property<uint>("xmin").IsRowVersion();
            entity.Property(r => r.AgentSessionId).IsRequired();
            entity.Property(r => r.StubSequence).IsRequired();
            entity.Property(r => r.StubUuid).HasMaxLength(64);
            entity.Property(r => r.Classification).IsRequired();
            entity.Property(r => r.ApiErrorClass).HasMaxLength(60);
            entity.Property(r => r.DetectedAt).IsRequired();
            entity.Property(r => r.AttemptCount).IsRequired();
            entity.Property(r => r.ResolvedReason).HasMaxLength(80);

            entity.HasIndex(r => new { r.AgentSessionId, r.StubSequence })
                .IsUnique()
                .HasDatabaseName("IX_ApiErrorRecoveries_AgentSessionId_StubSequence");
            entity.HasIndex(r => r.NextAttemptAt)
                .HasDatabaseName("IX_ApiErrorRecoveries_NextAttemptAt");
            entity.Property(r => r.EvidenceStatus).HasMaxLength(80);
            entity.Property(r => r.EvidenceDigest).HasMaxLength(64);

            entity.HasOne(r => r.AgentSession)
                .WithMany()
                .HasForeignKey(r => r.AgentSessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SessionQueuedMessage>(entity =>
        {
            entity.Property(m => m.RuntimeActionKey).HasMaxLength(160);
            entity.HasIndex(m => new { m.AgentSessionId, m.RuntimeActionKey }).IsUnique()
                .HasFilter("\"RuntimeActionKey\" IS NOT NULL");
            entity.HasIndex(m => new { m.AgentSessionId, m.ReviewThreadId })
                .HasFilter("\"ReviewThreadId\" IS NOT NULL AND \"ReviewReplyConsumedAt\" IS NULL");
            entity.HasOne<ChannelOutboundDelivery>().WithMany()
                .HasForeignKey(m => m.ChannelOutboundDeliveryId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(m => m.ChannelOutboundDeliveryId);
            entity.HasIndex(m => m.SourceChannelInboundId).IsUnique()
                .HasFilter("\"SourceChannelInboundId\" IS NOT NULL");
            entity.Property(m => m.PinRefreshKey).HasMaxLength(80);
            entity.Property(m => m.PinRequestedHash).HasMaxLength(64);
            entity.HasIndex(m => new { m.AgentSessionId, m.PinRefreshKey })
                .IsUnique()
                .HasFilter("\"PinRefreshKey\" IS NOT NULL")
                .HasDatabaseName("IX_SessionQueuedMessages_AgentSessionId_PinRefreshKey");
            entity.Property(m => m.RulesRefreshKey).HasMaxLength(80);
            entity.Property(m => m.RulesReceiptJson).HasColumnType("jsonb");
            entity.HasIndex(m => new { m.AgentSessionId, m.RulesRefreshKey }).IsUnique();
            entity.ToTable("SessionQueuedMessages");
            entity.HasKey(m => m.Id);
            entity.Property(m => m.AgentSessionId).IsRequired();
            entity.Property(m => m.Body).IsRequired().HasColumnType("text");
            entity.Property(m => m.RemoteSpillBody).HasColumnType("text");
            entity.Property(m => m.RemoteSpillRelativePath).HasMaxLength(160);
            entity.Property(m => m.Status).IsRequired();
            entity.Property(m => m.Sequence).IsRequired();
            entity.Property(m => m.ContentDigest).HasColumnType("text");
            entity.Property(m => m.NoteHeader).HasColumnType("text");
            entity.Property(m => m.HoldUntil).IsRequired(false);
            entity.HasIndex(m => m.Id).HasDatabaseName("IX_SessionQueuedMessages_CompletionWakeup")
                .HasFilter("\"Status\" = 0 AND \"DeliveryAttempts\" = 0 "
                    + "AND \"SourceTaskId\" IS NOT NULL AND \"ContentDigest\" IS NOT NULL");
            // The sweep pages by Id. After a flush we seek the first future hold for one session.
            entity.HasIndex(m => new { m.AgentSessionId, m.HoldUntil })
                .HasDatabaseName(HotProbeIndexes.CompletionHoldName)
                .HasFilter(HotProbeIndexes.CompletionHoldFilter);
            entity.Property(m => m.CreatedAt).IsRequired();
            entity.Property(m => m.DeliveryAttempts).IsRequired().HasDefaultValue(0);
            entity.Property(m => m.WithholdCount).IsRequired().HasDefaultValue(0);
            entity.Property(m => m.LastWithholdReason).HasMaxLength(200);
            entity.HasIndex(m => new { m.FirstWithheldAt, m.Id })
                .HasDatabaseName("IX_SessionQueuedMessages_AgedChannelWithhold")
                .HasFilter("\"Origin\" = 1 AND \"Status\" = 0 AND \"DeliveryAttempts\" = 0 "
                    + "AND \"LastDeliveryStartedAt\" IS NULL AND \"LastDeliveryBaselineSequence\" IS NULL "
                    + "AND \"DeliveryVerdict\" IS NULL AND \"WithholdCount\" > 0 AND \"FirstWithheldAt\" IS NOT NULL");


            // Pending messages for a session are flushed in FIFO order.
            entity.HasIndex(m => new { m.AgentSessionId, m.Status, m.Sequence })
                .HasDatabaseName("IX_SessionQueuedMessages_AgentSessionId_Status_Sequence");
            // CARD-2906. Empty receipt and interrupted-sent probes. The filters are HotProbeIndexes.
            entity.HasIndex(m => m.AgentSessionId)
                .HasDatabaseName(HotProbeIndexes.DeliveredSpillName)
                .HasFilter(HotProbeIndexes.DeliveredSpillFilter);
            entity.HasIndex(m => new { m.AgentSessionId, m.LastDeliveryStartedAt, m.Sequence })
                .HasDatabaseName(HotProbeIndexes.InterruptedSentName)
                .HasFilter(HotProbeIndexes.InterruptedSentFilter);

            entity.HasIndex(m => m.SourceScheduleId)
                .HasDatabaseName("IX_SessionQueuedMessages_SourceScheduleId");
            entity.Property(m => m.CapacityRecoveryActionKey).HasMaxLength(80);
            entity.HasIndex(m => m.CapacityRecoveryActionKey)
                .IsUnique()
                .HasFilter("\"CapacityRecoveryActionKey\" IS NOT NULL")
                .HasDatabaseName("IX_SessionQueuedMessages_CapacityRecoveryActionKey");

            // CARD-0067: the channel-reply correlation sweep is a GLOBAL query over the handful of
            // rows still owed a reply, so it gets a partial index rather than a table scan.
            entity.HasIndex(m => new { m.Origin, m.Status })
                .HasDatabaseName("IX_SessionQueuedMessages_OpenChannelCorrelations")
                .HasFilter("\"ChannelReplySettledAt\" IS NULL");

            // rt.check.completion-note: one conversation's delegation rows, not every row the orchestrator ever got.
            entity.HasIndex(m => new { m.AgentSessionId, m.ConversationKey })
                .HasDatabaseName("IX_SessionQueuedMessages_DelegationConversation")
                .HasFilter("\"Origin\" = 3");

            entity.HasOne(m => m.AgentSession)
                .WithMany()
                .HasForeignKey(m => m.AgentSessionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(m => m.MaintenanceEvidence).HasMaxLength(500);
            entity.HasIndex(m => new { m.AgentSessionId, m.MaintenanceAcceptedStartedAt })
                .IsUnique()
                .HasFilter("\"MaintenanceSlotActive\" = TRUE")
                .HasDatabaseName("IX_SessionQueuedMessages_ActiveAutomaticArm");
            entity.HasIndex(m => m.DeferredFromRunAttemptId)
                .IsUnique()
                .HasFilter("\"DeferredFromRunAttemptId\" IS NOT NULL")
                .HasDatabaseName("IX_SessionQueuedMessages_DeferredFromRunAttemptId");
        });

        modelBuilder.Entity<RemoteControlModalEpisode>(entity =>
        {
            entity.ToTable("RemoteControlModalEpisodes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SessionId).IsRequired();
            entity.Property(e => e.AcceptedStartedAt).IsRequired();
            entity.Property(e => e.FirstObservedAt).IsRequired();
            entity.Property(e => e.LastObservedAt).IsRequired();
            entity.Property(e => e.LastTransition).HasMaxLength(80);
            entity.HasIndex(e => new { e.SessionId, e.AcceptedStartedAt })
                .IsUnique()
                .HasFilter("\"ResolvedAt\" IS NULL")
                .HasDatabaseName("IX_RemoteControlModalEpisodes_OpenGeneration");
            entity.HasIndex(e => e.ResolvedAt)
                .HasDatabaseName("IX_RemoteControlModalEpisodes_ResolvedAt");
            entity.HasOne(e => e.AgentSession)
                .WithMany()
                .HasForeignKey(e => e.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RunAttempt>(entity =>
        {
            entity.ToTable("RunAttempts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.CardId).IsRequired();
            entity.Property(a => a.AttemptNumber).IsRequired();
            entity.Property(a => a.Phase).IsRequired();
            entity.Property(a => a.CreatedAt).IsRequired();
            entity.Property(a => a.StartedAt).IsRequired();
            entity.Property(a => a.LastEventAt).IsRequired();
            entity.Property(a => a.PhaseStartedAt).IsRequired();
            entity.Property(a => a.PhaseDurationsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(a => a.Prompt).IsRequired();
            entity.Property(a => a.ErrorDetails).HasMaxLength(4000);

            entity.HasIndex(a => a.CardId).HasDatabaseName("IX_RunAttempts_CardId");
            entity.HasIndex(a => a.AgentSessionId).HasDatabaseName("IX_RunAttempts_AgentSessionId");
            entity.HasIndex(a => a.WorktreeId).HasDatabaseName("IX_RunAttempts_WorktreeId");
            entity.HasIndex(a => a.BoardWorkflowDefinitionId).HasDatabaseName("IX_RunAttempts_BoardWorkflowDefinitionId");
            entity.HasIndex(a => new { a.CardId, a.AttemptNumber })
                .IsUnique()
                .HasDatabaseName("IX_RunAttempts_CardId_AttemptNumber");

            entity.HasOne(a => a.Card)
                .WithMany(c => c.RunAttempts)
                .HasForeignKey(a => a.CardId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(a => a.AgentSession)
                .WithMany(s => s.RunAttempts)
                .HasForeignKey(a => a.AgentSessionId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.Worktree)
                .WithMany(w => w.RunAttempts)
                .HasForeignKey(a => a.WorktreeId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(a => a.BoardWorkflowDefinition)
                .WithMany()
                .HasForeignKey(a => a.BoardWorkflowDefinitionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Worktree>(entity =>
        {
            entity.ToTable("Worktrees");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.CardId).IsRequired();
            entity.Property(w => w.RepoPath).IsRequired().HasMaxLength(1000);
            entity.Property(w => w.Path).IsRequired().HasMaxLength(1000);
            entity.Property(w => w.Branch).IsRequired().HasMaxLength(500);
            entity.Property(w => w.BaseRef).IsRequired().HasMaxLength(500);
            entity.Property(w => w.Status).IsRequired();
            entity.Property(w => w.CreatedAt).IsRequired();
            entity.Property(w => w.LastTouchedAt).IsRequired();

            entity.HasIndex(w => w.CardId).HasDatabaseName("IX_Worktrees_CardId");
            entity.HasIndex(w => w.Path).IsUnique().HasDatabaseName("IX_Worktrees_Path");
            entity.HasIndex(w => w.Branch).HasDatabaseName("IX_Worktrees_Branch");
            entity.HasIndex(w => new { w.Status, w.LastTouchedAt })
                .HasDatabaseName("IX_Worktrees_Status_LastTouchedAt");

            entity.HasOne(w => w.Card)
                .WithMany(c => c.Worktrees)
                .HasForeignKey(w => w.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BoardWorkflowDefinition>(entity =>
        {
            entity.ToTable("BoardWorkflowDefinitions");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.BoardId).IsRequired();
            entity.Property(d => d.Version).IsRequired();
            entity.Property(d => d.Name).IsRequired().HasMaxLength(200);
            entity.Property(d => d.Content).IsRequired();
            entity.Property(d => d.IsActive).IsRequired();
            entity.Property(d => d.CreatedAt).IsRequired();
            entity.Property(d => d.UpdatedAt).IsRequired();

            entity.HasIndex(d => new { d.BoardId, d.Version })
                .IsUnique()
                .HasDatabaseName("IX_BoardWorkflowDefinitions_BoardId_Version");
            entity.HasIndex(d => new { d.BoardId, d.IsActive })
                .HasDatabaseName("IX_BoardWorkflowDefinitions_BoardId_IsActive");

            entity.HasOne(d => d.Board)
                .WithMany(b => b.WorkflowDefinitions)
                .HasForeignKey(d => d.BoardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExternalIssueRef>(entity =>
        {
            entity.ToTable("ExternalIssueRefs");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CardId).IsRequired();
            entity.Property(r => r.TrackerKind).IsRequired();
            entity.Property(r => r.ExternalId).IsRequired().HasMaxLength(200);
            entity.Property(r => r.ExternalKey).IsRequired().HasMaxLength(200);
            entity.Property(r => r.Url).HasMaxLength(1000);
            entity.Property(r => r.RawPayloadJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.LastSyncedAt).IsRequired();
            entity.Property(r => r.Origin).IsRequired();
            entity.Property(r => r.LastKnownExternalState).HasMaxLength(40);
            entity.Property(r => r.LastRevisionSynced).IsRequired();
            entity.Property(r => r.LastOutboundSyncedAt);
            entity.Property(r => r.Author).HasMaxLength(200);
            entity.Property(r => r.AuthorIsOperator);
            entity.Property(r => r.PushRefusedAt);
            entity.Property(r => r.PushRefusal).HasMaxLength(100);

            entity.HasIndex(r => r.CardId).IsUnique().HasDatabaseName("IX_ExternalIssueRefs_CardId");
            entity.HasIndex(r => new { r.TrackerKind, r.ExternalId })
                .IsUnique()
                .HasDatabaseName("IX_ExternalIssueRefs_TrackerKind_ExternalId");

            entity.HasOne(r => r.Card)
                .WithOne(c => c.ExternalIssueRef)
                .HasForeignKey<ExternalIssueRef>(r => r.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CardComment>(entity =>
        {
            entity.ToTable("CardComments");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.CardId).IsRequired();
            entity.Property(c => c.Body).IsRequired();
            entity.Property(c => c.Author).HasMaxLength(200);
            entity.Property(c => c.Origin).IsRequired();
            entity.Property(c => c.ExternalCommentId).HasMaxLength(200);
            entity.Property(c => c.ExternalUrl).HasMaxLength(1000);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.Property(c => c.SyncedAt);

            entity.HasIndex(c => new { c.CardId, c.CreatedAt })
                .HasDatabaseName("IX_CardComments_CardId_CreatedAt");
            entity.HasIndex(c => c.ExternalCommentId)
                .IsUnique()
                .HasFilter("\"ExternalCommentId\" IS NOT NULL")
                .HasDatabaseName("IX_CardComments_ExternalCommentId");

            entity.HasOne(c => c.Card)
                .WithMany(card => card.Comments)
                .HasForeignKey(c => c.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // CARD-0100. CardRelationshipSchemaTests pins the unique pair, the self check and both cascades.
        modelBuilder.Entity<CardRelationship>(entity =>
        {
            entity.ToTable("CardRelationships", table =>
                table.HasCheckConstraint("CK_CardRelationships_NotSelf", "\"CardId\" <> \"RelatedCardId\""));
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CardId).IsRequired();
            entity.Property(r => r.RelatedCardId).IsRequired();
            entity.Property(r => r.Kind).IsRequired();
            entity.Property(r => r.Reason).HasColumnType("text");
            entity.Property(r => r.CreatedBy).HasMaxLength(200);
            entity.Property(r => r.CreatedAt).IsRequired();

            entity.HasIndex(r => new { r.CardId, r.RelatedCardId, r.Kind })
                .IsUnique()
                .HasDatabaseName("IX_CardRelationships_CardId_RelatedCardId_Kind");
            entity.HasIndex(r => r.RelatedCardId)
                .HasDatabaseName("IX_CardRelationships_RelatedCardId");

            entity.HasOne(r => r.Card)
                .WithMany(card => card.BlockedBy)
                .HasForeignKey(r => r.CardId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(r => r.RelatedCard)
                .WithMany(card => card.Blocks)
                .HasForeignKey(r => r.RelatedCardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RetrySchedule>(entity =>
        {
            entity.ToTable("RetrySchedules");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CardId).IsRequired();
            entity.Property(r => r.AttemptCount).IsRequired();
            entity.Property(r => r.MaxAttempts).IsRequired();
            entity.Property(r => r.LastError).HasMaxLength(4000);

            entity.HasIndex(r => r.CardId).IsUnique().HasDatabaseName("IX_RetrySchedules_CardId");
            entity.HasIndex(r => r.NextRetryAt).HasDatabaseName("IX_RetrySchedules_NextRetryAt");

            entity.HasOne(r => r.Card)
                .WithOne(c => c.RetrySchedule)
                .HasForeignKey<RetrySchedule>(r => r.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TokenUsage>(entity =>
        {
            entity.ToTable("TokenUsages");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.RunAttemptId).IsRequired();
            entity.Property(t => t.TokensIn).IsRequired();
            entity.Property(t => t.TokensOut).IsRequired();
            entity.Property(t => t.CostUsd).IsRequired().HasPrecision(18, 6);
            entity.Property(t => t.ModelName).IsRequired().HasMaxLength(200);
            entity.Property(t => t.CreatedAt).IsRequired();

            entity.HasIndex(t => t.RunAttemptId).IsUnique().HasDatabaseName("IX_TokenUsages_RunAttemptId");

            entity.HasOne(t => t.RunAttempt)
                .WithOne(a => a.TokenUsage)
                .HasForeignKey<TokenUsage>(t => t.RunAttemptId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ArtifactSectionReview>(entity =>
        {
            entity.ToTable("ArtifactSectionReviews");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.StageExecutionId).IsRequired();
            entity.Property(r => r.SectionPath).IsRequired().HasMaxLength(1000);
            entity.Property(r => r.ContentHash).IsRequired().HasMaxLength(64);
            entity.Property(r => r.ReviewedAt).IsRequired();

            entity.HasIndex(r => r.StageExecutionId)
                .HasDatabaseName("IX_ArtifactSectionReviews_StageExecutionId");
            entity.HasIndex(r => new { r.StageExecutionId, r.SectionPath })
                .IsUnique()
                .HasDatabaseName("IX_ArtifactSectionReviews_StageExecutionId_SectionPath");

            entity.HasOne(r => r.StageExecution)
                .WithMany()
                .HasForeignKey(r => r.StageExecutionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentTaskLandRequest>(entity =>
        {
            entity.ToTable("AgentTaskLandRequests", table =>
            {
                table.HasCheckConstraint(
                    "CK_AgentTaskLandRequests_V2Approval",
                    "\"SchemaVersion\" <> 2 OR (\"ExpectedSourceSha\" IS NOT NULL AND (length(\"ExpectedSourceSha\") = 40 OR length(\"ExpectedSourceSha\") = 64) AND \"ExpectedSourceSha\" ~ '^[0-9a-f]+$')");
                table.HasCheckConstraint(
                    "CK_AgentTaskLandRequests_OidShape",
                    "(\"ExpectedSourceSha\" IS NULL OR ((length(\"ExpectedSourceSha\") = 40 OR length(\"ExpectedSourceSha\") = 64) AND \"ExpectedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"ResolvedSourceSha\" IS NULL OR ((length(\"ResolvedSourceSha\") = 40 OR length(\"ResolvedSourceSha\") = 64) AND \"ResolvedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"LocalBeforeSha\" IS NULL OR ((length(\"LocalBeforeSha\") = 40 OR length(\"LocalBeforeSha\") = 64) AND \"LocalBeforeSha\" ~ '^[0-9a-f]+$')) AND (\"RemoteSourceSha\" IS NULL OR ((length(\"RemoteSourceSha\") = 40 OR length(\"RemoteSourceSha\") = 64) AND \"RemoteSourceSha\" ~ '^[0-9a-f]+$')) AND (\"CandidateSourceSha\" IS NULL OR ((length(\"CandidateSourceSha\") = 40 OR length(\"CandidateSourceSha\") = 64) AND \"CandidateSourceSha\" ~ '^[0-9a-f]+$'))");
            });
            entity.HasKey(r => r.Id);
            entity.Property(r => r.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(r => r.LastWriterOperation).HasMaxLength(80);
            entity.Property(r => r.VerifyFilter).HasMaxLength(400);
            entity.Property(r => r.HoldReasonCode).HasMaxLength(100);
            entity.Property(r => r.HoldDetail).HasMaxLength(2000);
            entity.Property(r => r.HoldNotificationOwnerKey).HasMaxLength(200);
            entity.Property(r => r.SchemaVersion).IsRequired().HasDefaultValue(1);
            entity.Property(r => r.ExpectedSourceSha).HasMaxLength(64);
            entity.Property(r => r.RecoverySourceFullRef).HasMaxLength(400);
            entity.Property(r => r.RecoverySourceFingerprint).HasMaxLength(64);
            entity.Property(r => r.RecoveryStartBaseSha).HasMaxLength(64);
            entity.Property(r => r.RecoveryLocalBeforeSha).HasMaxLength(64);
            entity.Property(r => r.RecoveryOwnerRemoteBeforeSha).HasMaxLength(64);
            entity.Property(r => r.RecoveryOwnerRemoteAfterSha).HasMaxLength(64);
            entity.Property(r => r.RecoveryRelationship).HasMaxLength(40);
            entity.Property(r => r.ResolvedSourceSha).HasMaxLength(64);
            entity.Property(r => r.LocalBeforeSha).HasMaxLength(64);
            entity.Property(r => r.RemoteSourceSha).HasMaxLength(64);
            entity.Property(r => r.CandidateSourceSha).HasMaxLength(64);
            entity.Property(r => r.RemoteSourceFingerprint).HasMaxLength(64);
            entity.Property(r => r.SourceFullRefSnapshot).HasMaxLength(400);
            entity.Property(r => r.RepositoryPathSnapshot).HasMaxLength(1000);
            entity.Property(r => r.WorktreePathSnapshot).HasMaxLength(1000);
            entity.Property(r => r.TargetFullRefSnapshot).HasMaxLength(400);
            entity.Property(r => r.RemoteSourceRef).HasMaxLength(400);
            entity.Property(r => r.SourceObservationRef).HasMaxLength(400);
            entity.Property(r => r.SourceCommonDirectory).HasMaxLength(1000);
            entity.Property(r => r.SourceWorktreePath).HasMaxLength(1000);
            entity.Property(r => r.SourceGitDirectory).HasMaxLength(1000);
            entity.Property(r => r.SourceRefusalReason).HasMaxLength(200);
            entity.Property(r => r.SourceAdvanceChildOperation).HasMaxLength(200);
            entity.Property(r => r.TerminalFailureCode).HasMaxLength(100);
            entity.Property(r => r.FailureExceptionType).HasMaxLength(200);
            entity.Property(r => r.SourceDiagnosticCommand).HasMaxLength(160);
            entity.Property(r => r.SourceDiagnosticCode).HasMaxLength(100);
            entity.Property(r => r.SourceDiagnosticExceptionType).HasMaxLength(200);
            entity.HasIndex(r => r.TaskId).IsUnique().HasFilter("\"IsPending\" = TRUE");
            entity.HasIndex(r => new { r.IsPending, r.LastProgressAt });
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(r => r.TaskId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<WorktreeCleanupAttempt>(entity =>
        {
            entity.ToTable("WorktreeCleanupAttempts", table =>
                table.HasCheckConstraint("CK_WorktreeCleanupAttempts_CaptureBytes",
                    "\"CaptureJson\" IS NULL OR octet_length(\"CaptureJson\") <= 32768"));
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => a.RequestId).IsUnique();
            entity.HasIndex(a => new { a.OperationId, a.CreatedAt });
            entity.Property(a => a.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(a => a.RepositoryPath).HasMaxLength(1000);
            entity.Property(a => a.WorktreePath).HasMaxLength(1000);
            entity.Property(a => a.CommonDirectory).HasMaxLength(1000);
            entity.Property(a => a.GitDirectory).HasMaxLength(1000);
            entity.Property(a => a.SourceFullRef).HasMaxLength(400);
            entity.Property(a => a.TargetFullRef).HasMaxLength(400);
            entity.Property(a => a.SourceSha).HasMaxLength(64);
            entity.Property(a => a.TargetSha).HasMaxLength(64);
            entity.Property(a => a.FirstGitFailureJson).HasMaxLength(2048);
            entity.Property(a => a.LastGitOutcomeJson).HasMaxLength(2048);
            entity.Property(a => a.Summary).HasMaxLength(600);
            entity.Property(a => a.RetryReason).HasMaxLength(100);
            entity.Property(a => a.Residue).HasMaxLength(400);
            entity.HasOne<AgentTaskLandRequest>().WithMany().HasForeignKey(a => a.RequestId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(a => a.OperationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(a => a.TaskId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskEvent>().WithMany().HasForeignKey(a => a.TerminalEventId).OnDelete(DeleteBehavior.Restrict);
        });
        // A busy AgentTask row must not block either a retry record or an admission alert.
        // These records are fenced by the task's observed revision without a task foreign key.
        modelBuilder.Entity<AgentTaskAdmissionRetry>().HasKey(row => new { row.TaskId, row.Revision });
        modelBuilder.Entity<AgentTaskAdmissionAlert>(entity =>
        {
            entity.HasKey(row => new { row.TaskId, row.Kind });
            entity.Property(row => row.Kind).HasMaxLength(40);
        });

        modelBuilder.Entity<AgentTaskLandNotification>(entity =>
        {
            entity.ToTable("AgentTaskLandNotifications");
            entity.HasKey(n => n.Id);
            entity.Property(n => n.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(n => n.ContentDigest).HasMaxLength(128);
            entity.Property(n => n.CompletionSnapshotJson).HasColumnType("text");
            entity.Property(n => n.CompletionDeliveryJson).HasColumnType("text");
            entity.Property(n => n.RequestId).IsRequired(false);
            entity.HasIndex(n => n.SourceEventId).IsUnique();
            entity.HasIndex(n => n.TaskId);
            entity.HasIndex(n => new { n.State, n.NextAttemptAt, n.Id });
            entity.HasOne<AgentTaskLandRequest>().WithMany().HasForeignKey(n => n.RequestId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskEvent>().WithMany().HasForeignKey(n => n.SourceEventId).OnDelete(DeleteBehavior.Restrict);
            // Destination is a snapshot, deliberately not a cascading session FK.
        });
        modelBuilder.Entity<AgentTaskDispatchWarningIntent>(entity =>
        {
            entity.ToTable("AgentTaskDispatchWarningIntents");
            entity.HasKey(i => i.Id);
            entity.Property(i => i.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(i => i.WarningKey).IsRequired().HasMaxLength(100);
            entity.Property(i => i.Detail).IsRequired().HasColumnType("text");
            entity.Property(i => i.Body).IsRequired().HasColumnType("text");
            entity.Property(i => i.ContentDigest).IsRequired().HasMaxLength(128);
            entity.Property(i => i.LastErrorCode).HasMaxLength(200);
            entity.HasIndex(i => new { i.DispatchEventId, i.WarningKey }).IsUnique();
            entity.HasIndex(i => i.NotificationId).IsUnique();
            entity.HasIndex(i => new { i.MaterializedAt, i.NextAttemptAt, i.Id });
            entity.HasOne<AgentTaskEvent>().WithMany().HasForeignKey(i => i.DispatchEventId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(i => i.TaskId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SessionQueuedMessage>().HasIndex(m => m.SourceLandNotificationId)
            .IsUnique().HasFilter("\"SourceLandNotificationId\" IS NOT NULL");
        modelBuilder.Entity<AgentTaskEvent>().HasIndex(e => e.LandRequestId)
            .IsUnique().HasFilter("\"IsLandTerminal\" = TRUE");

        modelBuilder.Entity<AgentTaskLanding>(entity =>
        {
            entity.Property(l => l.SourceDesktopWorkspaceKind).IsRequired().HasDefaultValue(DesktopWorkspaceKind.Checkout);
            entity.Property(l => l.SourceTaskRefWorkspaceBindingId);
            entity.Property(l => l.GitDirectory).IsRequired(false);
            entity.ToTable("AgentTaskLandings", table =>
            {
                table.HasCheckConstraint(
                    "CK_AgentTaskLandings_V2Approval",
                    "\"SchemaVersion\" <> 2 OR (\"ApprovalLandRequestId\" IS NOT NULL AND \"ReviewedSourceSha\" IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_AgentTaskLandings_OidShape",
                    "(\"OriginalSourceSha\" = '' OR ((length(\"OriginalSourceSha\") = 40 OR length(\"OriginalSourceSha\") = 64) AND \"OriginalSourceSha\" ~ '^[0-9a-f]+$')) AND (\"ReviewedSourceSha\" IS NULL OR ((length(\"ReviewedSourceSha\") = 40 OR length(\"ReviewedSourceSha\") = 64) AND \"ReviewedSourceSha\" ~ '^[0-9a-f]+$')) AND (\"PreparationInputSha\" IS NULL OR ((length(\"PreparationInputSha\") = 40 OR length(\"PreparationInputSha\") = 64) AND \"PreparationInputSha\" ~ '^[0-9a-f]+$')) AND (\"SourceRemoteSha\" IS NULL OR ((length(\"SourceRemoteSha\") = 40 OR length(\"SourceRemoteSha\") = 64) AND \"SourceRemoteSha\" ~ '^[0-9a-f]+$'))");
                table.HasCheckConstraint(
                    "CK_AgentTaskLandings_V2ApprovalEquality",
                    "\"SchemaVersion\" <> 2 OR \"ReviewedSourceSha\" = \"OriginalSourceSha\"");
            });
            entity.HasKey(l => l.Id);
            entity.Property(l => l.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(l => l.TaskId).IsUnique().HasFilter("\"Active\" = TRUE");
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(l => l.TaskId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.Property(l => l.LastReason).HasMaxLength(400);
            entity.Property(l => l.VerificationFilter).HasMaxLength(400);
            entity.Property(l => l.ReviewedSourceSha).HasMaxLength(64);
            entity.Property(l => l.RecoverySourceFullRef).HasMaxLength(400);
            entity.Property(l => l.RecoveryStartBaseSha).HasMaxLength(64);
            entity.Property(l => l.RecoveryLocalBeforeSha).HasMaxLength(64);
            entity.Property(l => l.RecoveryOwnerRemoteBeforeSha).HasMaxLength(64);
            entity.Property(l => l.RecoveryOwnerRemoteAfterSha).HasMaxLength(64);
            entity.Property(l => l.RecoveryRelationship).HasMaxLength(40);
            entity.Property(l => l.PreparationInputSha).HasMaxLength(64);
            entity.Property(l => l.SourceRemoteSha).HasMaxLength(64);
            entity.Property(l => l.SourceRemoteFingerprint).HasMaxLength(64);
            entity.Property(l => l.SourceRemoteRef).HasMaxLength(400);
            entity.Property(l => l.SourceLocalSha).HasMaxLength(64);
            entity.Property(l => l.LocalTargetBeforeSha).HasMaxLength(64);
            entity.Property(l => l.LandWorktreePath).HasMaxLength(1024);
            entity.Property(l => l.CanonicalAdvanceReason).HasMaxLength(400);
            entity.Property(l => l.BranchDeletionReason).HasMaxLength(80);
            entity.Property(l => l.BranchDeletionDetail).HasMaxLength(400);
            entity.Property(l => l.VerificationFailureStep).HasMaxLength(40);
            entity.Property(l => l.VerificationFailureOutput).HasColumnType("text");
            entity.Property(l => l.VerificationFailingProjects).HasMaxLength(2000);
            entity.HasIndex(l => new { l.TargetBeforeSha, l.UpdatedAt })
                .HasDatabaseName("IX_AgentTaskLandings_TargetBuildFailure")
                .HasFilter("\"VerificationFailureStep\" = 'build'");
        });

        modelBuilder.Entity<VerificationExecution>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.TaskId, e.SessionId, e.AcceptedStartedAt }).IsUnique();
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(e => e.TaskId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(e => e.SourceLandingOperationId).OnDelete(DeleteBehavior.Restrict);
            foreach (var name in new[] { nameof(VerificationExecution.TaskId), nameof(VerificationExecution.SourceLandingOperationId),
                nameof(VerificationExecution.SessionId), nameof(VerificationExecution.AcceptedStartedAt),
                nameof(VerificationExecution.BindingJson), nameof(VerificationExecution.CreatedAt) })
                entity.Property(name).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });

        modelBuilder.Entity<TaskRefWorkspaceBinding>(entity =>
        {
            entity.HasKey(b => b.Id);
            entity.HasIndex(b => b.TaskId).IsUnique();
            entity.HasIndex(b => new { b.RepositoryPath, b.FullRef }).IsUnique();
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(b => b.TaskId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(b => b.RepositoryPath).IsRequired().HasMaxLength(1000);
            entity.Property(b => b.CommonDirectory).IsRequired().HasMaxLength(1000);
            entity.Property(b => b.IdentityPath).IsRequired().HasMaxLength(1000);
            entity.Property(b => b.Branch).IsRequired().HasMaxLength(300);
            entity.Property(b => b.FullRef).IsRequired().HasMaxLength(400);
            entity.Property(b => b.SelectedBaseSha).IsRequired().HasMaxLength(64);
            entity.Property(b => b.SelectedBaseRef).IsRequired().HasMaxLength(400);
            entity.Property(b => b.Revision).IsConcurrencyToken();
            foreach (var property in new[] { nameof(TaskRefWorkspaceBinding.TaskId), nameof(TaskRefWorkspaceBinding.RepositoryPath),
                         nameof(TaskRefWorkspaceBinding.CommonDirectory), nameof(TaskRefWorkspaceBinding.IdentityPath),
                         nameof(TaskRefWorkspaceBinding.Branch), nameof(TaskRefWorkspaceBinding.FullRef),
                         nameof(TaskRefWorkspaceBinding.SelectedBaseSha), nameof(TaskRefWorkspaceBinding.SelectedBaseRef),
                         nameof(TaskRefWorkspaceBinding.SelectedBaseSource), nameof(TaskRefWorkspaceBinding.SelectedBaseTaskId) })
                entity.Property(property).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });

        modelBuilder.Entity<AgentTaskLandRequest>().Property(r => r.SourceDesktopWorkspaceKindSnapshot)
            .IsRequired().HasDefaultValue(DesktopWorkspaceKind.Checkout);

        modelBuilder.Entity<AgentTask>(entity =>
        {
            entity.Property(t => t.DesktopWorkspaceKind).IsRequired().HasDefaultValue(DesktopWorkspaceKind.Checkout);
            entity.Property(t => t.TaskRefWorkspaceBindingId);
            entity.ToTable("AgentTasks");
            entity.Property(t => t.OwnerLogin).HasMaxLength(100);
            entity.HasIndex(t => t.OwnerLogin);
            entity.HasIndex(t => new { t.ReviewerRunId, t.ReviewerNodeId, t.ReviewerAttempt })
                .HasDatabaseName("IX_AgentTasks_ReviewerAttempt").IsUnique()
                .HasFilter("\"ReviewerRunId\" IS NOT NULL");
            entity.HasOne<ReviewRun>().WithMany().HasForeignKey(t => t.ReviewerRunId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(t => t.CardWorkflowStageId).HasDatabaseName("IX_AgentTasks_CardWorkflowStageId");
            entity.HasOne(t => t.CardWorkflowStage).WithMany()
                .HasForeignKey(t => t.CardWorkflowStageId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<ChannelOutboundDelivery>().WithMany()
                .HasForeignKey(t => t.OutboundDeliveryId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(t => t.OutboundDeliveryId).IsUnique()
                .HasFilter("\"OutboundDeliveryId\" IS NOT NULL");
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(t => t.SourceLandingOperationId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(t => t.SourceLandingOperationId).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
            entity.Property(t => t.SourceLandingSha).Metadata.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
            entity.HasKey(t => t.Id);
            entity.Property(t => t.RootTaskId).IsRequired();
            entity.Property(t => t.ResolvedCeilingSource).HasMaxLength(80);
            entity.Property(t => t.RequestedCeilingReason).HasMaxLength(1000);
            entity.Property(t => t.Depth).IsRequired();
            entity.Property(t => t.Title).IsRequired().HasMaxLength(300);
            // Internal specialist goals include a wrapper around an independently capped raw
            // report. Public create validation remains 20,000; storage must fit the wrapper too.
            entity.Property(t => t.Goal).IsRequired().HasColumnType("text");
            entity.Property(t => t.Kind).IsRequired();
            entity.Property(t => t.Role).IsRequired();
            entity.Property(t => t.ProjectId).IsRequired(false);
            entity.Property(t => t.LaunchEnvOverrideJson)
                .IsRequired()
                .HasColumnType("jsonb")
                .HasDefaultValue("{}");
            entity.Property(t => t.InheritedLaunchEnvJson)
                .IsRequired()
                .HasColumnType("jsonb")
                .HasDefaultValue("{}");
            // CARD-0084 S2. ClaudeCode on every pre-existing row, which is what they actually ran —
            // the default is a backfill, not a guess.
            entity.Property(t => t.AgentKind).IsRequired().HasDefaultValue(AgentKind.ClaudeCode);
            entity.Property(t => t.ModelLevel).IsRequired();
            entity.Property(t => t.Workspace).IsRequired().HasDefaultValue(WorkspaceMode.Shared);
            entity.Property(t => t.WorkspaceSource).HasConversion<string>().HasColumnType("text").IsRequired(false);
            entity.Property(t => t.WorkingDirectory).IsRequired().HasMaxLength(1000);
            entity.Property(t => t.RepoPath).HasMaxLength(1000);
            entity.Property(t => t.WorktreePath).HasMaxLength(1000);
            entity.Property(t => t.WorktreeBranch).HasMaxLength(300);
            // CARD-0604 D-15: routing only. WorktreePath stays the canonical desktop worktree, so
            // landing, retirement and residue accounting never see a POSIX path.
            entity.Property(t => t.RunnerId).HasMaxLength(64);
            entity.Property(t => t.RequiredPlatform).IsRequired().HasDefaultValue(RequiredPlatform.Any);
            entity.Property(t => t.RequirementSource).IsRequired().HasDefaultValue(RequirementSource.Default);
            entity.Property(t => t.ObservedPlatform).HasMaxLength(16);
            entity.Property(t => t.PlacementReason).HasMaxLength(400);
            entity.Property(t => t.RunnerSelectionSource);
            entity.Property(t => t.RemoteWorktreePath).HasMaxLength(1000);
            entity.Property(t => t.RemoteWorktreeResidue).HasMaxLength(1000);
            // CARD-0633 D-7: remote-prep backoff state, written only by RemoteWorkspacePreparer.
            entity.Property(t => t.RemotePrepFailures).IsRequired().HasDefaultValue(0);
            entity.HasIndex(t => t.RunnerId).HasDatabaseName("IX_AgentTasks_RunnerId");
            entity.Property(t => t.MergeTargetRef).HasMaxLength(300);
            entity.Property(t => t.AgentName).HasMaxLength(200);
            entity.Property(t => t.Scope).HasMaxLength(1000);
            entity.Property(t => t.ObservedScope).HasMaxLength(1000);
            entity.Property(t => t.Status).IsRequired();
            entity.Property(t => t.ReplyTo).IsRequired();
            entity.Property(t => t.FailureReason).HasMaxLength(4000);
            // CARD-0256. Null on every pre-existing and otherwise-unclassified failure; the
            // repeat-dispatch guard keys on this rather than parsing FailureReason.
            entity.Property(t => t.FailureCode).IsRequired(false);
            entity.Property(t => t.LastPolledResultHash).HasColumnType("text");
            entity.Property(t => t.CompletionNoteDigest).HasColumnType("text");
            entity.Property(t => t.CompletionNoteQueuedAt).IsRequired(false);
            entity.HasIndex(t => t.Id).HasDatabaseName("IX_AgentTasks_MissingCompletionNote")
                .HasFilter("\"CompletionNoteQueuedAt\" IS NULL AND \"SourceLandingOperationId\" IS NOT NULL "
                    + "AND \"ParentSessionId\" IS NOT NULL AND \"ReplyTo\" = 1 AND \"Result\" IS NOT NULL "
                    + "AND \"Status\" IN (4, 5, 6)");
            entity.Property(t => t.DistilledResult).HasColumnType("text");
            entity.Property(t => t.ResultFilePath).HasMaxLength(1000);
            entity.Property(t => t.DeliverablePath).HasMaxLength(1000);
            entity.Property(t => t.DeliverableRef).HasMaxLength(300);
            // CARD-0337. Pre-existing rows have no bundle; FileCount 0 is "not produced".
            entity.Property(t => t.DeliverableBundleDir).HasMaxLength(1000);
            entity.Property(t => t.DeliverablePdfPath).HasMaxLength(1000);
            entity.Property(t => t.DeliverableFileCount).IsRequired().HasDefaultValue(0);
            entity.Property(t => t.DeliverableRenderError).HasMaxLength(300);
            entity.Property(t => t.DeliverableDeliveredAt).IsRequired(false);
            entity.Property(t => t.TokenHash).HasMaxLength(128);
            entity.Property(t => t.CacheReadTokens).IsRequired();
            entity.Property(t => t.CacheCreationTokens).IsRequired();
            entity.Property(t => t.CostUsd).HasPrecision(18, 6);
            // 0 on every pre-existing row: priced before CARD-0023, and labelled as such.
            entity.Property(t => t.CostPricingVersion).IsRequired().HasDefaultValue(0);
            entity.Property(t => t.CreatedAt).IsRequired();
            entity.Property(t => t.ConcurrencyToken).IsRequired();
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(t => t.ActiveLandingId)
                .OnDelete(DeleteBehavior.Restrict);
            // CARD-0047. Pre-existing rows get the shipped default expectation and no schedule:
            // a task dispatched before this migration is never retro-armed.
            entity.Property(t => t.ExpectedDurationMinutes).IsRequired().HasDefaultValue(10);
            entity.Property(t => t.CheckCount).IsRequired().HasDefaultValue(0);
            // CARD-0331. Pre-existing rows start with a null request (D5: no backfill of stranded
            // LandRequested events). LandAttempt is informational after an outcome.
            entity.Property(t => t.LandRequestedAt).IsRequired(false);
            entity.Property(t => t.LandVerifyFilter).HasMaxLength(400);
            entity.Property(t => t.LandStartedAt).IsRequired(false);
            entity.Property(t => t.LandAttempt).IsRequired().HasDefaultValue(0);
            // CARD-0159. Pre-existing rows are Legacy (0); new settlements always write a
            // non-Legacy class. WorktreeBaseSha is the no-target git-facts base.
            entity.Property(t => t.ReportEvidence).IsRequired().HasDefaultValue(AgentTaskReportEvidence.Legacy);
            entity.Property(t => t.WorktreeBaseSha).HasMaxLength(64);
            // CARD-0508. Null/Unset on every pre-existing row: no backfill of a historical decision.
            entity.Property(t => t.WorktreeBaseRequestedRef).HasMaxLength(300);
            entity.Property(t => t.WorktreeBaseRef).HasMaxLength(300);
            entity.Property(t => t.WorktreeBaseSource).IsRequired().HasDefaultValue(WorktreeBaseSource.Unset);
            entity.Property(t => t.WorktreeBaseTaskId).IsRequired(false);
            entity.Property(t => t.RequestedWorktreeBaseMode)
                .HasDefaultValue(RequestedWorktreeBaseMode.Auto).IsRequired();
            entity.Property(t => t.RequestedWorktreeBaseTaskId).IsRequired(false);
            entity.Property(t => t.WorktreeBaseBranch).HasMaxLength(300);
            entity.Property(t => t.WorktreeBasePreviewJson).HasColumnType("text");
            // CARD-0499. Null on every pre-existing row: no backfill of baselines or source identity.
            entity.Property(t => t.RepairSourceTaskId).IsRequired(false);
            // CARD-2526. Null on every pre-existing row (no backfill): the self/follow-up/card rule applies.
            entity.Property(t => t.ReviewSubjectTaskId).IsRequired(false);
            entity.Property(t => t.ProgressBaselineJson).HasColumnType("text");
            entity.Property(t => t.CompletionProgressEvidenceJson).HasColumnType("text");
            // CARD-0248. Null on every existing row (legacy nudge, no boundary recorded).
            entity.Property(t => t.ReportNudgedSequence).IsRequired(false);
            entity.Property(t => t.ReportNudgeMessageId).IsRequired(false);
            // CARD-0348. Null on every existing row: no backfill (overlay vs Blocked-reply
            // cannot be told apart from Replied events, and pre-deploy replies are past the
            // 0.4–4 s window in which the stale re-settle fires).
            entity.Property(t => t.RepliedAt).IsRequired(false);
            entity.Property(t => t.RepliedAtSequence).IsRequired(false);
            // CARD-0299 S2. Zero on every pre-existing row.
            entity.Property(t => t.BootWedgeRelaunchCount).IsRequired().HasDefaultValue(0);
            // CARD-0090. Null on every pre-existing row: kind/level was not chosen by a chain.
            entity.Property(t => t.Complexity).IsRequired(false);
            // CARD-0322. Null on every pre-existing and not-walked row. No FK: the pin may be
            // cleared or replaced; governance is re-resolved by (CardId, Role).
            entity.Property(t => t.RoutingPinId).IsRequired(false);
            // CARD-0322 D4/D8. Null when the caller left kind/level open; re-walks filter by these.
            entity.Property(t => t.ExplicitAgentKind).IsRequired(false);
            entity.Property(t => t.ExplicitModelLevel).IsRequired(false);
            // Null keeps the tier ladder. Not SpecialistModelAlias: that column is an internal snapshot.
            entity.Property(t => t.RequestedModelAlias).HasMaxLength(80).IsRequired(false);
            // CARD-2941. The pool sweep and warm-pool reuse (CARD-2012) read the tasks of an agent.
            entity.HasIndex(t => t.AgentId).HasFilter(HotProbeIndexes.TaskAgentFilter)
                .HasDatabaseName(HotProbeIndexes.TaskAgentName);
            entity.HasIndex(t => t.ParentSessionId).HasFilter(HotProbeIndexes.TaskParentFilter)
                .HasDatabaseName(HotProbeIndexes.TaskParentName);
            // CARD-0272. Null on every pre-existing row: S2 fills these at create.
            entity.Property(t => t.Stage).IsRequired(false);
            entity.Property(t => t.FollowUpOfTaskId).IsRequired(false);
            // CARD-0294 S1. Null / false on every pre-existing row: no standing authority.
            entity.Property(t => t.StandingAuthority).HasMaxLength(2000);
            entity.Property(t => t.AutoContinueOnWait).IsRequired().HasDefaultValue(false);
            entity.Property(t => t.AutoContinuedAt).IsRequired(false);
            // CARD-0407. Null on every pre-existing row: no grant and no audit baseline.
            // text, not jsonb: Postgres jsonb reorders keys and would break the stored hash.
            entity.Property(t => t.InternalDecisionPolicyJson).HasColumnType("text");
            entity.Property(t => t.InternalDecisionPolicyHash).HasMaxLength(64);
            entity.Property(t => t.InternalDecisionAuditBaselineJson).HasColumnType("text");
            // CARD-0527. Null on every pre-existing row: inherit project then global.
            entity.Property(t => t.CommitOnSettle).HasConversion<string>().IsRequired(false);
            entity.Property(t => t.CommitBaselineSha).HasMaxLength(64);
            // CARD-0544. Null profile/round on every pre-existing row; never backfilled.
            entity.Property(t => t.VerificationAdmissionJson).HasColumnType("text");
            entity.Property(t => t.RequiresFinalVerificationReview).IsRequired().HasDefaultValue(false);
            // CARD-0146 S2. Null on every pre-existing row: enrichment at settlement, never a gate.
            entity.Property(t => t.NextStage).IsRequired(false);
            entity.Property(t => t.NextHandoff).HasMaxLength(400);

            entity.HasIndex(t => new { t.RootTaskId, t.CreatedAt }).HasDatabaseName("IX_AgentTasks_RootTaskId_CreatedAt");
            entity.HasIndex(t => t.Status).HasDatabaseName("IX_AgentTasks_Status");
            // CARD-1329. KeepSixShortfall groups every non-specialist task in the project
            // (open count plus MAX created and completed). IX_AgentTasks_Status does not
            // lead with ProjectId, so that aggregate scanned AgentTasks. The ProjectId
            // foreign-key index stays explicit: a composite that leads with ProjectId
            // would otherwise replace it, and this change is additive.
            entity.HasIndex(t => t.ProjectId);
            entity.HasIndex(t => new { t.ProjectId, t.Status })
                .HasDatabaseName("IX_AgentTasks_ProjectId_Status");
            entity.HasIndex(t => t.ParentTaskId).HasDatabaseName("IX_AgentTasks_ParentTaskId");
            entity.HasIndex(t => t.AgentSessionId).HasDatabaseName("IX_AgentTasks_AgentSessionId");
            entity.HasIndex(t => t.TokenHash).HasDatabaseName("IX_AgentTasks_TokenHash");
            // CARD-0040: the sweep loads "every card with a bound task" every 60s.
            entity.HasIndex(t => t.CardId).HasDatabaseName("IX_AgentTasks_CardId");
            // CARD-0304: latest Plan per card and later/open Code suppression for pipeline readiness.
            entity.HasIndex(t => new { t.CardId, t.Role, t.CreatedAt })
                .HasDatabaseName("IX_AgentTasks_CardId_Role_CreatedAt");
            // CARD-0331: the land sweep touches only pending rows.
            entity.HasIndex(t => t.LandRequestedAt)
                .HasFilter("\"LandRequestedAt\" IS NOT NULL")
                .HasDatabaseName("IX_AgentTasks_LandRequestedAt");
            // CARD-2906. The released-seat scan and the unreleased-slot probe.
            entity.HasIndex(t => new { t.ReleasedSeatAnswerAcceptedAt, t.Id })
                .HasDatabaseName(HotProbeIndexes.ReleasedSeatName)
                .HasFilter(HotProbeIndexes.ReleasedSeatFilter);
            entity.HasIndex(t => new { t.CompletedAt, t.Id })
                .HasDatabaseName(HotProbeIndexes.UnreleasedSlotName)
                .HasFilter(HotProbeIndexes.UnreleasedSlotFilter);

            // Self-reference: deleting a parent must NOT cascade a whole subtree away — the tree is
            // the audit trail. Restrict forces an explicit decision instead.
            entity.HasOne(t => t.ParentTask)
                .WithMany(t => t.Children)
                .HasForeignKey(t => t.ParentTaskId)
                .OnDelete(DeleteBehavior.Restrict);

            // A deleted project must leave delegation history intact; its old tasks simply fall
            // back to global-only scope if they are ever retried (CARD-0115 S1).
            entity.HasOne<Project>()
                .WithMany()
                .HasForeignKey(t => t.ProjectId)
                .OnDelete(DeleteBehavior.SetNull);

            // CARD-0040. SetNull, not Restrict: cards are archived rather than deleted, but a card
            // row that could ever go away must not make its tasks undeletable by DataRetentionService.
            entity.HasOne(t => t.Card)
                .WithMany()
                .HasForeignKey(t => t.CardId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AgentTaskDecisionQuestion>(entity =>
        {
            entity.ToTable("AgentTaskDecisionQuestions");
            entity.HasKey(q => q.Id);
            entity.HasIndex(q => new { q.AgentTaskId, q.Attempt, q.RequestId })
                .IsUnique().HasDatabaseName("IX_AgentTaskDecisionQuestions_AgentTaskId_Attempt_RequestId");
            entity.HasIndex(q => new { q.AgentTaskId, q.CreatedAt });
            entity.Property(q => q.CanonicalPayloadJson).IsRequired().HasColumnType("text");
            entity.Property(q => q.PayloadHash).IsRequired().HasMaxLength(64);
            entity.Property(q => q.PolicyHash).HasMaxLength(64);
            entity.Property(q => q.GrantId).HasMaxLength(64);
            entity.Property(q => q.Reason).IsRequired().HasMaxLength(64);
            entity.Property(q => q.Answer).HasMaxLength(500);
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(q => q.AgentTaskId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AgentSession>().WithMany().HasForeignKey(q => q.AgentSessionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentTaskEvent>(entity =>
        {
            entity.ToTable("AgentTaskEvents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.AgentTaskId).IsRequired();
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.Detail).IsRequired().HasMaxLength(4000);
            entity.Property(e => e.InputBody).HasColumnType("text");
            entity.Property(e => e.At).IsRequired();

            entity.HasIndex(e => new { e.AgentTaskId, e.At }).HasDatabaseName("IX_AgentTaskEvents_AgentTaskId_At");
            entity.HasIndex(e => new { e.AgentTaskId, e.At }, HotProbeIndexes.HistoricalLandName)
                .HasFilter(HotProbeIndexes.HistoricalLandFilter);

            entity.HasOne(e => e.AgentTask)
                .WithMany(t => t.Events)
                .HasForeignKey(e => e.AgentTaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StageOutcome>(entity =>
        {
            entity.ToTable("StageOutcomes");
            entity.HasKey(o => o.Id);
            entity.Property(o => o.Stage).IsRequired();
            entity.Property(o => o.Outcome).IsRequired();
            entity.Property(o => o.Source).IsRequired();
            entity.Property(o => o.CostUsd).HasPrecision(18, 6);
            entity.Property(o => o.ResolutionCostUsd).HasPrecision(18, 6);
            entity.Property(o => o.DurationSeconds).IsRequired();
            entity.Property(o => o.Detail).IsRequired().HasMaxLength(StageOutcome.DetailMaxLength);
            entity.Property(o => o.Ref).HasMaxLength(1000);
            entity.Property(o => o.ReviewedSourceSha).HasMaxLength(64);
            entity.Property(o => o.ReviewedSourceRef).HasMaxLength(400);
            entity.Property(o => o.ReviewedRepositoryPath).HasMaxLength(1000);
            entity.Property(o => o.RecordedAt).IsRequired();
            entity.HasIndex(o => o.SubjectTaskId).HasDatabaseName("IX_StageOutcomes_SubjectTaskId");

            // Provenance only — no FK. The hit rate needs months of clean runs, including after
            // DataRetentionService deletes the task the row was about.
            entity.HasIndex(o => o.RecordedAt).HasDatabaseName("IX_StageOutcomes_RecordedAt");
            entity.HasIndex(o => new { o.Stage, o.RecordedAt }).HasDatabaseName("IX_StageOutcomes_Stage_RecordedAt");
            entity.HasIndex(o => o.CardId).HasDatabaseName("IX_StageOutcomes_CardId");
            entity.HasIndex(o => o.StageTaskId).HasDatabaseName("IX_StageOutcomes_StageTaskId");
        });

        modelBuilder.Entity<SubscriptionUsageSample>(entity =>
        {
            entity.ToTable("SubscriptionUsageSamples");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Provider).IsRequired();
            entity.Property(s => s.SubscriptionKey).IsRequired().HasMaxLength(64);
            entity.Property(s => s.PlanLabel).HasMaxLength(100);
            entity.Property(s => s.ResetsAtRaw).HasMaxLength(200);
            entity.Property(s => s.ObservedAt).IsRequired();
            entity.Property(s => s.AgentSessionId).IsRequired();
            entity.Property(s => s.SourceCommand).IsRequired().HasMaxLength(100);
            entity.Property(s => s.ParseStatus).IsRequired();
            entity.Property(s => s.RawExcerpt).HasMaxLength(500);

            // Provenance only — no FK. Samples outlive the session (CARD-0143 §5.1) and
            // the quota belongs to a subscription, not a row that retention will prune.
            entity.HasIndex(s => new { s.Provider, s.SubscriptionKey, s.ObservedAt })
                .IsDescending(false, false, true)
                .HasDatabaseName("IX_SubscriptionUsageSamples_Provider_SubscriptionKey_ObservedAt");
        });

        modelBuilder.ConfigureSubscriptionQuotaObservations();

        modelBuilder.Entity<ModelAvailabilityHold>(entity =>
        {
            entity.ToTable("ModelAvailabilityHolds");
            entity.HasKey(h => h.Id);
            entity.Property(h => h.Kind).IsRequired();
            entity.Property(h => h.ModelAlias).IsRequired().HasMaxLength(64);
            entity.Property(h => h.Source).IsRequired();
            entity.Property(h => h.HitAt).IsRequired();
            entity.Property(h => h.RawText).HasMaxLength(2000);
            entity.Property(h => h.Reason).IsRequired().HasMaxLength(400);

            // Active = ClearedAt IS NULL. CARD-0309 writes Manual onto the same unique key.
            entity.HasIndex(h => new { h.Kind, h.ModelAlias })
                .IsUnique()
                .HasFilter("\"ClearedAt\" IS NULL")
                .HasDatabaseName("IX_ModelAvailabilityHolds_Kind_ModelAlias_Active");
            entity.HasIndex(h => h.ReleasePendingAt)
                .HasFilter("\"ReleasePendingAt\" IS NOT NULL AND \"ReleaseConsumedAt\" IS NULL")
                .HasDatabaseName("IX_ModelAvailabilityHolds_ReleasePending");
        });

        modelBuilder.Entity<StandingSpecialistHealth>(entity =>
        {
            entity.HasKey(h => h.AgentId);
            entity.Property(h => h.Reason).HasMaxLength(800);
            entity.Property(h => h.CandidateSummary).HasMaxLength(4000);
        });
        modelBuilder.Entity<SpecialistRequest>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => new { r.CheckedTaskId, r.CheckNumber }).IsUnique()
                .HasFilter("\"CheckedTaskId\" IS NOT NULL AND \"Purpose\" = 0");
            entity.HasIndex(r => new { r.QualificationCandidateId, r.QualificationAuthorization }).IsUnique()
                .HasFilter("\"QualificationCandidateId\" IS NOT NULL AND \"Purpose\" = 1");
            entity.Property(r => r.Title).HasMaxLength(400);
            entity.Property(r => r.Reason).HasMaxLength(800);
            entity.Property(r => r.Reading).HasMaxLength(240);
        });
        modelBuilder.Entity<SpecialistAttempt>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => new { a.RequestId, a.Ordinal }).IsUnique();
            entity.HasIndex(a => a.TaskId).IsUnique();
            entity.Property(a => a.Fingerprint).HasMaxLength(128);
            entity.Property(a => a.CapabilityFingerprint).HasMaxLength(128);
            entity.Property(a => a.Reason).HasMaxLength(800);
            entity.Property(a => a.Reading).HasMaxLength(240);
        });
        modelBuilder.Entity<StandingSpecialistRouting>(entity =>
        {
            entity.ToTable("StandingSpecialistRoutings");
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => r.AgentId).IsUnique();
            entity.Property(r => r.CandidatesJson).HasMaxLength(1000);
            entity.Property(r => r.ConcurrencyToken).IsConcurrencyToken();
        });
        modelBuilder.Entity<StandingSpecialistCandidateState>(entity =>
        {
            entity.ToTable("StandingSpecialistCandidateStates");
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => new { c.AgentId, c.AgentKind, c.ModelLevel }).IsUnique();
            entity.HasIndex(c => c.PhysicalAgentId).IsUnique()
                .HasFilter("\"PhysicalAgentId\" IS NOT NULL AND \"Enabled\" = TRUE");
            entity.Property(c => c.ModelAlias).HasMaxLength(256);
            entity.Property(c => c.Reason).HasMaxLength(400);
            entity.Property(c => c.Fingerprint).HasMaxLength(128);
            entity.Property(c => c.CapabilityFingerprint).HasMaxLength(128);
            entity.Property(c => c.QualificationEvidenceJson).HasMaxLength(16000);
            // No cascading FK: removing an agent must retain the candidate's audit history.
        });

        modelBuilder.Entity<RunnerRoutingSettings>(entity =>
        {
            entity.ToTable("RunnerRoutingSettings");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).HasMaxLength(32);
            entity.Property(s => s.GlobalRunnerId).HasMaxLength(64);
            entity.Property(s => s.LastReason).HasMaxLength(400);
            entity.Property(s => s.LastProvenance).HasMaxLength(32);
            entity.Property(s => s.Revision).IsConcurrencyToken();
            entity.HasMany(s => s.KindDefaults).WithOne(k => k.Settings).HasForeignKey(k => k.SettingsId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(s => s.Revisions).WithOne(r => r.Settings).HasForeignKey(r => r.SettingsId)
                .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RunnerKindDefault>(entity =>
        {
            entity.ToTable("RunnerKindDefaults");
            entity.HasKey(k => k.Id);
            entity.Property(k => k.SettingsId).HasMaxLength(32);
            entity.Property(k => k.RunnerId).IsRequired().HasMaxLength(64);
            entity.HasIndex(k => new { k.SettingsId, k.AgentKind }).IsUnique();
        });
        modelBuilder.Entity<RunnerRoutingRevision>(entity =>
        {
            entity.ToTable("RunnerRoutingRevisions");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.SettingsId).HasMaxLength(32);
            entity.Property(r => r.Reason).IsRequired().HasMaxLength(400);
            entity.Property(r => r.Provenance).IsRequired().HasMaxLength(32);
            entity.Property(r => r.SnapshotJson).IsRequired().HasColumnType("jsonb");
            entity.HasIndex(r => new { r.SettingsId, r.Revision }).IsUnique();
        });

        modelBuilder.Entity<DispatchConcurrencySettings>(entity =>
        {
            entity.ToTable("DispatchConcurrencySettings");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.ScopeKey).IsRequired().HasMaxLength(64);
            entity.HasIndex(s => s.ScopeKey).IsUnique();
            entity.Property(s => s.OverridesJson).IsRequired().HasColumnType("jsonb");
            entity.Property(s => s.SeedJson).HasColumnType("jsonb");
            entity.Property(s => s.LastReason).IsRequired().HasMaxLength(400);
            entity.Property(s => s.LastProvenance).IsRequired().HasMaxLength(32);
            entity.Property(s => s.Revision).IsConcurrencyToken();
            entity.HasMany(s => s.Revisions).WithOne(r => r.Settings).HasForeignKey(r => r.SettingsId)
                .OnDelete(DeleteBehavior.Cascade);
            // No project FK: deleting a project must not cascade this audit row.
        });
        modelBuilder.Entity<DispatchConcurrencyRevision>(entity =>
        {
            entity.ToTable("DispatchConcurrencyRevisions");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.SnapshotJson).IsRequired().HasColumnType("jsonb");
            entity.Property(r => r.Reason).IsRequired().HasMaxLength(400);
            entity.Property(r => r.Provenance).IsRequired().HasMaxLength(32);
            entity.HasIndex(r => new { r.SettingsId, r.Revision }).IsUnique();
        });

        modelBuilder.Entity<RoutingPin>(entity =>
        {
            entity.ToTable("RoutingPins");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Role).IsRequired();
            entity.Property(p => p.Provenance).IsRequired();
            entity.Property(p => p.Strength).IsRequired();
            entity.Property(p => p.CandidatesJson).HasMaxLength(1000);
            entity.Ignore(p => p.Candidates);
            entity.Ignore(p => p.Head);
            entity.Ignore(p => p.AgentKind);
            entity.Ignore(p => p.ModelLevel);
            entity.Property(p => p.ForbiddenAliases).HasMaxLength(400);
            entity.Property(p => p.Reason).IsRequired().HasMaxLength(400);
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.Property(p => p.UpdatedAt).IsRequired();

            // Active = ClearedAt IS NULL, and the two grains index separately: one active pin per
            // (card, role), and one active stage-wide pin per role.
            entity.HasIndex(p => new { p.CardId, p.Role })
                .IsUnique()
                .HasFilter("\"CardId\" IS NOT NULL AND \"ClearedAt\" IS NULL")
                .HasDatabaseName("IX_RoutingPins_CardId_Role_Active");
            entity.HasIndex(p => p.Role)
                .IsUnique()
                .HasFilter("\"CardId\" IS NULL AND \"ClearedAt\" IS NULL")
                .HasDatabaseName("IX_RoutingPins_Role_Stage_Active");

            // CASCADE, not SET NULL as the plan sketched: nulling CardId on a deleted card would
            // silently PROMOTE that card's pin to a fleet-wide stage rule for the role (and could
            // collide with the stage index). A deleted card's instruction dies with it.
            entity.HasOne(p => p.Card)
                .WithMany()
                .HasForeignKey(p => p.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ComplexityChain>(entity =>
        {
            entity.ToTable("ComplexityChains");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Complexity).IsRequired();
            entity.Property(c => c.Role);
            entity.Property(c => c.CandidatesJson).IsRequired().HasMaxLength(1000);
            entity.Property(c => c.Provenance).IsRequired();
            entity.Property(c => c.Reason).IsRequired().HasMaxLength(400);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.Property(c => c.UpdatedAt).IsRequired();
            entity.Property(c => c.ConcurrencyToken).IsConcurrencyToken();

            // NULLS NOT DISTINCT: Postgres treats NULL as distinct in a unique index, so
            // without this two any-role (Role IS NULL) rows of the same complexity could coexist.
            entity.HasIndex(c => new { c.Role, c.Complexity })
                .IsUnique()
                .HasFilter("\"ClearedAt\" IS NULL")
                .HasDatabaseName("IX_ComplexityChains_Role_Complexity_Active")
                .HasAnnotation("Npgsql:NullsDistinct", false);
        });

        modelBuilder.Entity<Schedule>(entity =>
        {
            entity.ToTable("Schedules");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Name).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Kind).IsRequired();
            entity.Property(s => s.Repeat).IsRequired();
            entity.Property(s => s.TimeZoneId).IsRequired().HasMaxLength(100);
            entity.Property(s => s.Enabled).IsRequired();
            entity.Property(s => s.FireCount).IsRequired();
            entity.Property(s => s.LastOutcomeDetail).HasMaxLength(2000);
            entity.Property(s => s.CreatedBy).HasMaxLength(200);
            entity.Property(s => s.CreatedAt).IsRequired();
            entity.Property(s => s.UpdatedAt).IsRequired();
            entity.Property(s => s.ConcurrencyToken).IsRequired();
            entity.Property(s => s.PromptText).HasColumnType("text");
            entity.Property(s => s.WhenTargetDown).IsRequired();
            entity.Property(s => s.Start).IsRequired();
            entity.Property(s => s.SpendAcceptedBy).HasMaxLength(200);
            entity.Property(s => s.AtLocal).HasMaxLength(5);
            // GitHub #185: event triggers and ownership. Every new column defaults so older rows behave as before.
            entity.Property(s => s.TriggerSubject).HasMaxLength(300);
            entity.Property(s => s.TriggerFilter).HasMaxLength(200);
            entity.Property(s => s.PendingEventJson).HasColumnType("text");
            entity.Property(s => s.CreatorKind).IsRequired();
            entity.Property(s => s.CreatorLogin).HasMaxLength(200);
            entity.Property(s => s.OnCreatorEnd).IsRequired();
            entity.Property(s => s.CreatorEndNote).HasMaxLength(500);
            entity.Property(s => s.CommandRequestJson).HasColumnType("text");

            entity.HasIndex(s => new { s.Enabled, s.NextFireAt })
                .HasDatabaseName("IX_Schedules_Enabled_NextFireAt");
            entity.HasIndex(s => new { s.TriggerEvent, s.TriggerSubject })
                .HasDatabaseName("IX_Schedules_TriggerEvent_TriggerSubject");
            entity.HasIndex(s => s.CreatorTaskId).HasDatabaseName("IX_Schedules_CreatorTaskId");
            entity.HasIndex(s => s.CreatorByoaKeyId).HasDatabaseName("IX_Schedules_CreatorByoaKeyId");
            entity.HasIndex(s => s.AgentId).HasDatabaseName("IX_Schedules_AgentId");
            entity.HasIndex(s => s.CardId).HasDatabaseName("IX_Schedules_CardId");

            entity.HasOne(s => s.Agent)
                .WithMany()
                .HasForeignKey(s => s.AgentId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(s => s.Card)
                .WithMany()
                .HasForeignKey(s => s.CardId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ScheduleFire>(entity =>
        {
            entity.ToTable("ScheduleFires");
            entity.HasKey(f => f.Id);
            entity.Property(f => f.ScheduleId).IsRequired();
            entity.Property(f => f.FireNumber).IsRequired();
            entity.Property(f => f.DueAt).IsRequired();
            entity.Property(f => f.ClaimedAt).IsRequired();
            entity.Property(f => f.Outcome).IsRequired();
            entity.Property(f => f.Detail).HasColumnType("text");
            entity.Property(f => f.EventJson).HasColumnType("text");
            entity.Property(f => f.Manual).IsRequired();
            // GitHub #257: the Command kind's commit, run and "seen".
            entity.Property(f => f.CommandSha).HasMaxLength(64);
            entity.Property(f => f.CommandRunJson).HasColumnType("text");
            entity.Property(f => f.SeenBy).HasMaxLength(200);

            entity.HasIndex(f => new { f.ScheduleId, f.FireNumber })
                .IsUnique()
                .HasDatabaseName("IX_ScheduleFires_ScheduleId_FireNumber");

            entity.HasOne(f => f.Schedule)
                .WithMany(s => s.Fires)
                .HasForeignKey(f => f.ScheduleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DiagnosisRecord>(entity =>
        {
            entity.ToTable("Diagnoses");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Kind).IsRequired();
            entity.Property(d => d.Outcome).IsRequired();
            entity.Property(d => d.Answer).HasColumnType("text");
            entity.Property(d => d.Applied).HasColumnType("text");
            entity.Property(d => d.Reason).HasColumnType("text");
            entity.Property(d => d.BundleStamp).HasMaxLength(80);
            entity.Property(d => d.CostUsd).HasPrecision(18, 6);
            entity.Property(d => d.WaitMs).IsRequired();
            entity.Property(d => d.Forced).IsRequired();
            entity.Property(d => d.CreatedAt).IsRequired();

            entity.HasIndex(d => new { d.CardId, d.CreatedAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_Diagnoses_CardId_CreatedAt");
            entity.HasIndex(d => d.TaskId).HasDatabaseName("IX_Diagnoses_TaskId");
            entity.HasIndex(d => d.CreatedAt).HasDatabaseName("IX_Diagnoses_CreatedAt");

            entity.HasOne<AgentTask>()
                .WithMany()
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Card>()
                .WithMany()
                .HasForeignKey(d => d.CardId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AgentTask>()
                .WithMany()
                .HasForeignKey(d => d.DiagnoseTaskId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<OutputDistillationRecord>(entity =>
        {
            entity.ToTable("OutputDistillations");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.TaskId).IsRequired();
            entity.Property(d => d.BundleStamp).HasMaxLength(80);
            entity.Property(d => d.Mode).IsRequired();
            entity.Property(d => d.RawChars).IsRequired();
            entity.Property(d => d.DistilledChars).IsRequired();
            entity.Property(d => d.WaitMs).IsRequired();
            entity.Property(d => d.CostUsd).HasPrecision(18, 6);
            entity.Property(d => d.Outcome).IsRequired();
            entity.Property(d => d.MissingAnchors).HasColumnType("text");
            entity.Property(d => d.CreatedAt).IsRequired();
            entity.Property(d => d.Feedback).IsRequired();
            entity.Property(d => d.FeedbackNote).HasColumnType("text");
            entity.Property(d => d.FeedbackBy).HasMaxLength(80);

            entity.HasIndex(d => d.TaskId).HasDatabaseName("IX_OutputDistillations_TaskId");
            entity.HasIndex(d => d.CreatedAt).HasDatabaseName("IX_OutputDistillations_CreatedAt");
            entity.HasIndex(d => new { d.Outcome, d.CreatedAt })
                .HasDatabaseName("IX_OutputDistillations_Outcome_CreatedAt");

            entity.HasOne<AgentTask>()
                .WithMany()
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AgentTask>()
                .WithMany()
                .HasForeignKey(d => d.DistillTaskId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WorktreeHealthFinding>(entity =>
        {
            entity.ToTable("WorktreeHealthFindings");
            entity.HasKey(f => f.Id);
            entity.Property(f => f.RepoPath).IsRequired().HasMaxLength(WorktreeHealthFinding.RepoPathMaxLength);
            entity.Property(f => f.Branch).IsRequired().HasMaxLength(WorktreeHealthFinding.BranchMaxLength);
            entity.Property(f => f.Path).IsRequired().HasMaxLength(WorktreeHealthFinding.PathMaxLength);
            entity.Property(f => f.Shape).IsRequired();
            entity.Property(f => f.Detail).IsRequired().HasMaxLength(WorktreeHealthFinding.DetailMaxLength);
            entity.Property(f => f.FirstSeenAt).IsRequired();
            entity.Property(f => f.LastSeenAt).IsRequired();

            entity.HasIndex(f => new { f.RepoPath, f.Branch, f.Shape })
                .IsUnique()
                .HasFilter("\"ClearedAt\" IS NULL")
                .HasDatabaseName("IX_WorktreeHealthFindings_RepoPath_Branch_Shape_Uncleared");
            entity.HasIndex(f => f.TaskId).HasDatabaseName("IX_WorktreeHealthFindings_TaskId");

            entity.HasOne<AgentTask>()
                .WithMany()
                .HasForeignKey(f => f.TaskId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<DelegationCapability>(entity =>
        {
            entity.ToTable("DelegationCapabilities");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Name).IsRequired().HasMaxLength(DelegationCapability.NameMaxLength);
            entity.Property(c => c.TokenHash).IsRequired().HasMaxLength(DelegationCapability.TokenHashLength);
            entity.Property(c => c.RootsJson).IsRequired().HasColumnType("jsonb");
            entity.Property(c => c.CreatedAt).IsRequired();

            entity.HasIndex(c => c.Name)
                .IsUnique()
                .HasFilter("\"RevokedAt\" IS NULL")
                .HasDatabaseName("IX_DelegationCapabilities_Name_Active");
            entity.HasIndex(c => c.TokenHash)
                .IsUnique()
                .HasDatabaseName("IX_DelegationCapabilities_TokenHash");

            // CARD-2315: a null scope means unrestricted, so deleting the board or project must never null it on a
            // live grant. The delete cascade revokes the grants and detaches only revoked rows; Restrict refuses
            // anything else (a delete path that skips that step, or a grant issued during the delete).
            entity.HasOne(c => c.Board)
                .WithMany()
                .HasForeignKey(c => c.BoardId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(c => c.Project)
                .WithMany()
                .HasForeignKey(c => c.ProjectId)
                .IsRequired(false)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DelegationCapabilityEvent>(entity =>
        {
            entity.ToTable("DelegationCapabilityEvents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.Detail).IsRequired().HasMaxLength(DelegationCapabilityEvent.DetailMaxLength);
            entity.Property(e => e.At).IsRequired();
            entity.HasIndex(e => new { e.CapabilityId, e.At })
                .HasDatabaseName("IX_DelegationCapabilityEvents_CapabilityId_At");
            entity.HasOne(e => e.Capability)
                .WithMany(c => c.Events)
                .HasForeignKey(e => e.CapabilityId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CapacityRecoveryWait>(entity =>
        {
            entity.ToTable("CapacityRecoveryWaits");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.ConsumerKey).IsRequired().HasMaxLength(200);
            entity.Property(w => w.ActionKey).IsRequired().HasMaxLength(80);
            entity.Property(w => w.RequestedAlias).HasMaxLength(64);
            entity.Property(w => w.Outcome).HasMaxLength(40);
            entity.Property(w => w.OutcomeReason).HasMaxLength(200);
            entity.Property(w => w.RefusalDigest).HasMaxLength(64);
            entity.Property(w => w.AuthorizationSnapshot).HasMaxLength(400);
            entity.Property(w => w.ObservedClearCauses).HasMaxLength(80);
            entity.Property(w => w.LaunchReceipt).HasMaxLength(80);
            entity.HasIndex(w => w.ConsumerKey)
                .IsUnique()
                .HasFilter("\"State\" NOT IN (7, 9, 10, 12)")
                .HasDatabaseName("IX_CapacityRecoveryWaits_ConsumerKey_Active");
            entity.HasIndex(w => new { w.ExecutionKind, w.BlockedAt, w.Id })
                .HasDatabaseName("IX_CapacityRecoveryWaits_Kind_BlockedAt");
            entity.HasIndex(w => w.DueAt)
                .HasDatabaseName("IX_CapacityRecoveryWaits_DueAt");
        });

        modelBuilder.Entity<CapacityRecoveryWaitHold>(entity =>
        {
            entity.ToTable("CapacityRecoveryWaitHolds");
            entity.HasKey(l => new { l.WaitId, l.HoldId });
            entity.HasOne(l => l.Wait)
                .WithMany(w => w.Holds)
                .HasForeignKey(l => l.WaitId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(l => l.Hold)
                .WithMany()
                .HasForeignKey(l => l.HoldId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => l.HoldId)
                .HasDatabaseName("IX_CapacityRecoveryWaitHolds_HoldId");
        });

        modelBuilder.Entity<CapacityRecoveryProviderState>(entity =>
        {
            entity.ToTable("CapacityRecoveryProviderStates");
            entity.HasKey(s => s.Kind);
            entity.Property(s => s.LastActionKey).HasMaxLength(80);
            entity.Property(s => s.GrantedActionKey).HasMaxLength(80);
        });

        modelBuilder.Entity<AgentPinnedInstruction>(entity =>
        {
            entity.ToTable("AgentPinnedInstructions");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Text).IsRequired().HasMaxLength(AgentPinnedInstruction.MaxTextLength);
            entity.Property(p => p.Source).IsRequired();
            entity.Property(p => p.SourceNamespace).HasMaxLength(AgentPinnedInstruction.MaxSourceNamespaceLength);
            entity.Property(p => p.SourceKey).HasMaxLength(AgentPinnedInstruction.MaxSourceKeyLength);
            entity.Property(p => p.SourceRef).HasMaxLength(AgentPinnedInstruction.MaxSourceRefLength);
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.HasIndex(p => p.AgentId).HasDatabaseName("IX_AgentPinnedInstructions_AgentId");
            entity.HasIndex(p => new { p.AgentId, p.SourceNamespace, p.SourceKey })
                .IsUnique()
                .HasFilter("\"RevokedAt\" IS NULL AND \"SourceNamespace\" IS NOT NULL AND \"SourceKey\" IS NOT NULL")
                .HasDatabaseName("IX_AgentPinnedInstructions_ActiveSource");
            entity.HasOne(p => p.Agent)
                .WithMany()
                .HasForeignKey(p => p.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentPinnedInstructionState>(entity =>
        {
            entity.ToTable("AgentPinnedInstructionStates");
            entity.HasKey(s => s.AgentId);
            entity.Property(s => s.Revision).IsRequired();
            entity.Property(s => s.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(s => s.ContentHash).IsRequired().HasMaxLength(64);
            entity.Property(s => s.FirstUsedAt).IsRequired();
            entity.Property(s => s.UpdatedAt).IsRequired();
            entity.HasOne(s => s.Agent)
                .WithOne()
                .HasForeignKey<AgentPinnedInstructionState>(s => s.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentPinReconciliation>(entity =>
        {
            entity.ToTable("AgentPinReconciliations");
            entity.HasKey(r => r.AgentId);
            entity.Property(r => r.DesiredRevision).IsRequired();
            entity.Property(r => r.DesiredHash).IsRequired().HasMaxLength(64);
            entity.Property(r => r.Status).IsRequired();
            entity.Property(r => r.Error).HasMaxLength(1000);
            entity.Property(r => r.UpdatedAt).IsRequired();
            entity.HasOne(r => r.Agent)
                .WithOne()
                .HasForeignKey<AgentPinReconciliation>(r => r.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentPinProjection>(entity =>
        {
            entity.ToTable("AgentPinProjections");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.CanonicalHost).IsRequired().HasMaxLength(200);
            entity.Property(p => p.CanonicalCwd).IsRequired().HasMaxLength(1000);
            entity.Property(p => p.PathSchemaVersion).IsRequired();
            entity.Property(p => p.TargetRelativePath).IsRequired().HasMaxLength(400);
            entity.Property(p => p.TargetAbsolutePath).IsRequired().HasMaxLength(1400);
            entity.Property(p => p.LocationGeneration).IsRequired();
            entity.Property(p => p.DesiredRevision).IsRequired();
            entity.Property(p => p.LastWrittenByteHash).HasMaxLength(64);
            entity.Property(p => p.MarkerVersion).IsRequired();
            entity.Property(p => p.Status).IsRequired();
            entity.Property(p => p.Error).HasMaxLength(1000);
            entity.Property(p => p.ImportStatus).IsRequired();
            entity.Property(p => p.ImportMode).IsRequired();
            entity.Property(p => p.ImportTarget).HasMaxLength(1400);
            entity.Property(p => p.IntendedBeforeHash).HasMaxLength(64);
            entity.Property(p => p.IntendedAfterHash).HasMaxLength(64);
            entity.Property(p => p.CreatedAt).IsRequired();
            entity.Property(p => p.UpdatedAt).IsRequired();
            entity.HasIndex(p => new { p.AgentId, p.CanonicalHost, p.CanonicalCwd })
                .IsUnique()
                .HasDatabaseName("IX_AgentPinProjections_AgentHostCwd");
            entity.HasIndex(p => new { p.CanonicalHost, p.TargetAbsolutePath })
                .IsUnique()
                .HasDatabaseName("IX_AgentPinProjections_HostTarget");
            entity.HasOne(p => p.Agent)
                .WithMany()
                .HasForeignKey(p => p.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentPinOperation>(entity =>
        {
            entity.ToTable("AgentPinOperations");
            entity.HasKey(o => o.Id);
            entity.Property(o => o.RequestId).IsRequired();
            entity.Property(o => o.Kind).IsRequired();
            entity.Property(o => o.Fingerprint).IsRequired().HasMaxLength(64);
            entity.Property(o => o.ResultHash).IsRequired().HasMaxLength(64);
            entity.Property(o => o.CreatedAt).IsRequired();
            entity.HasIndex(o => new { o.AgentId, o.RequestId })
                .IsUnique()
                .HasDatabaseName("IX_AgentPinOperations_AgentId_RequestId");
            entity.HasOne(o => o.Agent)
                .WithMany()
                .HasForeignKey(o => o.AgentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AgentPinCleanupRecord>(entity =>
        {
            entity.ToTable("AgentPinCleanupRecords");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.OriginalAgentId).IsRequired();
            entity.Property(c => c.CanonicalHost).IsRequired().HasMaxLength(200);
            entity.Property(c => c.CanonicalCwd).IsRequired().HasMaxLength(1000);
            entity.Property(c => c.TargetRelativePath).IsRequired().HasMaxLength(400);
            entity.Property(c => c.TargetAbsolutePath).IsRequired().HasMaxLength(1400);
            entity.Property(c => c.PathSchemaVersion).IsRequired();
            entity.Property(c => c.Status).IsRequired();
            entity.Property(c => c.Error).HasMaxLength(1000);
            entity.Property(c => c.CreatedAt).IsRequired();
            entity.HasIndex(c => c.OriginalAgentId)
                .HasDatabaseName("IX_AgentPinCleanupRecords_OriginalAgentId");
        });

        modelBuilder.Entity<CardWorktreeCleanup>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => new { r.CardId, r.DoneRevisionId }).IsUnique();
            entity.HasOne(r => r.Card).WithMany(c => c.WorktreeCleanups).HasForeignKey(r => r.CardId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(r => r.DoneRevision).WithMany().HasForeignKey(r => r.DoneRevisionId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CardWorktreeCleanupTarget>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.WorkspaceIdentity).HasMaxLength(64);
            entity.Property(r => r.RepositoryPath).HasMaxLength(1000);
            entity.Property(r => r.WorktreePath).HasMaxLength(1000);
            entity.Property(r => r.SourceFullRef).HasMaxLength(400);
            entity.Property(r => r.ExclusionReason).HasMaxLength(100);
            entity.HasIndex(r => new { r.CleanupId, r.TaskId, r.TaskAttempt, r.WorkspaceIdentity }).IsUnique();
            entity.HasOne(r => r.Cleanup).WithMany().HasForeignKey(r => r.CleanupId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(r => r.TaskId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<TaskWorktreeRetirement>().WithMany().HasForeignKey(r => r.RetirementId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AgentTaskLanding>().WithMany().HasForeignKey(r => r.LandingOperationId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<CardWorktreeCleanupEndpoint>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.EndpointIdentity).HasMaxLength(64);
            entity.Property(r => r.RunnerId).HasMaxLength(200);
            entity.Property(r => r.RunnerStoreId).HasMaxLength(200);
            entity.Property(r => r.RepositoryPath).HasMaxLength(1000);
            entity.Property(r => r.WorktreePath).HasMaxLength(1000);
            entity.Property(r => r.SourceFullRef).HasMaxLength(400);
            entity.Property(r => r.CommonDirectory).HasMaxLength(1000);
            entity.Property(r => r.GitDirectory).HasMaxLength(1000);
            entity.Property(r => r.SourceSha).HasMaxLength(64);
            entity.Property(r => r.ReportDigest).HasMaxLength(64);
            entity.Property(r => r.RequestDigest).HasMaxLength(64);
            entity.Property(r => r.EvidenceDigest).HasMaxLength(64);
            entity.Property(r => r.Reason).HasMaxLength(100);
            entity.Property(r => r.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(r => new { r.TargetId, r.EndpointIdentity }).IsUnique();
            entity.HasIndex(r => r.OperationId).IsUnique();
            entity.Property(r => r.ImmutableRequest).HasColumnType("bytea");
            entity.Property(r => r.ImportedReceipt).HasColumnType("bytea");
            entity.HasOne(r => r.Target).WithMany(t => t.Endpoints).HasForeignKey(r => r.TargetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(r => r.MirrorBinding).WithMany().HasForeignKey(r => r.MirrorBindingId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<TaskWorktreeMirrorBinding>(entity =>
        {
            entity.ToTable("TaskWorktreeMirrorBindings");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.RunnerId).IsRequired().HasMaxLength(200);
            entity.Property(r => r.RunnerStoreId).IsRequired().HasMaxLength(200);
            entity.Property(r => r.RepositoryIdentity).IsRequired().HasMaxLength(1000);
            entity.Property(r => r.CommonDirectory).IsRequired().HasMaxLength(1000);
            entity.Property(r => r.GitDirectory).IsRequired().HasMaxLength(1000);
            entity.Property(r => r.WorktreePath).IsRequired().HasMaxLength(1000);
            entity.Property(r => r.SourceFullRef).IsRequired().HasMaxLength(400);
            entity.Property(r => r.CreationBaselineSha).IsRequired().HasMaxLength(64);
            entity.Property(r => r.CreatedAt).IsRequired();
            entity.HasIndex(r => r.PreparationId).IsUnique()
                .HasDatabaseName("IX_TaskWorktreeMirrorBindings_PreparationId");
            entity.HasIndex(r => new { r.TaskId, r.Attempt, r.RunnerStoreId, r.BindingId }).IsUnique()
                .HasDatabaseName("IX_TaskWorktreeMirrorBindings_Task_Attempt_Store_Binding");
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(r => r.TaskId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskWorktreeRetirement>(entity =>
        {
            entity.ToTable("TaskWorktreeRetirements");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.ConcurrencyToken).IsConcurrencyToken();
            entity.Property(r => r.CallerIdentity).HasMaxLength(200);
            entity.Property(r => r.ReleaseReason).HasMaxLength(1000);
            entity.Property(r => r.HandoffDispositionJson).HasColumnType("jsonb").HasDefaultValue("[]");
            entity.Property(r => r.RepositoryPath).HasMaxLength(1000);
            entity.Property(r => r.CommonDirectory).HasMaxLength(1000);
            entity.Property(r => r.WorktreePath).HasMaxLength(1000);
            entity.Property(r => r.GitDirectory).HasMaxLength(1000);
            entity.Property(r => r.SourceFullRef).HasMaxLength(400);
            entity.Property(r => r.SourceSha).HasMaxLength(64);
            entity.Property(r => r.TargetFullRef).HasMaxLength(400);
            entity.Property(r => r.RemoteName).HasMaxLength(100);
            entity.Property(r => r.DestinationFullRef).HasMaxLength(400);
            entity.Property(r => r.RemoteFingerprint).HasMaxLength(64);
            entity.Property(r => r.ObservedTargetSha).HasMaxLength(64);
            entity.Property(r => r.ReportDigest).HasMaxLength(64);
            entity.Property(r => r.ResultPreservationPath).HasMaxLength(1000);
            entity.Property(r => r.DeliverablePreservationPath).HasMaxLength(1000);
            entity.Property(r => r.LastReason).HasMaxLength(400);
            entity.HasIndex(r => new { r.TaskId, r.TaskAttempt }).IsUnique().HasFilter("\"Active\" = TRUE")
                .HasDatabaseName("IX_TaskWorktreeRetirements_TaskId_Attempt_Active");
            entity.HasOne<AgentTask>().WithMany().HasForeignKey(r => r.TaskId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TaskWorktreeRetirementAttempt>(entity =>
        {
            entity.ToTable("TaskWorktreeRetirementAttempts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.CommandResult).HasMaxLength(400);
            entity.Property(a => a.Residue).HasMaxLength(400);
            entity.HasIndex(a => new { a.RetirementId, a.AttemptNumber }).IsUnique()
                .HasDatabaseName("IX_TaskWorktreeRetirementAttempts_Retirement_Attempt");
            entity.HasOne<TaskWorktreeRetirement>().WithMany().HasForeignKey(a => a.RetirementId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<WorktreeResidueRun>().WithMany().HasForeignKey(a => a.SweepRunId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WorktreeResidueRun>(entity =>
        {
            entity.ToTable("WorktreeResidueRuns");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Scope).HasMaxLength(200);
            entity.HasIndex(r => r.StartedAt).HasDatabaseName("IX_WorktreeResidueRuns_StartedAt");
        });

        modelBuilder.Entity<WorktreeResidueRunCandidate>(entity =>
        {
            entity.ToTable("WorktreeResidueRunCandidates");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Lane).HasMaxLength(40);
            entity.Property(c => c.Outcome).HasMaxLength(40);
            entity.Property(c => c.ReasonCode).HasMaxLength(80);
            entity.Property(c => c.Path).HasMaxLength(1000);
            entity.Property(c => c.Branch).HasMaxLength(400);
            entity.Property(c => c.ActionKey).HasMaxLength(400);
            entity.Property(c => c.EndpointIdentity).HasMaxLength(64);
            entity.Property(c => c.RunnerId).HasMaxLength(200);
            entity.Property(c => c.RunnerStoreId).HasMaxLength(200);
            entity.Property(c => c.RequestDigest).HasMaxLength(64);
            entity.HasIndex(c => c.RunId).HasDatabaseName("IX_WorktreeResidueRunCandidates_RunId");
            entity.HasIndex(c => new { c.RunId, c.ActionKey })
                .IsUnique()
                .HasFilter("\"ActionKey\" IS NOT NULL")
                .HasDatabaseName("IX_WorktreeResidueRunCandidates_RunId_ActionKey");
            entity.HasOne<WorktreeResidueRun>().WithMany().HasForeignKey(c => c.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorktreeResidueCandidateCursor>(entity =>
        {
            entity.ToTable("WorktreeResidueCandidateCursors");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.CandidateKey).HasMaxLength(80);
            entity.Property(c => c.EvidenceDigest).HasMaxLength(64);
            entity.Property(c => c.LastOutcomeKey).HasMaxLength(200);
            entity.HasIndex(c => c.CandidateKey).IsUnique()
                .HasDatabaseName("IX_WorktreeResidueCandidateCursors_CandidateKey");
        });

        modelBuilder.Entity<WorkspaceUseReservation>(entity =>
        {
            entity.ToTable("WorkspaceUseReservations");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.CanonicalPath).HasMaxLength(1000);
            entity.Property(r => r.SourceFullRef).HasMaxLength(400);
            entity.Property(r => r.CommonDirectory).HasMaxLength(1000);
            entity.HasIndex(r => new { r.CanonicalPath, r.SourceFullRef, r.Kind })
                .HasFilter("\"Active\" = TRUE")
                .HasDatabaseName("IX_WorkspaceUseReservations_Path_Ref_Kind_Active");
        });

        modelBuilder.Entity<AgentTaskLandRequest>(entity =>
        {
            entity.Property(r => r.CleanupOnly).IsRequired().HasDefaultValue(false);
            entity.Property(r => r.Origin).IsRequired().HasDefaultValue(LandRequestOrigin.ExplicitCaller);
        });

        modelBuilder.Entity<CheckCompactionRecovery>(entity =>
        {
            entity.ToTable("CheckCompactionRecoveries");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.BoundaryIdentity).IsRequired().HasMaxLength(200);
            entity.Property(r => r.NativeContinuationIdentity).HasMaxLength(200);
            entity.Property(r => r.EvidenceJson).HasMaxLength(CheckCompactionRecovery.EvidenceMaxLength);
            entity.Property(r => r.Reason).HasMaxLength(200);
            entity.Property(r => r.LaunchOutcome).HasMaxLength(200);
            entity.Property(r => r.ObservationBindingIdentity).HasMaxLength(400);
            entity.Property(r => r.AcceptedStartedAt).IsRequired();
            entity.Property(r => r.BoundaryCreatedAt).IsRequired();
            entity.Property(r => r.ContinuationCreatedAt).IsRequired();
            entity.Property(r => r.DetectedAt).IsRequired();
            entity.Property(r => r.State).IsRequired();
            entity.Property(r => r.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(r => new { r.PhysicalAgentId, r.SessionId, r.AcceptedStartedAt, r.BoundaryIdentity })
                .IsUnique()
                .HasDatabaseName("IX_CheckCompactionRecoveries_Episode");
            entity.HasIndex(r => new { r.PhysicalAgentId, r.State })
                .HasDatabaseName("IX_CheckCompactionRecoveries_Agent_State");
            entity.HasOne(r => r.PhysicalAgent)
                .WithMany()
                .HasForeignKey(r => r.PhysicalAgentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LegacyCheckNotePublication>(entity =>
        {
            entity.ToTable("LegacyCheckNotePublications", table =>
            {
                table.HasCheckConstraint(
                    "CK_LegacyCheckNotePublications_ProducedComplete",
                    "\"State\" <> 1 OR (\"Body\" IS NOT NULL AND length(btrim(\"Body\")) > 0 AND \"ContentDigest\" IS NOT NULL AND \"ProducedAt\" IS NOT NULL)");
            });
            entity.HasKey(p => p.Id);
            entity.Property(p => p.FactsSnapshotJson).IsRequired();
            entity.Property(p => p.RenderContextJson).IsRequired();
            entity.Property(p => p.Body);
            entity.Property(p => p.ContentDigest).HasMaxLength(128);
            entity.Property(p => p.EventDetail).HasMaxLength(4000);
            entity.Property(p => p.SuppressionReason).HasMaxLength(400);
            entity.Property(p => p.LastError).HasMaxLength(400);
            entity.Property(p => p.CheckedTaskDispatchedAt).IsRequired();
            entity.Property(p => p.InterpreterAcceptedStartedAt).IsRequired();
            entity.Property(p => p.CapturedAt).IsRequired();
            entity.Property(p => p.InterpretationDeadlineAt).IsRequired();
            entity.Property(p => p.NextAttemptAt).IsRequired();
            entity.Property(p => p.State).IsRequired();
            entity.Property(p => p.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(p => new { p.CheckedTaskId, p.CheckedTaskAttempt, p.CheckedTaskDispatchedAt, p.CheckNumber })
                .IsUnique()
                .HasDatabaseName("IX_LegacyCheckNotePublications_Check");
            entity.HasIndex(p => p.InterpretationTaskId)
                .IsUnique()
                .HasFilter("\"InterpretationTaskId\" IS NOT NULL")
                .HasDatabaseName("IX_LegacyCheckNotePublications_Run");
            entity.HasIndex(p => p.NotificationId)
                .IsUnique()
                .HasDatabaseName("IX_LegacyCheckNotePublications_Notification");
            entity.HasIndex(p => p.SourceEventId)
                .IsUnique()
                .HasDatabaseName("IX_LegacyCheckNotePublications_Event");
            entity.HasOne(p => p.Recovery)
                .WithMany()
                .HasForeignKey(p => p.RecoveryId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ExpectationWatchState>(entity =>
        {
            entity.ToTable("ExpectationWatchStates");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.DirectiveId).IsRequired().HasMaxLength(100);
            entity.Property(s => s.ConfigDigest).IsRequired().HasMaxLength(64);
            entity.Property(s => s.LastObservationError).HasMaxLength(400);
            entity.Property(s => s.UpdatedAt).IsRequired();
            entity.Property(s => s.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(s => s.DirectiveId)
                .IsUnique()
                .HasDatabaseName("IX_ExpectationWatchStates_DirectiveId");
        });

        modelBuilder.Entity<ExpectationEpisode>(entity =>
        {
            entity.ToTable("ExpectationEpisodes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.DirectiveId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.SubjectKey).IsRequired().HasMaxLength(400);
            entity.Property(e => e.Evidence).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.ConfigDigest).IsRequired().HasMaxLength(64);
            entity.Property(e => e.FirstObservedAt).IsRequired();
            entity.Property(e => e.LastObservedAt).IsRequired();
            entity.Property(e => e.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(e => new { e.DirectiveId, e.Kind, e.SubjectKey })
                .IsUnique()
                .HasFilter("\"ResolvedAt\" IS NULL")
                .HasDatabaseName("IX_ExpectationEpisodes_Open");
            entity.HasIndex(e => new { e.DirectiveId, e.ResolvedAt })
                .HasDatabaseName("IX_ExpectationEpisodes_Directive_Resolved");
        });

        modelBuilder.Entity<ExpectationNudge>(entity =>
        {
            entity.ToTable("ExpectationNudges", table =>
            {
                table.HasCheckConstraint("CK_ExpectationNudges_Ordinal", "\"Ordinal\" >= 1");
                table.HasCheckConstraint(
                    "CK_ExpectationNudges_Body",
                    "length(btrim(\"Body\")) > 0 AND length(\"BodyDigest\") = 64");
            });
            entity.HasKey(n => n.Id);
            entity.Property(n => n.DirectiveId).IsRequired().HasMaxLength(100);
            entity.Property(n => n.ConfigDigest).IsRequired().HasMaxLength(64).HasDefaultValue("");
            entity.Property(n => n.EpisodeIdsJson).IsRequired().HasColumnType("text");
            entity.Property(n => n.EvidenceSnapshot).IsRequired().HasMaxLength(2000);
            entity.Property(n => n.Body).IsRequired().HasMaxLength(8000);
            entity.Property(n => n.BodyDigest).IsRequired().HasMaxLength(64);
            entity.Property(n => n.OperatorLastError).HasMaxLength(400);
            entity.Property(n => n.OperatorPageProvider).HasMaxLength(100);
            entity.Property(n => n.OperatorPageConversationId).HasMaxLength(300);
            entity.Property(n => n.OperatorPageBody).HasColumnType("text");
            entity.Property(n => n.OperatorPageDigest).HasMaxLength(64);
            entity.Property(n => n.CheckEventIdsJson).IsRequired().HasColumnType("text");
            entity.Property(n => n.CreatedAt).IsRequired();
            entity.Property(n => n.ConcurrencyToken).IsConcurrencyToken();
            entity.HasIndex(n => new { n.DirectiveId, n.Ordinal })
                .IsUnique()
                .HasDatabaseName("IX_ExpectationNudges_Directive_Ordinal");
            entity.HasIndex(n => new { n.OperatorOutboxState, n.OperatorNextAttemptAt })
                .HasFilter("\"OperatorOutboxState\" = 1")
                .HasDatabaseName("IX_ExpectationNudges_PendingDelivery");
            entity.HasOne<CardComment>()
                .WithMany()
                .HasForeignKey(n => n.AuditCommentId)
                .OnDelete(DeleteBehavior.Restrict);
        });

    }
}
