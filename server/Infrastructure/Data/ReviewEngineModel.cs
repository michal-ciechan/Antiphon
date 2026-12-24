using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Review engine tables, first slice (docs/features/012-review-engine/design.md section 18).</summary>
public partial class AppDbContext
{
    /// <summary>The unique index that keeps one non-Closed review run per GitHub pull request (GH-56).</summary>
    public const string OpenReviewRunIndex = "IX_ReviewRuns_OpenPullRequest";

    public DbSet<ReviewSubject> ReviewSubjects => Set<ReviewSubject>();
    public DbSet<ReviewRun> ReviewRuns => Set<ReviewRun>();
    public DbSet<ReviewNodeExecution> ReviewNodeExecutions => Set<ReviewNodeExecution>();
    public DbSet<ReviewVerifyPayment> ReviewVerifyPayments => Set<ReviewVerifyPayment>();
    public DbSet<ReviewFinding> ReviewFindings => Set<ReviewFinding>();
    public DbSet<ReviewFindingEvent> ReviewFindingEvents => Set<ReviewFindingEvent>();
    public DbSet<ReviewGate> ReviewGates => Set<ReviewGate>();
    public DbSet<ReviewGatePass> ReviewGatePasses => Set<ReviewGatePass>();
    public DbSet<ReviewIteration> ReviewIterations => Set<ReviewIteration>();
    public DbSet<ReviewWorkflowRevision> ReviewWorkflowRevisions => Set<ReviewWorkflowRevision>();
    public DbSet<ReviewContextPack> ReviewContextPacks => Set<ReviewContextPack>();
    public DbSet<ReviewPackLedgerEntry> ReviewPackLedgerEntries => Set<ReviewPackLedgerEntry>();

    /// <summary>GitHub #172: files reviewers opened or searched, per run iteration and group, from their transcripts.</summary>
    public DbSet<ReviewContextRead> ReviewContextReads => Set<ReviewContextRead>();

    /// <summary>GitHub #303: automatic-review cap notices (reached, warnings), one open per cap, window, event and threshold.</summary>
    public DbSet<ReviewCapNotice> ReviewCapNotices => Set<ReviewCapNotice>();
    public DbSet<ReviewContextLookup> ReviewContextLookups => Set<ReviewContextLookup>();
    public DbSet<ReviewContextMapPin> ReviewContextMapPins => Set<ReviewContextMapPin>();
    public DbSet<ReviewContextPrefetch> ReviewContextPrefetches => Set<ReviewContextPrefetch>();
    public DbSet<ReviewSourcePinEvent> ReviewSourcePinEvents => Set<ReviewSourcePinEvent>();
    public DbSet<ReviewLayerEvidenceRecord> ReviewLayerEvidence => Set<ReviewLayerEvidenceRecord>();
    public DbSet<ReviewModelCacheEntry> ReviewModelCacheEntries => Set<ReviewModelCacheEntry>();

    public DbSet<ReviewArtifactBlob> ReviewArtifactBlobs => Set<ReviewArtifactBlob>();

    /// <summary>GitHub #217: PR explainer decks, run artifacts keyed by repo, PR and head SHA.</summary>
    public DbSet<ReviewDeck> ReviewDecks => Set<ReviewDeck>();

    /// <summary>GitHub #218 follow-up: the parts of a large deck (story, slides, hunks per file).</summary>
    public DbSet<ReviewDeckPart> ReviewDeckParts => Set<ReviewDeckPart>();

    /// <summary>GitHub #219: the pull requests of a deck over several, each at its pinned head SHA.</summary>
    public DbSet<ReviewDeckMember> ReviewDeckMembers => Set<ReviewDeckMember>();

    /// <summary>GitHub #218: each review viewer's own preferences (deck generation).</summary>
    public DbSet<ReviewUserPreference> ReviewUserPreferences => Set<ReviewUserPreference>();

    /// <summary>GitHub #330: reviewer answers saved as soon as the CLI returned them, so a restart does not run a reviewer again.</summary>
    public DbSet<ReviewAgentAnswer> ReviewAgentAnswers => Set<ReviewAgentAnswer>();

    /// <summary>GitHub #97: a login a viewer saved for their own identity, one row per identity and host.</summary>
    public DbSet<ReviewViewerIdentity> ReviewViewerIdentities => Set<ReviewViewerIdentity>();

    public DbSet<ReviewOutboxEvent> ReviewOutboxEvents => Set<ReviewOutboxEvent>();

    /// <summary>GitHub #284: where each review chaser stands (last slot, last digest sent).</summary>
    public DbSet<ReviewChaserState> ReviewChaserStates => Set<ReviewChaserState>();

    /// <summary>GitHub #344: who ignores which pull request in their review queue.</summary>
    public DbSet<ReviewPrIgnore> ReviewPrIgnores => Set<ReviewPrIgnore>();
    public DbSet<ReviewPrVisit> ReviewPrVisits => Set<ReviewPrVisit>();

    public DbSet<ReviewConfigObservation> ReviewConfigObservations => Set<ReviewConfigObservation>();

    public DbSet<ReviewTriggerCoverageEntry> ReviewTriggerCoverageNotes => Set<ReviewTriggerCoverageEntry>();

    /// <summary>GitHub #159: user-managed LLM credentials (envelope-encrypted) and their audit trail.</summary>
    public DbSet<ReviewStoredCredential> ReviewStoredCredentials => Set<ReviewStoredCredential>();

    public DbSet<ReviewStoredCredentialEvent> ReviewStoredCredentialEvents => Set<ReviewStoredCredentialEvent>();

    /// <summary>GitHub #160: review policy layers (org, team, graph) and their revisions.</summary>
    public DbSet<ReviewPolicyLayer> ReviewPolicyLayers => Set<ReviewPolicyLayer>();

    public DbSet<ReviewPolicyLayerRevision> ReviewPolicyLayerRevisions => Set<ReviewPolicyLayerRevision>();

    /// <summary>GitHub #165: named eval variants and runs imported into evals.</summary>
    public DbSet<ReviewEvalVariant> ReviewEvalVariants => Set<ReviewEvalVariant>();

    public DbSet<ReviewEvalImport> ReviewEvalImports => Set<ReviewEvalImport>();

