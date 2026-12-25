using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class AgentTaskLandApprovalRequestTests
{
    [Test]
    public async Task C2605_AdmitsOnlySettledOwnerHelper()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var seed = CreateContext(schema);
        var card = await SeedCardAsync(seed);
        foreach (var variant in new[] { "valid", "parent", "shared", "manual", "mode", "owner branch", "target branch",
                     "target", "no card", "card", "project", "repair", "snapshot", "repository", "Queued", "Dispatched",
                     "Working", "Blocked", "Canceled", "pending", "sibling", "owner role", "Code" })
            await CheckAdmissionAsync(schema, card, variant, authority: true);
    }

    [Test]
    public async Task C2605_BindsCleanReviewToHelperMerge()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var seed = CreateContext(schema);
        var card = await SeedCardAsync(seed);
        foreach (var variant in new[] { "parent sha", "subject", "ref", "evidence repository", "round", "scope",
                     "missing scope", "false", "null", "missing", "ordinary false", "valid" })
            await CheckAdmissionAsync(schema, card, variant, authority: false);
    }

    private static async Task CheckAdmissionAsync(IsolatedTestSchema schema, Guid card, string variant, bool authority)
    {
        await using var db = CreateContext(schema);
        var owner = await SeedSucceededWorktreeAsync(db, card);
        owner.ProjectId = await db.Cards.Where(c => c.Id == card).Select(c => c.Board.ProjectId).SingleAsync();
        owner.MergeTargetRef = "master";
        await db.SaveChangesAsync();
        var clock = Frozen(DateTime.UtcNow);
        Guid? oldId = null;
        if (authority)
        {
            var prior = await CreateLand(db, new(), clock).RequestAsync(owner.Id, new(ExpectedSourceSha: ShaA), default);
            oldId = prior.RequestId;
            await SeedConflictAsync(db, owner, prior.RequestId);
        }
        var helper = await SeedSucceededWorktreeAsync(db, card, variant == "snapshot" ? owner.ActiveLandingId : null);
        helper.ProjectId = owner.ProjectId;
        helper.WorktreePath += "-helper";
        helper.Role = AgentTaskRole.Merge;
        helper.ParentTaskId = owner.Id;
        helper.MergeTargetRef = "refs/heads/master";
        helper.WorktreeBaseSha = helper.WorktreeBaseRequestedRef = ShaB;
        helper.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
        AgentTask? sibling = null;
        switch (variant)
        {
            case "parent": helper.ParentTaskId = (await SeedSucceededWorktreeAsync(db, card)).Id; break;
            case "shared": helper.Workspace = WorkspaceMode.Shared; break;
            case "manual": helper.WorktreeBaseRequestedRef = null; break;
            case "mode": helper.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Auto; break;
            case "owner branch": helper.WorktreeBranch = FullRef(owner.WorktreeBranch); break;
            case "target branch": helper.WorktreeBranch = "master"; break;
            case "target": helper.MergeTargetRef = "rc/other"; break;
            case "no card": helper.CardId = null; break;
            case "card": helper.CardId = await SeedCardAsync(db); break;
            case "project":
                var other = await SeedCardAsync(db);
                helper.ProjectId = await db.Cards.Where(c => c.Id == other).Select(c => c.Board.ProjectId).SingleAsync();
                break;
            case "repair": helper.RepairSourceTaskId = owner.Id; break;
            case "repository": helper.RepoPath += "-foreign"; break;
            case "Queued" or "Dispatched" or "Working" or "Blocked" or "Canceled":
                helper.Status = Enum.Parse<AgentTaskStatus>(variant);
                break;
            case "pending":
                await db.SaveChangesAsync();
                await CreateLand(db, new(), clock).RequestAsync(helper.Id, new(ExpectedSourceSha: ShaC), default);
                break;
            case "sibling":
                sibling = await SeedSucceededWorktreeAsync(db, card);
                sibling.Role = AgentTaskRole.Merge;
                sibling.ParentTaskId = owner.Id;
                sibling.Status = AgentTaskStatus.Dispatched;
                sibling.AgentSessionId = Guid.NewGuid();
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sibling.AgentSessionId.Value, Status = SessionStatus.Running, DefinitionName = "merge",
                    Cwd = owner.WorktreePath!, CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow,
                    LastSeenAt = DateTime.UtcNow,
                });
                break;
            case "owner role": owner.Role = AgentTaskRole.Merge; break;
            case "Code": helper.Role = AgentTaskRole.Code; helper.ParentTaskId = null; break;
        }

        var ordinary = variant == "ordinary false";
        var evidence = await SeedReviewAsync(db, ordinary ? owner : helper, variant == "parent sha" ? ShaA : ShaC,
            sourceRef: variant == "ref" ? "refs/heads/other" : null,
            repository: variant == "evidence repository" ? "C:/other" : null,
            reviewedSourceClean: variant == "null" ? null : variant != "false" && !ordinary);
        if (variant == "subject") evidence.SubjectTaskId = owner.Id;
        evidence.CommissionedRound = variant == "round" ? VerificationRound.Interim : VerificationRound.Final;
        evidence.OrdinaryScopeCompleted = variant switch
        {
            "scope" => VerificationScope.Interim,
            "missing scope" => null,
            _ => VerificationScope.Full,
        };
        await db.SaveChangesAsync();
        var expected = variant switch
        {
            "valid" or "Code" => "queued",
            "repository" => "adopt_source_foreign_repository",
            "Queued" or "Dispatched" or "Working" or "Blocked" or "Canceled" => "adopt_source_not_settled",
            "pending" => "adopt_source_landing",
            "sibling" => "merge_helper_active",
            "owner role" => "recovery_owner_invalid",
            "parent sha" => "review_evidence_sha_mismatch",
            "subject" => "review_evidence_subject_mismatch",
            "ref" => "review_evidence_ref_mismatch",
            "evidence repository" => "review_evidence_repository_mismatch",
            "round" or "scope" or "missing scope" => "review_verification_scope_ineligible",
            "false" or "null" or "ordinary false" => "review_evidence_source_not_clean",
            "missing" => "recovery_review_required",
            _ => "adopt_source_invalid",
        };

        var queue = new AgentTaskLandQueue();
        var body = new LandAgentTaskRequest(ExpectedSourceSha: ShaC,
            ReviewEvidenceId: variant == "missing" ? null : evidence.Id, AdoptFromTaskId: ordinary ? null : helper.Id);
        LandRequestResult? result = null;
        ConflictException? error = null;
        await using (var post = CreateContext(schema))
        {
            try { result = await CreateLand(post, queue, clock).RequestAsync(owner.Id, body, default); }
            catch (ConflictException ex) { error = ex; }
        }
        (result?.Status ?? error?.Code).ShouldBe(expected, variant);
        await using var check = CreateContext(schema);
        var requests = await check.AgentTaskLandRequests.Where(r => r.TaskId == owner.Id).ToListAsync();
        var current = (await check.AgentTasks.SingleAsync(t => t.Id == owner.Id)).CurrentLandRequestId;
        if (expected == "queued")
        {
            var saved = requests.Single(r => r.IsPending);
            saved.Id.ShouldBe(result!.RequestId, variant);
            current.ShouldBe(saved.Id, variant);
            saved.ApprovalKind.ShouldBe(LandApprovalKind.ReviewEvidence, variant);
            saved.ReviewEvidenceId.ShouldBe(evidence.Id, variant);
            saved.ExpectedSourceSha.ShouldBe(ShaC, variant);
            saved.RecoverySourceTaskId.ShouldBe(helper.Id, variant);
            saved.RecoverySourceFullRef.ShouldBe(FullRef(helper.WorktreeBranch), variant);
            saved.RecoveryStartBaseSha.ShouldBe(ShaB, variant);
            queue.Capture(DateTime.UtcNow).Waiting.Single().RequestId.ShouldBe(saved.Id, variant);
            return;
        }

        queue.PendingCount.ShouldBe(0, variant);
        requests.Count.ShouldBe(authority ? 1 : 0, variant);
        current.ShouldBe(oldId, variant);
        if (authority)
        {
            requests.Single().State.ShouldBe(LandRequestState.NeedsResolution, variant);
            requests.Single().IsPending.ShouldBeTrue(variant);
            requests.Single().TerminalEventId.ShouldBeNull(variant);
            (await check.AgentTasks.SingleAsync(t => t.Id == helper.Id)).Status.ShouldBe(helper.Status, variant);
            if (sibling is not null)
                (await check.AgentTasks.SingleAsync(t => t.Id == sibling.Id)).Status.ShouldBe(AgentTaskStatus.Dispatched, variant);
        }
        if (variant == "subject")
        {
            error!.Message.ShouldContain("same-card");
            error.Message.ShouldContain(helper.Id.ToString("D"));
            error.Message.ShouldContain(FullRef(helper.WorktreeBranch));
            error.Message.ShouldContain(ShaC);
            error.Message.ShouldContain("--from-task");
            error.Message.ShouldNotContain("--review-subject");
        }
        if (expected == "review_evidence_source_not_clean")
        {
            error!.Message.ShouldContain(ShaC, customMessage: variant);
            error.Message.ShouldContain("parent receipts", customMessage: variant);
        }
    }

    internal static async Task SeedConflictAsync(AppDbContext db, AgentTask owner, Guid requestId)
    {
        var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
        var op = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, SchemaVersion = 3, ApprovalLandRequestId = old.Id,
            Phase = LandPhase.Refused, LastReason = "rebase_conflict", RepositoryPath = owner.RepoPath!,
            WorktreePath = owner.WorktreePath!, SourceFullRef = FullRef(owner.WorktreeBranch),
            OriginalSourceSha = old.ExpectedSourceSha!, TargetFullRef = "refs/heads/master",
            DestinationFullRef = "refs/heads/master", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.AgentTaskLandings.Add(op);
        old.State = LandRequestState.NeedsResolution;
        old.LandingOperationId = owner.ActiveLandingId = op.Id;
        owner.Status = AgentTaskStatus.Blocked;
        await db.SaveChangesAsync();
    }

    private static readonly string ShaA = new('a', 40);
    private static readonly string ShaB = new('b', 40);
    private static readonly string ShaC = new('c', 40);

    [Test]
    public async Task C488_FreshApprovalRequired()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var error = await Should.ThrowAsync<ValidationException>(
            () => land.RequestAsync(task.Id, new LandAgentTaskRequest(), CancellationToken.None));
        error.Code.ShouldBe("expected_source_sha_required");
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == task.Id)).ShouldBe(0);
    }

    [Test]
    public async Task C488_FullOidRequired()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var error = await Should.ThrowAsync<ValidationException>(
            () => land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: "deadbee"), CancellationToken.None));
        error.Code.ShouldBe("expected_source_sha_invalid");
        (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C488_ApprovalAdmissionMatrix()
    {
        await C488_FreshApprovalRequired();
        await C488_FullOidRequired();
        await C488_CallerShaWithoutReviewIsValid();
    }

    [Test]
    public async Task C488_CallerShaWithoutReviewIsValid()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var result = await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None);
        result.Status.ShouldBe("queued");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == result.RequestId)).ExpectedSourceSha.ShouldBe(ShaB);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == result.RequestId)).ReviewEvidenceId.ShouldBeNull();
    }

    [Test]
    public async Task C488_EvidenceShaMatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var evidence = await SeedReviewAsync(db, task, ShaB);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaC, ReviewEvidenceId: evidence.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_sha_mismatch");
        error.Message.ShouldContain(evidence.Id.ToString("D"));
        error.Message.ShouldContain(DelegationReportFormatter.Short(task.Id));
        error.Message.ShouldContain(FullRef(task.WorktreeBranch));
        error.Message.ShouldContain(ShaB);
        error.Message.ShouldContain(ShaC);
        (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C488_EvidenceSubjectMatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var card = await SeedCardAsync(db);
        var owner = await SeedSucceededWorktreeAsync(db, card);
        var other = await SeedSucceededWorktreeAsync(db, card);
        var evidence = await SeedReviewAsync(db, other, ShaB);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(owner.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: evidence.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_subject_mismatch");
        error.Message.ShouldContain(evidence.Id.ToString("D"));
        error.Message.ShouldContain(DelegationReportFormatter.Short(other.Id));
        error.Message.ShouldContain(DelegationReportFormatter.Short(owner.Id));
        error.Message.ShouldContain(FullRef(other.WorktreeBranch));
        error.Message.ShouldContain(FullRef(owner.WorktreeBranch));
        error.Message.ShouldContain("Land " + DelegationReportFormatter.Short(other.Id));
        error.Message.ShouldContain("--from-task " + DelegationReportFormatter.Short(other.Id));
        (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C488_EvidenceRefMatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var evidence = await SeedReviewAsync(db, task, ShaB, sourceRef: "refs/heads/other");
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: evidence.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_ref_mismatch");
        error.Message.ShouldContain(evidence.Id.ToString("D"));
        error.Message.ShouldContain("refs/heads/other");
        error.Message.ShouldContain(FullRef(task.WorktreeBranch));
        error.Message.ShouldContain(ShaB);
    }

    [Test]
    public async Task C788_AdoptionSubjectMismatchNamesSourceAndFlag()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var card = await SeedCardAsync(db);
        var owner = await SeedSucceededWorktreeAsync(db, card);
        var source = await SeedSucceededWorktreeAsync(db, card);
        var evidence = await SeedReviewAsync(db, owner, ShaB);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(owner.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: evidence.Id,
                AdoptFromTaskId: source.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_subject_mismatch");
        error.Message.ShouldContain("required AdoptionSource subjectTaskId=" + DelegationReportFormatter.Short(source.Id));
        error.Message.ShouldContain("--from-task " + DelegationReportFormatter.Short(source.Id));
        error.Message.ShouldContain(FullRef(source.WorktreeBranch));
        error.Message.ShouldContain(FullRef(owner.WorktreeBranch));
    }

    [Test]
    public async Task C1180_RepairSourceAdoptionNamesTheCarrierRoute()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var cardId = await SeedCardAsync(db);
        var projectId = await db.Cards.Where(c => c.Id == cardId)
            .Select(c => c.Board.ProjectId)
            .SingleAsync();
        var owner = await SeedSucceededWorktreeAsync(db, cardId);
        var source = await SeedSucceededWorktreeAsync(db, cardId);
        owner.ProjectId = projectId;
        source.ProjectId = projectId;
        source.RepairSourceTaskId = owner.Id;
        await db.SaveChangesAsync();

        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(owner.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: Guid.NewGuid(),
                AdoptFromTaskId: source.Id), CancellationToken.None));

        error.StatusCode.ShouldBe(409);
        error.Code.ShouldBe("adopt_source_invalid");
        error.Message.ShouldContain("RepairSourceTaskId");
        error.Message.ShouldContain("can never be an adoption source");
        error.Message.ShouldContain("--start-ref");
        error.Message.ShouldContain("no --repair-source");
        error.Message.ShouldContain("at least one commit");
        error.Message.ShouldContain("--from-task");
        (await db.AgentTaskLandRequests.CountAsync()).ShouldBe(0);
    }

    [Test]
    public async Task C788_OwnerMismatchNamesSiblingAndAdoptionShape()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var card = await SeedCardAsync(db);
        var owner = await SeedSucceededWorktreeAsync(db, card);
        var sibling = await SeedSucceededWorktreeAsync(db, card);
        var evidence = await SeedReviewAsync(db, sibling, ShaB);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(owner.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: evidence.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_subject_mismatch");
        error.Message.ShouldContain("Land " + DelegationReportFormatter.Short(sibling.Id) + " directly");
        error.Message.ShouldContain("adopt it with land " + DelegationReportFormatter.Short(owner.Id));
        error.Message.ShouldContain("--from-task " + DelegationReportFormatter.Short(sibling.Id));
    }

    [Test]
    public async Task C488_EvidenceRepositoryMatches()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var evidence = await SeedReviewAsync(db, task, ShaB, repository: "C:/other/repo");
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: evidence.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_repository_mismatch");
    }

    [Test]
    public async Task C488_EvidenceVerdictEligible()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var found = await SeedReviewAsync(db, task, ShaB, outcome: StageOutcomeKind.Found);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: found.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_ineligible");
    }

    [Test]
    public async Task C488_SupersededEvidenceRefuses()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var first = await SeedReviewAsync(db, task, ShaB);
        db.StageOutcomes.Add(new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Orchestrator, SubjectTaskId = task.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = ShaC, ReviewedSourceRef = FullRef(task.WorktreeBranch),
            ReviewedRepositoryPath = task.RepoPath, SupersedesId = first.Id, RecordedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB, ReviewEvidenceId: first.Id), CancellationToken.None));
        error.Code.ShouldBe("review_evidence_superseded");
    }

    [Test]
    public async Task C488_PendingExpectedShaImmutable()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var first = await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaA), CancellationToken.None);
        queue.Release(task.Id);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None));
        error.Code.ShouldBe("land_request_identity_conflict");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).ExpectedSourceSha.ShouldBe(ShaA);
    }

    [Test]
    public async Task C488_PendingEvidenceImmutable()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var evidence = await SeedReviewAsync(db, task, ShaA);
        var other = await SeedReviewAsync(db, task, ShaA);
        var first = await land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaA, ReviewEvidenceId: evidence.Id), CancellationToken.None);
        queue.Release(task.Id);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaA, ReviewEvidenceId: other.Id), CancellationToken.None));
        error.Code.ShouldBe("land_request_identity_conflict");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).ReviewEvidenceId.ShouldBe(evidence.Id);
    }

    [Test]
    public async Task C488_PendingFilterImmutable()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var first = await land.RequestAsync(task.Id, new LandAgentTaskRequest("keep", ShaA), CancellationToken.None);
        queue.Release(task.Id);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest("changed", ShaA), CancellationToken.None));
        error.Code.ShouldBe("land_request_identity_conflict");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).VerifyFilter.ShouldBe("keep");
    }

    [Test]
    public async Task C488_PendingAgeAndIdentityPreserved()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var clock = Frozen(DateTime.UtcNow);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db);
        var first = await land.RequestAsync(task.Id, new LandAgentTaskRequest("keep", ShaA), CancellationToken.None);
        queue.Release(task.Id);
        clock.Advance(TimeSpan.FromHours(1));
        var again = await land.RequestAsync(task.Id, new LandAgentTaskRequest("keep", ShaA), CancellationToken.None);
        again.RequestId.ShouldBe(first.RequestId);
        var stored = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
        stored.RequestedAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddHours(-1));
        stored.Attempt.ShouldBe(0);
    }

    [Test]
    public async Task C488_PendingIdentityMatrix()
    {
        await C488_PendingExpectedShaImmutable();
        await C488_PendingEvidenceImmutable();
        await C488_PendingFilterImmutable();
        await C488_PendingAgeAndIdentityPreserved();
    }

    [Test]
    public async Task C488_ActiveRequestConflicts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var clock = Frozen(DateTime.UtcNow);
        var land = CreateLand(db, queue, clock);
        var task = await SeedSucceededWorktreeAsync(db);
        await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaA), CancellationToken.None);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaA), CancellationToken.None));
        error.Code.ShouldBe("land_running");
        (await db.AgentTaskLandRequests.CountAsync(r => r.TaskId == task.Id && r.IsPending)).ShouldBe(1);
    }

    [Test]
    public async Task C488_StaleWakeupDoesNotRun()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var accepted = await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaA), CancellationToken.None);
        await land.RunRequestAsync(task.Id, Guid.NewGuid(), null, CancellationToken.None);
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == task.Id)).ShouldBe(0);
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == task.Id && e.IsLandTerminal)).ShouldBe(0);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId)).IsPending.ShouldBeTrue();
    }

    [Test]
    public async Task C488_ConflictSupersessionEligibility()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var queue = new AgentTaskLandQueue();
        var land = CreateLand(db, queue, Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        var first = await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaA), CancellationToken.None);
        var error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None));
        error.Code.ShouldBe("land_running");
        queue.Release(task.Id);
        error = await Should.ThrowAsync<ConflictException>(() => land.RequestAsync(task.Id,
            new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None));
        error.Code.ShouldBe("land_request_identity_conflict");
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).ExpectedSourceSha.ShouldBe(ShaA);
    }

    private static string FullRef(string? branch) =>
        branch is null ? "refs/heads/missing" : branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;

    internal static async Task<Guid> SeedCardAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var project = Guid.NewGuid(); var board = Guid.NewGuid();
        var column = Guid.NewGuid(); var card = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = $"land approval {project:N}",
            LocalRepositoryPath = "C:/tmp/land-approval", CreatedAt = now, UpdatedAt = now });
        db.Boards.Add(new Board { Id = board, ProjectId = project, Name = "land approval",
            CreatedAt = now, UpdatedAt = now });
        db.BoardColumns.Add(new BoardColumn { Id = column, BoardId = board, Name = "Ready",
            StateKey = "ready", CreatedAt = now, UpdatedAt = now });
        db.Cards.Add(new Card { Id = card, BoardId = board, BoardColumnId = column,
            Identifier = "CARD-0788", Title = "land approval", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return card;
    }

    private static async Task<StageOutcome> SeedReviewAsync(AppDbContext db, AgentTask subject, string sha,
        StageOutcomeKind outcome = StageOutcomeKind.Clean, string? sourceRef = null, string? repository = null,
        bool? reviewedSourceClean = true)
    {
        var row = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = outcome,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = subject.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = sha, ReviewedSourceClean = reviewedSourceClean,
            ReviewedSourceRef = sourceRef ?? FullRef(subject.WorktreeBranch),
            ReviewedRepositoryPath = repository ?? subject.RepoPath, RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<AgentTask> SeedSucceededWorktreeAsync(AppDbContext db, Guid? cardId = null,
        Guid? sourceLanding = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "approval", Goal = "Land me.",
            SourceLandingOperationId = sourceLanding,
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "C:/tmp/land-approval", RepoPath = "C:/tmp/land-approval",
            WorktreePath = "C:/tmp/land-approval-tree",
            WorktreeBranch = $"feat/card-task-{DelegationReportFormatter.Short(id)}",
            Status = AgentTaskStatus.Succeeded, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow, CardId = cardId,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static AgentTaskLandService CreateLand(AppDbContext db, AgentTaskLandQueue queue, TimeProvider clock)
    {
        var manager = new WorktreeManager(Options.Create(new GitSettings { WorktreeBasePath = Path.GetTempPath() }),
            clock, NullLogger<WorktreeManager>.Instance);
        var worktrees = new DelegationWorktreeService(manager, new GitService(NullLogger<GitService>.Instance),
            NullLogger<DelegationWorktreeService>.Instance, new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance));
        var tasks = new AgentTaskService(new AgentTaskStore(db), new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }),
            new MockEventBus(), new RecordingSessionStopper(), clock, NullLogger<AgentTaskService>.Instance);
        return new AgentTaskLandService(new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db), worktrees, tasks, queue, null!, new MockEventBus(), clock,
            Options.Create(new DelegationSettings()), NullLogger<AgentTaskLandService>.Instance,
            gitSettings: Options.Create(new GitSettings()));
    }

    [Test]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.TestDesign)]
    [Arguments(AgentTaskRole.Mutation)]
    public async Task C498_NonReviewedRolesAdmitExplicitSha(AgentTaskRole role)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var land = CreateLand(db, new AgentTaskLandQueue(), Frozen(DateTime.UtcNow));
        var task = await SeedSucceededWorktreeAsync(db);
        task.Role = role;
        task.MergeTargetRef = null;
        await db.SaveChangesAsync();
        if (role == AgentTaskRole.Mutation)
        {
            var error = await Should.ThrowAsync<ConflictException>(
                () => land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None));
            error.Code.ShouldBe("verification_publication_forbidden");
            return;
        }
        var result = await land.RequestAsync(task.Id, new LandAgentTaskRequest(ExpectedSourceSha: ShaB), CancellationToken.None);
        result.Status.ShouldBe("queued");
        var stored = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == result.RequestId);
        stored.ApprovalKind.ShouldBe(LandApprovalKind.ExplicitCaller);
        stored.SchemaVersion.ShouldBe(2);
        stored.ExpectedSourceSha.ShouldBe(ShaB);
        stored.ReviewEvidenceId.ShouldBeNull();
        stored.TargetFullRefSnapshot.ShouldBe("refs/heads/master");
    }

    private static FakeTimeProvider Frozen(DateTime utc) =>
        new(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)));

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
}
