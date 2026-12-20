using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2526 (+ CARD-2396) V-1, V-2, V-3, V-5a, V-5b, V-8. A card-less Review declares its landing owner at create
/// (<c>reviewSubjectTaskId</c>); its evidence can bind only to that owner, and only when the Review's own checkout
/// was cut at the reviewed SHA. Binding rows run on an in-memory task reader (no schema, no git); admission rows run
/// through the production <see cref="AgentTaskService.CreateAsync"/> in one <see cref="C544World"/>.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class C2526ReviewSubjectTests
{
    private const string Sha = "2526252625262526252625262526252625262526";
    private const string OtherSha = "9999888877776666555544443333222211110000";
    private const string SubjectNotDeclared = "review_evidence_subject_not_declared";
    private const string DeclaredBaseMismatch = "review_evidence_declared_base_mismatch";
    private const string SubjectUnauthorized = "review_evidence_subject_unauthorized";
    private const string ShaNotReviewBase = "review_evidence_sha_not_review_base";

    private sealed class Tasks(params AgentTask[] rows) : IAgentTaskSnapshotReader
    {
        public Task<AgentTask?> FindAsync(Guid taskId, CancellationToken ct) =>
            Task.FromResult(rows.FirstOrDefault(t => t.Id == taskId));

        public Task<IReadOnlyList<AgentTask>> ListAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AgentTask>>(rows.Where(t => taskIds.Contains(t.Id)).ToList());
    }

    private static AgentTask Owner(Guid? project, Guid? card = null)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Title = "c2526 owner", Goal = "code", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
            WorktreeBranch = "feat/card-task-" + id.ToString("N")[..8], RepoPath = "/c2526/repo",
            ProjectId = project, CardId = card,
        };
    }

    private static AgentTask Review(Guid? project, Guid? card, Guid? declared, string? baseSha)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id, RootTaskId = id, Title = "c2526 review", Goal = "review", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Review, Stage = OrchestrationStage.Review, Status = AgentTaskStatus.Succeeded,
            Workspace = WorkspaceMode.Worktree, WorktreeBranch = "feat/card-task-" + id.ToString("N")[..8],
            RepoPath = "/c2526/repo", VerificationProfileVersion = 1, VerificationRound = VerificationRound.Final,
            ProjectId = project, CardId = card, ReviewSubjectTaskId = declared, WorktreeBaseSha = baseSha,
        };
    }

    private static ReviewEvidence.Result Evidence(Guid review, Guid subject, string sha = Sha) =>
        ReviewEvidence.TryParse(C544World.ReviewReport(review, subject, sha, "Full", found: false, reviewedSourceClean: true));

    private static async Task<ReviewEvidenceBindingService.Candidate> PrepareAsync(AgentTask review, Guid named, params AgentTask[] rows) =>
        await new ReviewEvidenceBindingService(new Tasks([review, .. rows]))
            .PrepareFirstSettlementAsync(review, StageOutcomeKind.Clean, Evidence(review.Id, named), CancellationToken.None);

    private static int GateCount(ReviewEvidenceBindingService.Candidate candidate, string code) =>
        candidate.Warnings.Concat(candidate.ConsistencyWarnings).Count(w => w.Contains(code, StringComparison.Ordinal));

    private static void BoundTo(ReviewEvidenceBindingService.Candidate candidate, AgentTask owner, string row)
    {
        candidate.Bound.ShouldBeTrue(row + ": " + string.Join(" | ", candidate.Warnings));
        candidate.SubjectTaskId.ShouldBe(owner.Id, row);
        candidate.ReviewedSourceSha.ShouldBe(Sha, row);
        candidate.ReviewedSourceRef.ShouldBe("refs/heads/" + owner.WorktreeBranch, row);
        candidate.ReviewedRepositoryPath.ShouldBe(owner.RepoPath, row);
        candidate.Scope.ShouldBe(VerificationScope.Full, row);
    }

    private static void Unbound(ReviewEvidenceBindingService.Candidate candidate, string code, string row)
    {
        candidate.Bound.ShouldBeFalse(row);
        candidate.SubjectTaskId.ShouldBeNull(row);
        GateCount(candidate, code).ShouldBe(1, row + ": " + string.Join(" | ", candidate.Warnings));
    }

    [Test]
    public async Task C2526_declared_subject_binds_cardless_review_to_cardless_owner()
    {
        var project = Guid.NewGuid();
        var owner = Owner(project);
        var review = Review(project, null, owner.Id, Sha);
        var candidate = await PrepareAsync(review, owner.Id, owner);
        BoundTo(candidate, owner, "V-1");
        foreach (var code in new[] { SubjectNotDeclared, DeclaredBaseMismatch, SubjectUnauthorized })
            GateCount(candidate, code).ShouldBe(0, "V-1 " + code);
    }

    [Test]
    public async Task C2526_declared_subject_pins_the_evidence_subject()
    {
        var project = Guid.NewGuid();
        var card = Guid.NewGuid();
        var owner = Owner(project, card);
        var sibling = Owner(project, card);
        var foreign = Owner(Guid.NewGuid());

        BoundTo(await PrepareAsync(Review(project, card, owner.Id, Sha), owner.Id, owner, sibling), owner,
            "row 1 same-card declared control");

        Unbound(await PrepareAsync(Review(project, card, owner.Id, Sha), sibling.Id, owner, sibling), SubjectNotDeclared,
            "row 2 same-card substitute");

        var self = Review(project, card, owner.Id, Sha);
        Unbound(await PrepareAsync(self, self.Id, owner), SubjectNotDeclared, "row 3 self");

        Unbound(await PrepareAsync(Review(project, null, owner.Id, Sha), foreign.Id, owner, foreign), SubjectNotDeclared,
            "row 4 unrelated");

        var cardless = Owner(project);
        BoundTo(await PrepareAsync(Review(project, null, cardless.Id, Sha), cardless.Id, cardless), cardless,
            "row 5 card-less declared control");
    }

    [Test]
    public async Task C2526_declared_subject_requires_the_review_base_to_be_the_reviewed_sha()
    {
        var project = Guid.NewGuid();
        var owner = Owner(project);

        BoundTo(await PrepareAsync(Review(project, null, owner.Id, Sha), owner.Id, owner), owner, "row 1 base == sha");
        Unbound(await PrepareAsync(Review(project, null, owner.Id, OtherSha), owner.Id, owner), DeclaredBaseMismatch,
            "row 2 other base");
        Unbound(await PrepareAsync(Review(project, null, owner.Id, null), owner.Id, owner), DeclaredBaseMismatch,
            "row 3 no base");
        Unbound(await PrepareAsync(Review(project, null, owner.Id, Sha[..12]), owner.Id, owner), DeclaredBaseMismatch,
            "row 4 short base");

        var card = Guid.NewGuid();
        var legacyOwner = Owner(project, card);
        var legacy = await PrepareAsync(Review(project, card, null, OtherSha), legacyOwner.Id, legacyOwner);
        BoundTo(legacy, legacyOwner, "row 5 undeclared same-card legacy control");
        GateCount(legacy, ShaNotReviewBase).ShouldBe(1, "row 5 legacy warning");
        GateCount(legacy, DeclaredBaseMismatch).ShouldBe(0, "row 5 no declared code");
    }

    private static CreateAgentTaskRequest DeclaredReview(C544World world, Guid subject, string? card = null) => new(
        "Review the owner.\nround: 1 of 3", Title: "c2526 declared review", Kind: AgentTaskKind.Worker,
        Role: AgentTaskRole.Review, Workspace: WorkspaceMode.Worktree, WorkingDirectory: world.RepositoryPath,
        Card: card, WorktreeBaseRequestedRef: world.OwnerSha, ReviewSubjectTaskId: subject);

    private static async Task ClearOwnerCardAsync(C544World world)
    {
        await using var db = world.CreateContext();
        var owner = await db.AgentTasks.SingleAsync(t => t.Id == world.Owner.Id);
        owner.CardId = null;
        owner.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync();
    }

    private static async Task<AgentTask> SeedSubjectAsync(C544World world, Action<AgentTask>? edit = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "c2526 subject", Goal = "code", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Status = AgentTaskStatus.Succeeded,
            WorkingDirectory = world.RepositoryPath, RepoPath = world.RepositoryPath, WorktreePath = world.RepositoryPath,
            WorktreeBranch = "feat/card-task-" + id.ToString("N")[..8], ProjectId = world.Project.Id,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
        };
        edit?.Invoke(task);
        await using var db = world.CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    [Test]
    public async Task C2526_create_admits_a_declared_subject_review()
    {
        await using var world = await C544World.CreateAsync();

        // Row 2 first: --base-task requires a bound card (CARD-0442, worktree_base_card_required), so its shape is a
        // same-card Review declaring the still-carded owner. Every other row is card-less.
        var baseTask = await world.CreateTaskAsync(DeclaredReview(world, world.Owner.Id, world.Card.Id.ToString()) with
        {
            WorktreeBaseRequestedRef = null, WorktreeBaseTask = world.Owner.Id.ToString("D"),
        });
        (await world.TaskAsync(baseTask.Id)).ReviewSubjectTaskId.ShouldBe(world.Owner.Id, "row 2 base task");

        await ClearOwnerCardAsync(world);
        var startRef = await world.CreateTaskAsync(DeclaredReview(world, world.Owner.Id));
        (await world.TaskAsync(startRef.Id)).ReviewSubjectTaskId.ShouldBe(world.Owner.Id, "row 1 start ref");

        var debug = await SeedSubjectAsync(world, t => t.Role = AgentTaskRole.Debug);
        var debugReview = await world.CreateTaskAsync(DeclaredReview(world, debug.Id));
        (await world.TaskAsync(debugReview.Id)).ReviewSubjectTaskId.ShouldBe(debug.Id, "row 3 Debug subject");

        var carded = await SeedSubjectAsync(world, t => t.CardId = world.Card.Id);
        var cardReview = await world.CreateTaskAsync(DeclaredReview(world, carded.Id, world.Card.Id.ToString()));
        (await world.TaskAsync(cardReview.Id)).ReviewSubjectTaskId.ShouldBe(carded.Id, "row 4 same card");
    }

    [Test]
    public async Task C2526_create_refuses_an_invalid_declared_subject()
    {
        await using var world = await C544World.CreateAsync();
        await ClearOwnerCardAsync(world);
        var owner = world.Owner.Id;
        var baseline = DeclaredReview(world, owner);

        Guid foreignProject;
        Guid foreignCard;
        await using (var db = world.CreateContext())
        {
            var now = DateTime.UtcNow;
            var project = new Project
            {
                Id = Guid.NewGuid(), Name = $"c2526-{Guid.NewGuid():N}", GitRepositoryUrl = "https://example.test/c2526.git",
                CreatedAt = now, UpdatedAt = now,
            };
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == world.Board.Id);
            var card = new Card
            {
                Id = Guid.NewGuid(), BoardId = world.Board.Id, BoardColumnId = column.Id, Identifier = "CARD-2526-F",
                Title = "foreign", CreatedAt = now, UpdatedAt = now,
            };
            db.AddRange(project, card);
            await db.SaveChangesAsync();
            foreignProject = project.Id;
            foreignCard = card.Id;
        }
        using var otherRepo = new ScratchGitRepo("c2526-other");
        await otherRepo.CommitFileAsync("README.md", "other\n");

        var rows = new List<(string Row, string Code, CreateAgentTaskRequest Request)>
        {
            ("m1 role Code", "review_subject_mode", baseline with { Role = AgentTaskRole.Code }),
            ("m2 ReadOnly", "review_subject_mode", baseline with { Workspace = WorkspaceMode.ReadOnly, WorktreeBaseRequestedRef = null }),
            ("m3 no start ref or base task", "review_subject_mode", baseline with { WorktreeBaseRequestedRef = null }),
            ("m4 follow-up", "review_subject_mode", baseline with { FollowUpOnTask = owner.ToString("D") }),
            ("m5 Interim", "review_subject_mode", baseline with
            {
                VerificationRound = VerificationRound.Interim, VerificationSubjectTaskId = owner,
            }),
            ("m6 agent pin", "review_subject_mode", baseline with { Agent = "claude" }),
            ("m7 repair source", "review_subject_mode", baseline with { RepairSourceTaskId = owner }),
            ("m8 SourceLanding", "review_subject_mode", baseline with { SourceLandingOperationId = Guid.NewGuid() }),
            ("n1 missing", "review_subject_not_found", baseline with { ReviewSubjectTaskId = Guid.NewGuid() }),
        };

        async Task Add(string row, string code, Action<AgentTask> edit, string? card = null)
        {
            var subject = await SeedSubjectAsync(world, edit);
            rows.Add((row, code, DeclaredReview(world, subject.Id, card)));
        }

        await Add("n2 outside allowed roots", "review_subject_not_found", t =>
        {
            t.RepoPath = "/c2526-outside/repo"; t.WorktreePath = "/c2526-outside/repo"; t.WorkingDirectory = "/c2526-outside/repo";
        });
        await Add("i1 subject Review", "review_subject_invalid", t => t.Role = AgentTaskRole.Review);
        await Add("i2 subject Plan", "review_subject_invalid", t => t.Role = AgentTaskRole.Plan);
        await Add("i3 subject Shared", "review_subject_invalid", t => t.Workspace = WorkspaceMode.Shared);
        await Add("i4 subject no branch", "review_subject_invalid", t => t.WorktreeBranch = null);
        await Add("i5 subject repair", "review_subject_invalid", t => t.RepairSourceTaskId = owner);
        // i6 (subject SourceLandingOperationId set) has no row: the column is a foreign key to AgentTaskLandings and a
        // SourceLanding task is a Worker Mutation by create, so the role rows i1/i2 already refuse that shape (G-5).
        await Add("i7 other project", "review_subject_invalid", t => t.ProjectId = foreignProject);
        await Add("i8 no project", "review_subject_invalid", t => t.ProjectId = null);
        await Add("i9 card-less review, carded subject", "review_subject_invalid", t => t.CardId = world.Card.Id);
        rows.Add(("i10 carded review, card-less subject", "review_subject_invalid",
            DeclaredReview(world, owner, world.Card.Id.ToString())));
        await Add("i11 carded review, foreign card subject", "review_subject_invalid", t => t.CardId = foreignCard,
            world.Card.Id.ToString());
        await Add("i12 other repository", "review_subject_invalid", t =>
        {
            t.RepoPath = otherRepo.Path; t.WorktreePath = otherRepo.Path; t.WorkingDirectory = otherRepo.Path;
        });

        var before = await world.TaskCountAsync();
        foreach (var (row, code, request) in rows)
        {
            var error = await Should.ThrowAsync<ValidationException>(() => world.CreateTaskAsync(request), row);
            error.Code.ShouldBe(code, row + ": " + error.Message);
            (await world.TaskCountAsync()).ShouldBe(before, row);
        }
    }

    [Test]
    public async Task C2526_delegate_create_sends_review_subject()
    {
        var subject = Guid.NewGuid();
        using var server = new DelegateCreateStubApi();
        var run = await DelegateScriptRunner.RunAsync(server.BaseUrl,
            "create", "--role", "Review", "--worktree", "--start-ref", Sha, "--review-subject", subject.ToString("D"),
            "--goal", "review");
        run.ExitCode.ShouldBe(0, run.Output);
        var body = server.LastBody.ShouldNotBeNull().RootElement;
        body.TryGetProperty("reviewSubjectTaskId", out var sent).ShouldBeTrue(run.Output);
        sent.GetString().ShouldBe(subject.ToString("D"));

        var requests = server.RequestCount;
        var shortId = await DelegateScriptRunner.RunAsync(server.BaseUrl,
            "create", "--role", "Review", "--worktree", "--start-ref", Sha, "--review-subject", "1234abcd", "--goal", "review");
        shortId.ExitCode.ShouldBe(2, shortId.Output);
        shortId.Output.ShouldContain("--review-subject must be a GUID");
        server.RequestCount.ShouldBe(requests);
    }
}