    /// <summary>GitHub #387: the runs of <c>replyIntent</c> eval cases.</summary>
    public DbSet<ReviewEvalReplyRun> ReviewEvalReplyRuns => Set<ReviewEvalReplyRun>();

    /// <summary>GitHub #190: learn signals (classified replies and their corrections), the input of the learn loop (#189).</summary>
    public DbSet<ReviewLearnSignal> ReviewLearnSignals => Set<ReviewLearnSignal>();

    /// <summary>GitHub #181: prompt change requests, their proposals and pull requests.</summary>
    public DbSet<ReviewPromptChangeRequest> ReviewPromptChangeRequests => Set<ReviewPromptChangeRequest>();

    /// <summary>GitHub #191: learn proposals: check and prompt changes made from learn signals, by layer, with provenance and pull requests.</summary>
    public DbSet<ReviewLearnProposal> ReviewLearnProposals => Set<ReviewLearnProposal>();

    private static void ConfigureReviewEngineModel(ModelBuilder model)
    {
        ConfigureReviewTriggerModel(model);
        model.Entity<ReviewLearnProposal>(e =>
        {
            e.ToTable("ReviewLearnProposals");
            e.HasKey(p => p.Id);
            e.Property(p => p.Trigger).HasMaxLength(16);
            e.Property(p => p.Status).HasMaxLength(16);
            e.Property(p => p.Kind).HasMaxLength(32);
            e.Property(p => p.Host).HasConversion<string>().HasMaxLength(16);
            e.Property(p => p.Repo).HasMaxLength(256);
            e.Property(p => p.Team).HasMaxLength(200);
            e.Property(p => p.CheckId).HasMaxLength(100);
            e.Property(p => p.PathGlob).HasMaxLength(1000);
            e.Property(p => p.LayerKind).HasMaxLength(16);
            e.Property(p => p.TargetLayer).HasMaxLength(16);
            e.Property(p => p.AutoMergeBlock).HasMaxLength(1000);
            e.Property(p => p.Layer).HasMaxLength(300);
            e.Property(p => p.LayerRepo).HasMaxLength(256);
            e.Property(p => p.FilePath).HasMaxLength(500);
            e.Property(p => p.Target).HasMaxLength(200);
            e.Property(p => p.Anchor).HasMaxLength(64);
            e.Property(p => p.NormalizedKey).HasMaxLength(500);
            e.Property(p => p.Summary).HasMaxLength(1000);
            e.Property(p => p.Why).HasMaxLength(4000);
            e.Property(p => p.Change).HasMaxLength(4000);
            e.Property(p => p.Guard).HasMaxLength(500);
            e.Property(p => p.Problem).HasMaxLength(2000);
            e.Property(p => p.ProvenanceJson).HasColumnType("jsonb");
            e.Property(p => p.Chain).HasMaxLength(100);
            e.Property(p => p.Model).HasMaxLength(200);
            e.Property(p => p.PromptVersion).HasMaxLength(64);
            e.Property(p => p.CostUsd).HasPrecision(18, 6);
            e.Property(p => p.EvalResult).HasMaxLength(4000);
            e.Property(p => p.EvalSuite).HasMaxLength(64);
            e.Property(p => p.EvalBaselineId).HasMaxLength(16);
            e.Property(p => p.EvalCandidateId).HasMaxLength(16);
            e.Property(p => p.EvalVariant).HasMaxLength(64);
            e.Property(p => p.EvalEstimateUsd).HasPrecision(18, 6);
            e.Property(p => p.EvalCostUsd).HasPrecision(18, 6);
            e.Property(p => p.EvalJson).HasColumnType("jsonb");
            e.HasIndex(p => new { p.Status, p.EvalStartedAt });
            e.Property(p => p.PullRequestUrl).HasMaxLength(500);
            e.Property(p => p.Branch).HasMaxLength(200);
            e.Property(p => p.MergedBy).HasMaxLength(200);
            e.Property(p => p.RequestedBy).HasMaxLength(200);
            e.HasIndex(p => new { p.Repo, p.CreatedAt });
            e.HasIndex(p => new { p.NormalizedKey, p.LayerKind });
            e.HasIndex(p => p.LearnRunId);
        });
        model.Entity<ReviewEvalVariant>(e =>
        {
            e.ToTable("ReviewEvalVariants");
            e.HasKey(v => v.Id);
            e.Property(v => v.Name).HasMaxLength(64);
            e.Property(v => v.Description).HasMaxLength(1000);
            e.Property(v => v.DefinitionJson).HasColumnType("jsonb");
            e.Property(v => v.UpdatedBy).HasMaxLength(200);
            e.HasIndex(v => v.Name).IsUnique();
        });
        model.Entity<ReviewPromptChangeRequest>(e =>
        {
            e.ToTable("ReviewPromptChangeRequests");
            e.HasKey(r => r.Id);
            e.Property(r => r.Host).HasConversion<string>().HasMaxLength(16);
            e.Property(r => r.Repo).HasMaxLength(200);
            e.Property(r => r.Target).HasMaxLength(200);
            e.Property(r => r.Anchor).HasMaxLength(64);
            e.Property(r => r.PromptKey).HasMaxLength(200);
            e.Property(r => r.Request).HasMaxLength(4000);
            e.Property(r => r.RequestedBy).HasMaxLength(200);
            e.Property(r => r.Status).HasMaxLength(16);
            e.Property(r => r.LayerKind).HasMaxLength(16);
            e.Property(r => r.Layer).HasMaxLength(300);
            e.Property(r => r.LayerRepo).HasMaxLength(200);
            e.Property(r => r.FilePath).HasMaxLength(500);
            e.Property(r => r.Why).HasMaxLength(4000);
            e.Property(r => r.Summary).HasMaxLength(1000);
            e.Property(r => r.Guard).HasMaxLength(500);
            e.Property(r => r.Problem).HasMaxLength(2000);
            e.Property(r => r.PreviewJson).HasColumnType("jsonb");
            e.Property(r => r.Model).HasMaxLength(200);
            e.Property(r => r.CostUsd).HasPrecision(18, 6);
            e.Property(r => r.PullRequestUrl).HasMaxLength(500);
            e.Property(r => r.Branch).HasMaxLength(200);
            e.Property(r => r.EvalVariant).HasMaxLength(64);
            e.Property(r => r.EvalId).HasMaxLength(32);
            e.Property(r => r.ConfirmedBy).HasMaxLength(200);
            e.HasIndex(r => new { r.Repo, r.CreatedAt });
            e.HasIndex(r => r.RunId);
        });
        model.Entity<ReviewEvalImport>(e =>
        {
            e.ToTable("ReviewEvalImports");
            e.HasKey(i => i.Id);
            e.Property(i => i.EvalId).HasMaxLength(32);
            e.Property(i => i.Suite).HasMaxLength(64);
            e.Property(i => i.Variant).HasMaxLength(64);
            e.Property(i => i.Source).HasMaxLength(200);
            e.Property(i => i.SourceEvalId).HasMaxLength(64);
            e.Property(i => i.BundleJson).HasColumnType("jsonb");
            // GitHub #206: the case files the import was graded against.
            e.Property(i => i.CaseSnapshotsJson).HasColumnType("jsonb");
            e.Property(i => i.CostUsd).HasPrecision(18, 6);
            e.Property(i => i.ImportedBy).HasMaxLength(200);
            e.HasIndex(i => i.EvalId).IsUnique();
            e.HasIndex(i => new { i.Suite, i.Variant });
        });
        model.Entity<ReviewEvalReplyRun>(e =>
        {
            e.ToTable("ReviewEvalReplyRuns");
            e.HasKey(r => r.Id);
            e.Property(r => r.EvalId).HasMaxLength(32);
            e.Property(r => r.Suite).HasMaxLength(64);
            e.Property(r => r.Case).HasMaxLength(64);
            e.Property(r => r.Variant).HasMaxLength(64);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(r => r.CaseHash).HasMaxLength(64);
            e.Property(r => r.SettingsJson).HasColumnType("jsonb");
            e.Property(r => r.ModelCache).HasMaxLength(16);
            e.Property(r => r.CredentialProfile).HasMaxLength(64);
            e.Property(r => r.ResultJson).HasColumnType("jsonb");
            e.Property(r => r.CostUsd).HasPrecision(18, 6);
            e.Property(r => r.SavedUsd).HasPrecision(18, 6);
            e.Property(r => r.RequestedBy).HasMaxLength(200);
            e.HasIndex(r => r.EvalId);
            e.HasIndex(r => new { r.Suite, r.Variant });
            e.HasIndex(r => r.CreatedAt).HasFilter("\"Status\" IN ('Queued', 'Running')").HasDatabaseName("IX_ReviewEvalReplyRuns_Open");
        });
        model.Entity<ReviewPolicyLayer>(e =>
        {
            e.ToTable("ReviewPolicyLayers");
            e.HasKey(l => l.Id);
            e.Property(l => l.Scope).HasMaxLength(16);
            e.Property(l => l.Key).HasMaxLength(200);
            e.Property(l => l.PolicyJson).HasColumnType("jsonb");
            e.Property(l => l.UpdatedBy).HasMaxLength(200);
            e.Property(l => l.Reason).HasMaxLength(1000);
            e.HasIndex(l => new { l.Scope, l.Key }).IsUnique();
        });
        model.Entity<ReviewPolicyLayerRevision>(e =>
        {
            e.ToTable("ReviewPolicyLayerRevisions");
            e.HasKey(r => new { r.LayerId, r.Revision });
            e.Property(r => r.PolicyJson).HasColumnType("jsonb");
            e.Property(r => r.UpdatedBy).HasMaxLength(200);
            e.Property(r => r.Reason).HasMaxLength(1000);
            e.HasOne<ReviewPolicyLayer>().WithMany().HasForeignKey(r => r.LayerId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ReviewStoredCredential>(e =>
        {
            e.ToTable("ReviewStoredCredentials");
            e.HasKey(c => c.Id);
            e.Property(c => c.Name).HasMaxLength(100);
            e.Property(c => c.OwnerKind).HasMaxLength(16);
            e.Property(c => c.Owner).HasMaxLength(200);
            e.Property(c => c.Provider).HasMaxLength(64);
            e.Property(c => c.BaseUrl).HasMaxLength(500);
            e.Property(c => c.SpendCapUsd).HasPrecision(18, 6);
            e.Property(c => c.Ciphertext).HasColumnType("bytea");
            e.Property(c => c.WrappedDataKey).HasMaxLength(2000);
            e.Property(c => c.KeyWrapper).HasMaxLength(32);
            e.Property(c => c.Last4).HasMaxLength(4);
            e.Property(c => c.Sha256Prefix).HasMaxLength(16);
            e.Property(c => c.CreatedBy).HasMaxLength(200);
            e.Property(c => c.RevokedBy).HasMaxLength(200);
            e.Ignore(c => c.ProfileName);
            e.HasIndex(c => new { c.OwnerKind, c.Owner });
        });
        model.Entity<ReviewStoredCredentialEvent>(e =>
        {
            e.ToTable("ReviewStoredCredentialEvents");
            e.HasKey(entry => entry.Id);
            e.Property(entry => entry.Action).HasMaxLength(32);
            e.Property(entry => entry.Actor).HasMaxLength(200);
            e.Property(entry => entry.Detail).HasMaxLength(1000);
            e.HasOne<ReviewStoredCredential>().WithMany().HasForeignKey(entry => entry.CredentialId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(entry => new { entry.CredentialId, entry.CreatedAt });
            e.HasIndex(entry => new { entry.CredentialId, entry.RunId, entry.Action });
        });
        model.Entity<ReviewTriggerCoverageEntry>(e =>
        {
            e.ToTable("review_trigger_coverage_note");
            e.HasKey(note => note.Id);
            e.Property(note => note.Id).HasColumnName("id");
            e.Property(note => note.CreatedAt).HasColumnName("created_at");
            e.Property(note => note.Kind).HasColumnName("kind");
            e.Property(note => note.EventType).HasColumnName("event_type");
            e.Property(note => note.Action).HasColumnName("action");
            e.Property(note => note.Repo).HasColumnName("repo");
            e.Property(note => note.Pr).HasColumnName("pr");
            e.Property(note => note.Reason).HasColumnName("reason");
            e.Property(note => note.DeliveryId).HasColumnName("delivery_id");
            e.Property(note => note.Details).HasColumnName("details").HasColumnType("jsonb");
            e.HasIndex(note => note.CreatedAt);
            e.HasIndex(note => new { note.Kind, note.EventType, note.Action });
        });

        model.Entity<ReviewConfigObservation>(e =>
        {
            e.ToTable("ReviewConfigObservations");
            e.HasKey(row => new { row.PartitionKey, row.Type });
            e.Property(row => row.Fingerprint).HasMaxLength(64);
        });

        model.Entity<ReviewArtifactBlob>(e =>
        {
            e.ToTable("ReviewArtifactBlobs");
            e.HasKey(row => new { row.RunId, row.ExecutionId, row.Iteration, row.Attempt, row.Part });
            // GitHub #171: 64 fits a model call's record parts (call-{32 hex}-response) and transcript ranges.
            e.Property(row => row.Part).HasMaxLength(64);
            e.Property(row => row.Body).HasColumnType("bytea");
            e.HasIndex(row => row.LastWrittenAt);
        });

        model.Entity<ReviewDeck>(e =>
        {
            e.ToTable("ReviewDecks");
            e.HasKey(d => d.Id);
            e.Property(d => d.Repo).HasMaxLength(256);
            e.Property(d => d.HeadSha).HasMaxLength(64);
            e.Property(d => d.BaseSha).HasMaxLength(64);
            e.Property(d => d.Kind).HasMaxLength(32);
            e.Property(d => d.Title).HasMaxLength(512);
            e.Property(d => d.FocusFile).HasMaxLength(1000);
            // GitHub #317: a finding deck's finding key and lines (part of its cache key).
            e.Property(d => d.Finding).HasMaxLength(1200);
            e.Property(d => d.Source).HasMaxLength(16);
            e.Property(d => d.CreatedBy).HasMaxLength(200);
            e.Property(d => d.Model).HasMaxLength(200);
            e.Property(d => d.CostUsd).HasPrecision(18, 6);
            // GitHub #218: the cache key's prompt version, the call's tokens, the regenerations' cost and the slide versions.
            e.Property(d => d.PromptVersion).HasMaxLength(64);
            e.Property(d => d.RegenerationCostUsd).HasPrecision(18, 6);
            e.Property(d => d.SlideVersionsJson).HasDefaultValue("[]");
            // GitHub #218 follow-up: the deck an incremental update started from, its head, the mode and the update record.
            e.Property(d => d.PreviousHeadSha).HasMaxLength(64);
            e.Property(d => d.UpdateMode).HasMaxLength(16);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(d => d.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(d => new { d.Repo, d.PrNumber, d.HeadSha });
            e.HasIndex(d => d.RunId);
        });

        model.Entity<ReviewDeckPart>(e =>
        {
            e.ToTable("ReviewDeckParts");
            e.HasKey(p => new { p.DeckId, p.Name });
            e.Property(p => p.Name).HasMaxLength(64);
            e.HasOne<ReviewDeck>().WithMany().HasForeignKey(p => p.DeckId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<ReviewDeckMember>(e =>
        {
            e.ToTable("ReviewDeckMembers");
            e.HasKey(m => new { m.DeckId, m.Ordinal });
            e.Property(m => m.Repo).HasMaxLength(256);
            e.Property(m => m.HeadSha).HasMaxLength(64);
            e.Property(m => m.Title).HasMaxLength(512);
            e.HasOne<ReviewDeck>().WithMany().HasForeignKey(m => m.DeckId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(m => new { m.Repo, m.PrNumber });
        });

        model.Entity<ReviewChaserState>(e =>
        {
            e.ToTable("ReviewChaserStates");
            e.HasKey(row => new { row.Kind, row.Target });
            e.Property(row => row.Kind).HasMaxLength(16);
            e.Property(row => row.Target).HasMaxLength(200);
            e.Property(row => row.LastHash).HasMaxLength(64);
        });

        // GitHub #344: one ignore per pull request and person.
        model.Entity<ReviewPrIgnore>(e =>
        {
            e.ToTable("ReviewPrIgnores");
            e.HasKey(row => row.Id);
            e.Property(row => row.PrKey).HasMaxLength(400);
            e.Property(row => row.Login).HasMaxLength(200);
            e.Property(row => row.DisplayName).HasMaxLength(200);
            e.Property(row => row.HeadSha).HasMaxLength(64);
            e.HasIndex(row => new { row.PrKey, row.Login }).IsUnique();
            e.HasIndex(row => row.Login);
        });

        model.Entity<ReviewPrVisit>(e =>
        {
            e.ToTable("ReviewPrVisits");
            e.HasKey(row => new { row.PrKey, row.Login });
            e.Property(row => row.PrKey).HasMaxLength(400);
            e.Property(row => row.Login).HasMaxLength(200);
        });

        model.Entity<ReviewUserPreference>(e =>
        {
            e.ToTable("ReviewUserPreferences");
            e.HasKey(p => p.Login);
            e.Property(p => p.Login).HasMaxLength(200);
            e.Property(p => p.DeckGeneration).HasMaxLength(16);
            e.Property(p => p.SummaryLayout).HasMaxLength(8192);
            e.Property(p => p.PeopleDisplay).HasMaxLength(16);
        });

        model.Entity<ReviewViewerIdentity>(e =>
        {
            e.ToTable("ReviewViewerIdentities");
            e.HasKey(row => new { row.Identity, row.Host });
            e.Property(row => row.Identity).HasMaxLength(200);
            e.Property(row => row.Host).HasMaxLength(32);
            e.Property(row => row.Login).HasMaxLength(200);
        });

        model.Entity<ReviewOutboxEvent>(e =>
        {
            e.HasKey(row => row.Sequence);
            e.HasIndex(row => row.Id).IsUnique();
            e.HasIndex(row => row.Sequence, "IX_ReviewOutboxEvents_Pending")
                .HasFilter("\"PublishedAt\" IS NULL AND \"DeadLetteredAt\" IS NULL");
            e.HasIndex(row => row.PublishedAt).HasFilter("\"PublishedAt\" IS NOT NULL");
            e.HasIndex(row => row.Sequence, "IX_ReviewOutboxEvents_DeadLetters")
                .HasFilter("\"DeadLetteredAt\" IS NOT NULL");
            e.Property(row => row.LastError).HasMaxLength(256);
            e.Property(row => row.Data).HasColumnType("jsonb");
        });

        model.Entity<ReviewSourcePinEvent>(e =>
        {
            e.ToTable("ReviewSourcePinEvents");
            e.HasKey(p => p.Id);
            e.Property(p => p.SourceName).HasMaxLength(200);
            e.Property(p => p.ConfigSha).HasMaxLength(64);
            e.Property(p => p.FromSha).HasMaxLength(64);
            e.Property(p => p.ToSha).HasMaxLength(64);
            e.Property(p => p.Action).HasMaxLength(32);
            e.Property(p => p.Actor).HasMaxLength(200);
            e.Property(p => p.Note).HasMaxLength(2000);
            e.Property(p => p.DraftOrigin).HasMaxLength(16);
            e.Property(p => p.MergeMethod).HasMaxLength(32);
            e.Property(p => p.MergeModel).HasMaxLength(200);
            e.Property(p => p.OldHash).HasMaxLength(64);
            e.Property(p => p.NewHash).HasMaxLength(64);
            e.Property(p => p.PullRequestUrl).HasMaxLength(500);
            e.HasIndex(p => new { p.SourceName, p.At });
        });

        model.Entity<ReviewLayerEvidenceRecord>(e =>
        {
            e.ToTable("ReviewLayerEvidence", table =>
            {
                table.HasCheckConstraint("CK_ReviewLayerEvidence_Version", "\"Version\" >= 0");
                table.HasCheckConstraint("CK_ReviewLayerEvidence_State", "\"State\" BETWEEN 0 AND 8");
                table.HasCheckConstraint("CK_ReviewLayerEvidence_DraftSize", $"octet_length(\"Draft\") <= {ReviewLayerEvidenceRecord.MaxDraftBytes}");
            });
            e.HasKey(row => row.Id);
            e.HasIndex(row => row.ProposalKey).IsUnique();
            e.HasIndex(row => new { row.LastPolledAt, row.Version, row.Id }).HasFilter("\"State\" < 7");
            e.HasIndex(row => new { row.SourceName, row.State });
            e.Property(row => row.ProposalKey).HasMaxLength(64);
            e.Property(row => row.SourceIdentity).HasMaxLength(64);
            e.Property(row => row.SourceName).HasMaxLength(200);
            e.Property(row => row.ConfigSha).HasMaxLength(64);
            e.Property(row => row.FromSha).HasMaxLength(64);
            e.Property(row => row.ToSha).HasMaxLength(64);
            e.Property(row => row.OriginalGate).HasMaxLength(32);
            e.Property(row => row.Suite).HasMaxLength(200);
            e.Property(row => row.RepositoryKey).HasMaxLength(512);
            e.Property(row => row.HeadSha).HasMaxLength(64);
            e.Property(row => row.BaselineEvalId).HasMaxLength(64);
            e.Property(row => row.CandidateEvalId).HasMaxLength(64);
            e.Property(row => row.Outcome).HasMaxLength(32);
            e.Property(row => row.CommentBody).HasMaxLength(ReviewLayerEvidenceRecord.MaxCommentChars);
            e.Property(row => row.CommentId).HasMaxLength(200);
            e.Property(row => row.MergeSha).HasMaxLength(64);
        });

        model.Entity<ReviewPollingCommandClaim>(e =>
        {
            e.ToTable("ReviewPollingCommandClaims");
            e.HasKey(claim => new { claim.RepositoryKey, claim.CommentId });
        });

        model.Entity<ReviewSubject>(e =>
        {
            e.ToTable("ReviewSubjects");
            e.HasKey(s => s.Id);
            e.Property(s => s.Host).HasConversion<string>().HasMaxLength(32);
            e.Property(s => s.Repo).HasMaxLength(256);
            e.HasIndex(s => s.ProviderRepositoryKey);
            e.Property(s => s.Title).HasMaxLength(1000);
            e.Property(s => s.Url).HasMaxLength(2000);
            e.Property(s => s.AuthorLogin).HasMaxLength(200);
            e.Property(s => s.AuthorDisplayName).HasMaxLength(200);
            e.Property(s => s.AuthorResolvedBy).HasMaxLength(200);
            e.Property(s => s.AuthorResolutionJson).HasColumnType("jsonb");
            e.Property(s => s.OpenedByLogin).HasMaxLength(200);
            e.Property(s => s.BaseRef).HasMaxLength(500);
            e.Property(s => s.HeadRef).HasMaxLength(500);
            e.Property(s => s.BaseSha).HasMaxLength(64);
            e.Property(s => s.HeadSha).HasMaxLength(64);
            e.HasIndex(s => new { s.Host, s.Repo, s.PrNumber });
        });

        model.Entity<ReviewRun>(e =>
        {
            e.ToTable("ReviewRuns");
            e.HasKey(r => r.Id);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(r => r.Stage).HasConversion<string>().HasMaxLength(32);
            e.Property(r => r.WaitingOn).HasConversion<string>().HasMaxLength(32);
            e.Property(r => r.CostUsd).HasPrecision(18, 6);
            e.Property(r => r.WorkflowName).HasMaxLength(200);
            e.Property(r => r.WorkflowHash).HasMaxLength(64);
            e.Property(r => r.BaseTipSha).HasMaxLength(64);
            e.Property(r => r.BehindHeadSha).HasMaxLength(64).HasColumnName("behind_head_sha");
            e.Property(r => r.BehindSince).HasColumnName("behind_since");
            e.Property(r => r.BehindCommits).HasColumnName("behind_commits");
            e.Property(r => r.PendingRoundHead).HasMaxLength(64).HasColumnName("pending_round_head");
            e.Property(r => r.PendingRoundDueAt).HasColumnName("pending_round_due_at");
            e.Property(r => r.PendingRoundMaxDueAt).HasColumnName("pending_round_max_due_at");
            e.Property(r => r.PendingRoundDebounceSeconds).HasColumnName("pending_round_debounce_seconds");
            e.Property(r => r.PendingRoundFirstPushAt).HasColumnName("pending_round_first_push_at");
            e.Property(r => r.PendingRoundLastPushAt).HasColumnName("pending_round_last_push_at");
            e.Property(r => r.PendingRoundLastPushBy).HasMaxLength(100).HasColumnName("pending_round_last_push_by");
            e.Property(r => r.PendingRoundPushes).HasColumnName("pending_round_pushes");
            e.HasIndex(r => r.PendingRoundDueAt).HasFilter("pending_round_due_at IS NOT NULL");
            e.Property(r => r.BehindNoticeCommentId).HasMaxLength(100);
            e.Property(r => r.CliProfile).HasMaxLength(64);
            e.Property(r => r.ModelCache).HasMaxLength(16);
            e.Property(r => r.EngineVersion).HasMaxLength(32);
            e.Property(r => r.CredentialProfile).HasMaxLength(64);
            e.Property(r => r.StartedBy).HasMaxLength(200);
            e.Property(r => r.PolicyHash).HasMaxLength(64);
            e.Property(r => r.EffectivePolicy).HasColumnType("jsonb");
            // GitHub #165: eval labels and the run's own non-policy layers.
            e.Property(r => r.EvalId).HasMaxLength(32);
            e.Property(r => r.EvalSuite).HasMaxLength(64);
            e.Property(r => r.EvalCase).HasMaxLength(64);
            e.Property(r => r.EvalVariant).HasMaxLength(64);
            e.Property(r => r.RunOverrides).HasColumnType("jsonb");
            // GitHub #206: the eval case's text as the eval started, and its hash.
            e.Property(r => r.EvalCaseSnapshot).HasColumnType("text");
            e.Property(r => r.EvalCaseHash).HasMaxLength(64);
            // GitHub #174: the layer bundles the run read.
            e.Property(r => r.ConfigBundles).HasColumnType("jsonb");
            e.HasIndex(r => r.EvalId);
            e.HasIndex(r => new { r.EvalSuite, r.EvalVariant });
            e.HasOne(r => r.Subject).WithMany().HasForeignKey(r => r.SubjectId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(r => r.Iterations).WithOne().HasForeignKey(i => i.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ReviewWorkflowRevision>().WithMany().HasForeignKey(r => r.WorkflowRevisionId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(r => r.Nodes).WithOne().HasForeignKey(n => n.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Findings).WithOne().HasForeignKey(f => f.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Gates).WithOne().HasForeignKey(g => g.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => r.SubjectId);
            e.HasIndex(r => new { r.Status, r.UpdatedAt });
            // GH-56: one open run per pull request; only Closed releases it (D-7).
            e.HasIndex(r => new { r.GitHubRepositoryKey, r.GitHubPrNumber }).IsUnique()
                .HasDatabaseName(OpenReviewRunIndex)
                .HasFilter("\"Status\" <> 'Closed' AND \"GitHubRepositoryKey\" IS NOT NULL");
        });

        model.Entity<ReviewVerifyPayment>(e =>
        {
            e.ToTable("ReviewVerifyPayments");
            e.HasKey(p => p.AttemptId);
            e.Property(p => p.AttemptId).ValueGeneratedNever();
            e.Property(p => p.CostUsd).HasColumnType("numeric");
            e.Property(p => p.ThroughUsd).HasColumnType("numeric");
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.RunId, p.ExecutionId, p.ThroughUsd });
        });

        model.Entity<ReviewNodeExecution>(e =>
        {
            e.ToTable("ReviewNodeExecutions");
            e.HasKey(n => n.Id);
            e.Property(n => n.NodeId).HasMaxLength(200);
            e.Property(n => n.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(n => n.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(n => n.Transport).HasConversion<string>().HasMaxLength(32);
            e.Property(n => n.Provider).HasMaxLength(200);
            e.Property(n => n.Model).HasMaxLength(200);
            e.Property(n => n.CostUsd).HasPrecision(18, 6);
            e.Property(n => n.CostBasis).HasMaxLength(32);
            e.Property(n => n.CostSource).HasMaxLength(16);
            e.Property(n => n.CostTable).HasMaxLength(64);
            e.Property(n => n.CredentialProfile).HasMaxLength(64);
            e.Property(n => n.CredentialFingerprint).HasMaxLength(256);
            e.Property(n => n.CliName).HasMaxLength(64);
            e.Property(n => n.CliVersion).HasMaxLength(100);
            e.Property(n => n.CacheStatus).HasMaxLength(16);
            e.Property(n => n.CacheKey).HasMaxLength(64);
            e.Property(n => n.CacheSavedUsd).HasPrecision(18, 6);
            e.Property(n => n.InputsHash).HasMaxLength(64);
            e.Property(n => n.ItemKey).HasMaxLength(200);
            e.Property(n => n.Outcome).HasMaxLength(100);
            e.Property(n => n.OutputJson).HasColumnType("jsonb");
            e.HasIndex(n => new { n.RunId, n.Iteration });
            // GitHub #157: a profile's spend in its cap window.
            e.HasIndex(n => new { n.CredentialProfile, n.CompletedAt });
        });

        // GitHub #118: the content-addressed model-call cache; one row per key, pruned by TTL, epoch and size cap.
        model.Entity<ReviewModelCacheEntry>(e =>
        {
            e.ToTable("ReviewModelCacheEntries");
            e.HasKey(c => c.Id);
            e.Property(c => c.Key).HasMaxLength(64);
            e.HasIndex(c => c.Key).IsUnique();
            e.Property(c => c.Kind).HasMaxLength(16);
            e.Property(c => c.Epoch).HasMaxLength(64);
            e.Property(c => c.Provider).HasMaxLength(200);
            e.Property(c => c.Model).HasMaxLength(200);
            e.Property(c => c.Transport).HasMaxLength(32);
            e.Property(c => c.CostUsd).HasPrecision(18, 6);
            e.Property(c => c.CostBasis).HasMaxLength(32);
            e.Property(c => c.CliName).HasMaxLength(64);
            e.Property(c => c.CliVersion).HasMaxLength(100);
            e.HasIndex(c => c.LastUsedAt);
        });

        model.Entity<ReviewAgentAnswer>(e =>
        {
            e.ToTable("ReviewAgentAnswers");
            e.HasKey(a => a.Handle);
            e.Property(a => a.Handle).HasMaxLength(64);
            e.Property(a => a.GroupKey).HasMaxLength(200);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(a => a.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => a.CreatedAt);
        });

        model.Entity<ReviewContextPack>(e =>
        {
            e.ToTable("ReviewContextPacks");
            e.HasKey(p => p.Id);
            e.Property(p => p.GroupKey).HasMaxLength(200);
            e.Property(p => p.Hash).HasMaxLength(64);
            e.Property(p => p.PrefixHash).HasMaxLength(64);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.RunId, p.Iteration, p.GroupKey }).IsUnique();
        });

        model.Entity<ReviewPackLedgerEntry>(e =>
        {
            e.ToTable("ReviewPackLedgerEntries");
            e.HasKey(l => l.Id);
            e.Property(l => l.Path).HasMaxLength(1000);
            e.Property(l => l.Source).HasMaxLength(64);
            e.Property(l => l.Reason).HasMaxLength(1000);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(l => l.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(l => new { l.RunId, l.Iteration });
        });

        model.Entity<ReviewContextRead>(e =>
        {
            e.ToTable("ReviewContextReads");
            e.HasKey(r => r.Id);
            e.Property(r => r.Repo).HasMaxLength(256);
            e.Property(r => r.GroupKey).HasMaxLength(200);
            e.Property(r => r.Path).HasMaxLength(1000);
            e.Property(r => r.PlanDecision).HasMaxLength(16);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(r => r.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.RunId, r.Iteration });
            e.HasIndex(r => new { r.Repo, r.CreatedAt });
        });

        model.Entity<ReviewCapNotice>(e =>
        {
            e.ToTable("ReviewCapNotices");
            e.HasKey(n => n.Id);
            e.Property(n => n.CapKind).HasMaxLength(32);
            e.Property(n => n.Scope).HasMaxLength(16);
            e.Property(n => n.Key).HasMaxLength(256);
            e.Property(n => n.Label).HasMaxLength(256);
            e.Property(n => n.Event).HasMaxLength(16);
            e.Property(n => n.Threshold).HasMaxLength(32);
            e.Property(n => n.Window).HasMaxLength(16);
            e.Property(n => n.Limit).HasPrecision(18, 6);
            e.Property(n => n.Used).HasPrecision(18, 6);
            e.Property(n => n.FirstRepo).HasMaxLength(256);
            // One open notice per cap, window, event and threshold: an event goes out once, and a restart does not repeat it.
            e.HasIndex(n => new { n.CapKind, n.Scope, n.Key, n.Window, n.Event, n.Threshold }).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
            e.HasIndex(n => n.ClosedAt);
        });

        model.Entity<ReviewContextLookup>(e =>
        {
            e.ToTable("ReviewContextLookups");
            e.HasKey(r => r.Id);
            e.Property(r => r.Repo).HasMaxLength(256);
            e.Property(r => r.GroupKey).HasMaxLength(200);
            e.Property(r => r.Tool).HasMaxLength(16);
            e.Property(r => r.Path).HasMaxLength(1000);
            e.Property(r => r.SearchPath).HasMaxLength(1000);
            e.Property(r => r.Pattern).HasMaxLength(500);
            e.Property(r => r.Glob).HasMaxLength(300);
            e.Property(r => r.Kind).HasMaxLength(16);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(r => r.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.RunId, r.Iteration });
            e.HasIndex(r => new { r.Repo, r.CreatedAt });
        });

        model.Entity<ReviewContextMapPin>(e =>
        {
            e.ToTable("ReviewContextMapPins");
            e.HasKey(p => p.Id);
            e.Property(p => p.Repo).HasMaxLength(256);
            e.Property(p => p.Kind).HasMaxLength(16);
            e.Property(p => p.Key).HasMaxLength(1000);
            e.Property(p => p.Action).HasMaxLength(16);
            e.Property(p => p.SetBy).HasMaxLength(200);
            e.HasIndex(p => new { p.Repo, p.Kind, p.Key }).IsUnique();
        });

        model.Entity<ReviewContextPrefetch>(e =>
        {
            e.ToTable("ReviewContextPrefetches");
            e.HasKey(p => p.Id);
            e.Property(p => p.Repo).HasMaxLength(256);
            e.Property(p => p.GroupKey).HasMaxLength(200);
            e.Property(p => p.Path).HasMaxLength(1000);
            e.Property(p => p.Placement).HasMaxLength(16);
            e.Property(p => p.Decision).HasMaxLength(16);
            e.Property(p => p.By).HasMaxLength(16);
            e.Property(p => p.Reason).HasMaxLength(1000);
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.RunId, p.Iteration });
            e.HasIndex(p => new { p.Repo, p.CreatedAt });
        });

        model.Entity<ReviewFinding>(e =>
        {
            e.ToTable("ReviewFindings");
            e.HasKey(f => f.Id);
            e.Property(f => f.Key).HasMaxLength(32);
            e.Property(f => f.CheckId).HasMaxLength(100);
            e.Property(f => f.Severity).HasConversion<string>().HasMaxLength(32);
            e.Property(f => f.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(f => f.SyncState).HasConversion<string>().HasMaxLength(32);
            e.Property(f => f.FilePath).HasMaxLength(1000);
            e.Property(f => f.Title).HasMaxLength(1000);
            e.Property(f => f.Remaining).HasMaxLength(1000);
            e.Property(f => f.ExternalThreadUrl).HasMaxLength(2000);
            e.Property(f => f.ExternalCommentId).HasMaxLength(100);
            e.Property(f => f.ExternalThreadId).HasMaxLength(200);
            e.Property(f => f.PlacedBy).HasMaxLength(16);
            e.Property(f => f.Placement).HasMaxLength(16);
            // CARD-2184 (GitHub #93): the proxy host of a finding anchored outside the diff.
            e.Property(f => f.HostAnchorJson).HasColumnType("jsonb");
            e.Property(f => f.ReactionsJson).HasColumnType("jsonb");
            e.HasMany(f => f.Events).WithOne().HasForeignKey(ev => ev.FindingId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(f => new { f.RunId, f.Key }).IsUnique();
            e.HasIndex(f => new { f.RunId, f.Status });
        });

        model.Entity<ReviewFindingEvent>(e =>
        {
            e.ToTable("ReviewFindingEvents");
            e.HasKey(ev => ev.Id);
            e.Property(ev => ev.Action).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.ReasonCategory).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.Scope).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.SyncState).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.ActorLogin).HasMaxLength(200);
            e.Property(ev => ev.ActorDisplayName).HasMaxLength(200);
            // GitHub #190: the reply classification.
            e.Property(ev => ev.Intent).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.IntentSource).HasMaxLength(32);
            e.Property(ev => ev.Instruction).HasMaxLength(4000);
            e.Property(ev => ev.InstructionScope).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.InstructionPath).HasMaxLength(1000);
            e.Property(ev => ev.IntentPick).HasConversion<string>().HasMaxLength(32);
            e.Property(ev => ev.IntentNote).HasMaxLength(1000);
            e.Property(ev => ev.RequestedFrom).HasMaxLength(200);
            // GitHub #388: the option set, and both readings of a reply held against the bar.
            e.Property(ev => ev.IntentOptionSet).HasMaxLength(16);
            e.Property(ev => ev.IntentOption).HasMaxLength(64);
            e.Property(ev => ev.IntentJudgementJson).HasColumnType("jsonb");
            e.Property(ev => ev.SyncFailedOperation).HasMaxLength(16);
            e.Property(ev => ev.SyncErrorKind).HasMaxLength(32);
            e.Property(ev => ev.SyncError).HasMaxLength(1000);
            e.HasIndex(ev => new { ev.FindingId, ev.CreatedAt });
        });

        model.Entity<ReviewLearnSignal>(e =>
        {
            e.ToTable("ReviewLearnSignals");
            e.HasKey(s => s.Id);
            e.Property(s => s.Kind).HasMaxLength(32);
            e.Property(s => s.FindingKey).HasMaxLength(32);
            e.Property(s => s.Repo).HasMaxLength(256);
            e.Property(s => s.CheckId).HasMaxLength(100);
            e.Property(s => s.Outcome).HasConversion<string>().HasMaxLength(32);
            e.Property(s => s.Instruction).HasMaxLength(4000);
            e.Property(s => s.Scope).HasConversion<string>().HasMaxLength(32);
            e.Property(s => s.ScopePath).HasMaxLength(1000);
            e.Property(s => s.SourceUrl).HasMaxLength(2000);
            e.Property(s => s.SourceCommentId).HasMaxLength(100);
            e.Property(s => s.ActorLogin).HasMaxLength(200);
            e.Property(s => s.Classifier).HasMaxLength(32);
            e.Property(s => s.Chain).HasMaxLength(100);
            e.Property(s => s.Provider).HasMaxLength(100);
            e.Property(s => s.Model).HasMaxLength(200);
            e.Property(s => s.ModelOutcome).HasConversion<string>().HasMaxLength(32);
            e.Property(s => s.OptionSet).HasMaxLength(16);
            e.Property(s => s.Option).HasMaxLength(64);
            e.Property(s => s.JudgementJson).HasColumnType("jsonb");
            e.HasOne<ReviewRun>().WithMany().HasForeignKey(s => s.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.FindingId, s.CreatedAt });
            e.HasIndex(s => new { s.Repo, s.CreatedAt });
            e.HasIndex(s => s.RunId);
        });

        model.Entity<ReviewGate>(e =>
        {
            e.ToTable("ReviewGates");
            e.HasKey(g => g.Id);
            e.Property(g => g.Kind).HasConversion<string>().HasMaxLength(32);
            e.Property(g => g.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(g => g.Decision).HasConversion<string>().HasMaxLength(32);
            e.Property(g => g.NodeId).HasMaxLength(200);
            e.Property(g => g.TeamKey).HasMaxLength(200);
            e.Property(g => g.AssigneeLogin).HasMaxLength(200);
            e.Property(g => g.AssigneeDisplayName).HasMaxLength(200);
            e.HasMany(g => g.Passes).WithOne().HasForeignKey(p => p.GateId).OnDelete(DeleteBehavior.Cascade);
            e.Property(g => g.DecidedBy).HasMaxLength(200);
            e.Property(g => g.UndoneBy).HasMaxLength(200);
            e.Property(g => g.ReasonDetailsJson).HasColumnType("jsonb");
            e.Property(g => g.HostApprovalJson).HasColumnType("jsonb");
            e.Property(g => g.EarlierApprovalJson).HasColumnType("jsonb");
            e.HasIndex(g => new { g.Status, g.OpenedAt });
            e.HasIndex(g => g.RunId);
        });

        model.Entity<ReviewGatePass>(e =>
        {
            e.ToTable("ReviewGatePasses");
            e.HasKey(p => p.Id);
            e.Property(p => p.Login).HasMaxLength(200);
            e.Property(p => p.Reason).HasMaxLength(2000);
            e.HasIndex(p => new { p.GateId, p.At });
        });

        model.Entity<ReviewIteration>(e =>
        {
            e.ToTable("ReviewIterations");
            e.HasKey(i => i.Id);
            e.Property(i => i.Trigger).HasMaxLength(64);
            e.Property(i => i.BaseSha).HasMaxLength(64);
            e.Property(i => i.HeadSha).HasMaxLength(64);
            e.HasIndex(i => new { i.RunId, i.Iteration }).IsUnique();
        });

        model.Entity<ReviewWorkflowRevision>(e =>
        {
            e.ToTable("ReviewWorkflowRevisions");
            e.HasKey(w => w.Id);
            e.Property(w => w.Name).HasMaxLength(200);
            e.Property(w => w.Hash).HasMaxLength(64);
            e.Property(w => w.GraphJson).HasColumnType("jsonb");
            e.Property(w => w.Scope).HasConversion<string>().HasMaxLength(32);
            e.Property(w => w.RepositoryKey).HasMaxLength(500);
            e.Property(w => w.Note).HasMaxLength(2000);
            e.Property(w => w.AuthorLogin).HasMaxLength(200);
            // GH-62 D-6: equal content saved twice keeps two revisions; the embedded seed stays convergent.
            e.HasIndex(w => w.Hash).IsUnique().HasFilter("\"Scope\" IS NULL");
            e.HasIndex(w => new { w.Scope, w.RepositoryKey, w.CreatedAt });
        });
    }
}
