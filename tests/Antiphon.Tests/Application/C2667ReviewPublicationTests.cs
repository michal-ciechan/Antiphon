using System.Data.Common;
using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
// The key keeps the two cases apart that share the fixture: each counts the SQL commands of the host, compares every row and
// empties the tables at its end.
[NotInParallel("C2667ReviewPublication")]
[ClassDataSource<C2667ReviewPublicationTests.Fixture>(Shared = SharedType.PerClass)]
public sealed class C2667ReviewPublicationTests(C2667ReviewPublicationTests.Fixture fixture)
{
    private const string Route = "/api/cards/review-publications";
    private const string Kind = "CardPublicationReview";
    private const string Draft = "Consider Done";
    private const string Missing = "Publication unconfirmed";
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;
    private static DateTime At => new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private AppDbContext _db = null!;
    private BoardDetailDto _board = null!;
    private int _number;

    [Before(Test)]
    public async Task Setup()
    {
        fixture.Start();
        _db = fixture.Writer();
        using var scope = fixture.Services.CreateScope();
        foreach (var cache in scope.ServiceProvider.GetServices<IResettableCache>()) cache.Clear();
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = $"Publications {Guid.NewGuid():N}", BaseBranch = "master",
            GitRepositoryUrl = "https://example.test/repo.git", LocalRepositoryPath = Path.GetTempPath(),
            CreatedAt = At, UpdatedAt = At
        };
        _db.Add(project);
        await _db.SaveChangesAsync(Ct);
        _board = await BoardAsync(project.Id);
    }

    private async Task<BoardDetailDto> BoardAsync(Guid projectId)
    {
        using var scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BoardService>().CreateAsync(
            new CreateBoardRequest(projectId, $"Publications {Guid.NewGuid():N}"), Ct);
    }

    [After(Test)]
    public async Task Cleanup()
    {
        // This child has its own isolated schema shared only by the two serial cases.
        await using var db = _db;
        await db.AgentTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.ActiveLandingId, (Guid?)null)
            .SetProperty(t => t.CurrentLandRequestId, (Guid?)null));
        await db.AgentTaskLandRequests.ExecuteDeleteAsync();
        await db.AgentTaskLandings.ExecuteDeleteAsync();
        await db.StageOutcomes.ExecuteDeleteAsync();
        await db.GitHubReviewPickups.ExecuteDeleteAsync();
        await db.AgentTasks.ExecuteDeleteAsync();
        await db.CardRelationships.ExecuteDeleteAsync();
        await db.CardRevisions.ExecuteDeleteAsync();
        await db.Cards.ExecuteDeleteAsync();
        await db.AgentSessions.ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.ExecuteDeleteAsync();
        await db.BoardColumns.ExecuteDeleteAsync();
        await db.Boards.ExecuteDeleteAsync();
        await db.Projects.ExecuteDeleteAsync();
    }

    private Card Seed(CardStatus status = CardStatus.Review, BoardDetailDto? board = null)
    {
        board ??= _board;
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Identifier = $"CARD-{++_number:D4}",
            Status = status, BoardColumnId = board.Columns.First(c => c.CardStatus == status).Id,
            Title = "Bound publication", Description = "2667", CreatedAt = At.AddDays(-1), UpdatedAt = At
        };
        _db.Add(card);
        return card;
    }

    private AgentTask Work(Card? card, AgentTaskRole role = AgentTaskRole.Code,
        AgentTaskStatus status = AgentTaskStatus.Succeeded, int offset = 0)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, CardId = card?.Id, Role = role, Kind = AgentTaskKind.Worker,
            Title = "Task", Goal = "publication", WorkingDirectory = Path.GetTempPath(), ModelLevel = AgentModelLevel.High,
            Status = status, Workspace = WorkspaceMode.Worktree, CreatedAt = At.AddHours(-1),
            CompletedAt = status is AgentTaskStatus.Succeeded or AgentTaskStatus.Canceled or AgentTaskStatus.Failed
                ? At.AddSeconds(offset) : null
        };
        _db.Add(task);
        return task;
    }

    private AgentTaskLanding Publish(AgentTask task, bool contained = false)
    {
        var id = Guid.NewGuid();
        var source = $"{task.Id:N}00000001";
        var verified = $"{id:N}00000002";
        var op = new AgentTaskLanding
        {
            Id = id, TaskId = task.Id, SchemaVersion = 1, RepositoryPath = "/repo", CommonDirectory = "/repo/.git",
            WorktreePath = "/work", GitDirectory = "/repo/.git/worktrees/test", SourceDesktopWorkspaceKind = DesktopWorkspaceKind.Checkout,
            SourceFullRef = "refs/heads/feat/test", TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
            RemoteName = "origin", OriginalSourceSha = source, RebasedSourceSha = contained ? null : verified,
            VerifiedSourceSha = contained ? source : verified, ObservedRemoteTargetSha = new string('e', 40),
            TargetBeforeSha = new string('d', 40), RemoteFingerprint = new string('a', 64),
            RecoveryRefPrefix = $"refs/antiphon/land/{task.Id:N}/{id:N}", SourcePinned = true, TargetPinned = true,
            PreparedPinned = !contained, VerificationPassed = !contained,
            VerificationSkipReason = contained ? "exact_remote_containment" : null,
            VerifiedAt = At.AddSeconds(5), RemoteConfirmedAt = At.AddSeconds(10),
            ConfirmationMethod = "push-endpoint-read-fetch-ancestry", Phase = LandPhase.PublicationConfirmed,
            Publication = contained ? LandPublicationOutcome.AlreadyPresent : LandPublicationOutcome.Landed,
            Cleanup = LandCleanupStatus.Complete, CreatedAt = At, UpdatedAt = At.AddSeconds(10)
        };
        _db.Add(op);
        return op;
    }

    private async Task<string> Snapshot()
    {
        await using var db = fixture.Writer();
        async Task<string> Rows<T>() where T : class => JsonSerializer.Serialize(await db.Set<T>().AsNoTracking()
            .OrderBy(x => EF.Property<Guid>(x, "Id")).ToListAsync(Ct));
        return string.Join("\n", await Rows<Card>(), await Rows<CardRevision>(), await Rows<AgentTask>(),
            await Rows<AgentTaskLanding>(), await Rows<AgentTaskLandRequest>(), await Rows<StageOutcome>(),
            await Rows<CardCompletionReceipt>());
    }

    private async Task<JsonElement[]> Get(Guid board)
    {
        fixture.Commands.Clear();
        using var response = await fixture.Client.GetAsync($"{Route}?boardId={board}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "board-route");
        return JsonSerializer.Deserialize<JsonElement[]>(await response.Content.ReadAsStringAsync(Ct))!;
    }

    private static Guid Id(JsonElement row) => row.GetProperty("cardId").GetGuid();
    private static JsonElement[] Operations(JsonElement row) => row.GetProperty("operations").EnumerateArray().ToArray();

    [Test]
    public async Task C2667_Publications()
    {
        var card = Seed();
        var task = Work(card);
        var rebase = Publish(task);
        rebase.Cleanup = LandCleanupStatus.Refused;
        rebase.ReviewEvidenceId = Guid.NewGuid();
        await _db.SaveChangesAsync(Ct);
        task.ActiveLandingId = rebase.Id;
        await _db.SaveChangesAsync(Ct);
        var before = await Snapshot();
        var rows = await Get(_board.Id);
        rows.Length.ShouldBe(1);
        var one = fixture.Commands.Count;
        one.ShouldBeGreaterThan(0);
        fixture.Commands.Any(c => c.Sql.Contains("Cards") && c.Sql.Contains("BoardId") && c.Parameters.Contains(_board.Id))
            .ShouldBeTrue("SQL board scope");
        (await Snapshot()).ShouldBe(before, "read-only");
        var twin = Seed();
        Publish(Work(twin));
        await _db.SaveChangesAsync(Ct);
        before = await Snapshot();
        rows = await Get(_board.Id);
        rows.Length.ShouldBe(2);
        Console.WriteLine($"Publication SQL commands for one/two cards {one}/{fixture.Commands.Count}");
        fixture.Commands.Count.ShouldBe(one);
        (await Snapshot()).ShouldBe(before, "read-only");

        var other = await BoardAsync(_board.ProjectId);
        var foreign = Seed(board: other);
        foreign.Identifier = card.Identifier;
        Publish(Work(foreign));
        var archived = Seed();
        archived.ArchivedAt = At;
        Publish(Work(archived));
        foreach (var status in new[] { CardStatus.InProgress, CardStatus.NeedsDecision, CardStatus.Done })
            Publish(Work(Seed(status)));
        var historical = Publish(task, contained: true);
        historical.Active = false;
        task.Status = AgentTaskStatus.Canceled;
        var pointer = Seed();
        Work(pointer).ActiveLandingId = rebase.Id;
        var unbound = Work(null);
        unbound.Title = card.Identifier;
        Publish(unbound);
        foreach (var role in new[] { AgentTaskRole.Check, AgentTaskRole.Distill, AgentTaskRole.Diagnose })
            Publish(Work(card, role));
        var pickup = Work(card, AgentTaskRole.Review);
        Publish(pickup);
        _db.Add(new GitHubReviewPickup { Repository = "test/repo", BoardId = _board.Id, IssueNumber = 1, EventId = 1,
            TaskId = pickup.Id, CardId = card.Id, EnabledAtUtc = At, EventAtUtc = At });
        var negatives = new Dictionary<Guid, string>();
        void Invalid(string label, Action<AgentTaskLanding> change)
        {
            var c = Seed();
            negatives.Add(c.Id, label);
            change(Publish(Work(c)));
        }
        Invalid("bad-confirmation", o => o.ConfirmationMethod = "legacy");
        Invalid("foreign-remote", o => o.RemoteName = "fork");
        Invalid("other-target", o => o.DestinationFullRef = o.TargetFullRef = "refs/heads/rc/test");
        Invalid("destination", o => o.DestinationFullRef = "refs/heads/other");
        Invalid("no-stamp", o => o.RemoteConfirmedAt = null);
        var legacy = Seed();
        negatives.Add(legacy.Id, "legacy");
        Work(legacy).Result = $"Land Completed {rebase.VerifiedSourceSha}";
        await _db.SaveChangesAsync(Ct);
        before = await Snapshot();
        rows = await Get(_board.Id);
        rows.Count(r => Id(r) == foreign.Id).ShouldBe(0, "other-board");
        rows.Count(r => Id(r) == archived.Id).ShouldBe(0, "archived-review");
        var byCard = rows.ToDictionary(Id);
        Operations(byCard[pointer.Id]).Length.ShouldBe(0, "borrowed-operation");
        foreach (var (id, label) in negatives)
            Operations(byCard[id]).Length.ShouldBe(0, label);
        var row = byCard[card.Id];
        var ops = Operations(row);
        ops.Length.ShouldBe(2);
        foreach (var op in new[] { rebase, historical })
        {
            var matches = ops.Where(o => o.GetProperty("operationId").GetGuid() == op.Id).ToArray();
            matches.Length.ShouldBe(1);
            var wire = matches[0];
            wire.GetProperty("verifiedSha").GetString().ShouldBe(op.VerifiedSourceSha, "verified-source");
            wire.GetProperty("sourceSha").GetString().ShouldBe(op.OriginalSourceSha);
            wire.GetProperty("taskId").GetGuid().ShouldBe(task.Id);
            wire.GetProperty("role").GetString().ShouldBe("Code");
            wire.GetProperty("confirmedAt").GetDateTime().ShouldBe(op.RemoteConfirmedAt!.Value);
            wire.GetProperty("cleanup").GetString().ShouldBe(op.Cleanup.ToString());
            wire.GetProperty("reviewEvidenceId").Deserialize<Guid?>().ShouldBe(op.ReviewEvidenceId);
        }
        rows.Length.ShouldBe(3 + negatives.Count);
        rows.ShouldAllBe(r => r.GetProperty("boardId").GetGuid() == _board.Id &&
            r.GetProperty("status").GetString() == "Review" && r.GetProperty("reason").GetString()!.Length > 0);
        row.GetProperty("identifier").GetString().ShouldBe(card.Identifier);
        row.GetProperty("disposition").GetString().ShouldBe("Hold");
        row.GetProperty("reason").GetString()!.ShouldContain("Canceled");
        byCard[twin.Id].GetProperty("disposition").GetString().ShouldBe(Draft);
        var otherRows = await Get(other.Id);
        otherRows.Length.ShouldBe(1);
        Id(otherRows[0]).ShouldBe(foreign.Id);
        otherRows[0].GetProperty("boardId").GetGuid().ShouldBe(other.Id);
        foreach (var suffix in new[] { "", "?boardId=invalid" })
        {
            using var response = await fixture.Client.GetAsync(Route + suffix, Ct);
            ((int)response.StatusCode).ShouldBeInRange(400, 499);
        }
        (await Snapshot()).ShouldBe(before, "read-only");
    }

    [Test]
    public async Task C2667_Attention()
    {
        var card = Seed();
        var a = Work(card);
        var merge = Seed();
        Work(merge, AgentTaskRole.Merge);
        var handoff = Seed();
        Work(handoff, AgentTaskRole.Review).NextStage = PipelineHandoffKind.Land;
        var routine = Seed();
        Work(routine, AgentTaskRole.Plan).NextStage = PipelineHandoffKind.Code;
        var plan = Seed();
        Publish(Work(plan, AgentTaskRole.Plan));
        var decision = Seed(CardStatus.NeedsDecision);
        Publish(Work(decision));
        const string question = "Which release?";
        void Move(Card c, CardRevisionKind kind, string reason) =>
            c.Revisions.Add(new CardRevision { Id = Guid.NewGuid(), RevisionNumber = ++c.RevisionCount,
                Kind = kind, ToStatus = c.Status, EditedBy = "human", CreatedAt = At.AddMinutes(5), Reason = reason });
        Move(decision, CardRevisionKind.Move, question);
        var docs = Seed();
        var document = Publish(Work(docs, AgentTaskRole.Docs));
        JsonElement[] items = [];
        JsonElement[] warnings = [];
        JsonElement[] For(Card c) => warnings.Where(r => Id(r) == c.Id).ToArray();
        string Advice(Card c, string expected, string label)
        {
            var rows = For(c);
            rows.Length.ShouldBe(1, label);
            var row = rows[0];
            row.GetProperty("headline").GetString().ShouldBe(expected, label);
            row.GetProperty("severity").GetString().ShouldBe("Warning");
            row.GetProperty("actions").Deserialize<string[]>().ShouldBe(new[] { "OpenCard" }, "advisory-actions");
            row.GetProperty("conditionKey").GetString().ShouldBe($"card-publication:{c.Id:D}");
            row.GetProperty("boardId").GetGuid().ShouldBe(_board.Id);
            var reason = row.GetProperty("evidence").GetString()!;
            if (expected != Draft) reason.ShouldNotContain(Draft);
            return reason;
        }
        async Task<JsonElement[]> Read(Action check)
        {
            await _db.SaveChangesAsync(Ct);
            var before = await Snapshot();
            using var response = await fixture.Client.GetAsync("/api/attention", Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            items = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(Ct))
                .GetProperty("items").EnumerateArray().ToArray();
            warnings = items.Where(i => i.GetProperty("kind").GetString() == Kind).ToArray();
            check();
            var rows = await Get(_board.Id);
            (await Snapshot()).ShouldBe(before, "read-only");
            var review = warnings.Where(w => _db.Cards.Local.Any(c => c.Id == Id(w) && c.Status == CardStatus.Review))
                .ToDictionary(Id);
            rows.Length.ShouldBe(review.Count);
            foreach (var row in rows)
            {
                var warning = review[Id(row)];
                row.GetProperty("disposition").GetString().ShouldBe(warning.GetProperty("headline").GetString());
                row.GetProperty("reason").GetString().ShouldBe(warning.GetProperty("evidence").GetString());
            }
            return rows;
        }

        await Read(() =>
        {
            For(card).Length.ShouldBe(1, "missing-warning");
            Enum.GetValues<AttentionKind>().Where(k => (int)k == 71).Select(k => k.ToString()).ToArray()
                .ShouldBe(new[] { Kind });
            Advice(card, Missing, "idle").ShouldContain("missing");
            Advice(merge, Missing, "merge").ShouldContain("Merge");
            Advice(handoff, Missing, "no subject").ShouldContain("subject");
            For(routine).ShouldBeEmpty();
            For(plan).Any(w => w.GetProperty("headline").GetString() == Draft).ShouldBeFalse("plan-only");
            For(decision).ShouldBeEmpty();
            var questions = items.Where(i => i.GetProperty("kind").GetString() == "CardNeedsDecision" && Id(i) == decision.Id).ToArray();
            questions.Length.ShouldBe(1);
            questions[0].GetProperty("severity").GetString().ShouldBe("Critical");
            questions[0].GetProperty("evidence").GetString().ShouldBe(question);
            Advice(docs, Draft, "docs").ShouldContain(document.Id.ToString());
        });
        AgentTaskLandRequest QueueLand(AgentTask task)
        {
            var queued = new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = task.Id, State = LandRequestState.Queued,
                RequestedAt = At, LastEvaluatedAt = At, LastProgressAt = At, IsPending = true
            };
            _db.Add(queued);
            task.CurrentLandRequestId = queued.Id;
            return queued;
        }
        var debug = Work(docs, AgentTaskRole.Debug, offset: -10);
        await _db.SaveChangesAsync(Ct);
        var request = QueueLand(a);
        var implementation = QueueLand(debug);
        await Read(() =>
        {
            Advice(card, Missing, "pending").ShouldContain("pending");
            Advice(docs, "Hold", "pending-debug").ShouldContain(debug.Id.ToString());
        });
        implementation.State = LandRequestState.Completed;
        implementation.IsPending = false;
        debug.ActiveLandingId = implementation.LandingOperationId = Publish(debug).Id;
        request.State = LandRequestState.Completed;
        request.IsPending = false;
        var refused = Publish(a);
        refused.Phase = LandPhase.Refused;
        refused.Publication = LandPublicationOutcome.Refused;
        refused.RemoteConfirmedAt = null;
        a.ActiveLandingId = request.LandingOperationId = refused.Id;
        await Read(() =>
        {
            Advice(card, Missing, "refused").ShouldContain("refused");
            Advice(docs, Draft, "published-debug").ShouldContain(document.Id.ToString());
        });
        refused.Active = false;
        a.ActiveLandingId = null;
        await _db.SaveChangesAsync(Ct);
        var landA = Publish(a);
        landA.Cleanup = LandCleanupStatus.Refused;
        a.ActiveLandingId = landA.Id;
        var b = Work(card, offset: -10);
        await Read(() => Advice(card, "Hold", "partial").ShouldContain(b.Id.ToString()));
        var landB = Publish(b);
        var reviewer = Work(card, AgentTaskRole.Review, offset: 5);
        reviewer.NextStage = PipelineHandoffKind.Land;
        var order = 0;
        StageOutcome Finding(Guid? subject, string? sha, StageOutcomeKind outcome = StageOutcomeKind.Clean,
            Guid? stageTask = null, Guid? replaces = null)
        {
            var finding = new StageOutcome
            {
                Id = Guid.NewGuid(), StageTaskId = stageTask ?? reviewer.Id, Stage = OrchestrationStage.Review,
                SubjectTaskId = subject, ReviewedSourceSha = sha, Outcome = outcome, CardId = card.Id,
                RecordedAt = At.AddSeconds(++order), SupersedesId = replaces
            };
            _db.Add(finding);
            return finding;
        }
        var clean = Finding(a.Id, landA.OriginalSourceSha);
        void Proposal()
        {
            var draft = Advice(card, Draft, "proposal");
            foreach (var value in new[] { a.Id.ToString(), landA.OriginalSourceSha, landA.Id.ToString(),
                landA.VerifiedSourceSha!, clean.Id.ToString(), "Refused" })
                draft.ShouldContain(value);
            draft.ToLowerInvariant().ShouldNotContain("activated");
            draft.ToLowerInvariant().ShouldNotContain("mutation passed");
        }
        await Read(Proposal);
        await Read(Proposal);
        async Task Mismatch(string label)
        {
            var rows = await Read(() => Advice(card, "Hold", label));
            Operations(rows.First(r => Id(r) == card.Id)).Length.ShouldBe(2);
        }
        var outside = Work(card, AgentTaskRole.Review, offset: -5);
        Finding(a.Id, landA.OriginalSourceSha, stageTask: outside.Id, replaces: clean.Id);
        await Mismatch("superseded");
        Finding(a.Id, landA.OriginalSourceSha);
        Finding(a.Id, landA.OriginalSourceSha, StageOutcomeKind.Found);
        await Mismatch("newer-found");
        Finding(b.Id, landA.OriginalSourceSha);
        await Mismatch("crossed-pair");
        Finding(a.Id, landA.VerifiedSourceSha);
        await Mismatch("verified-instead-of-source");
        Finding(null, landA.OriginalSourceSha);
        await Mismatch("no-subject");
        Finding(a.Id, null);
        await Mismatch("no-sha");
        clean = Finding(a.Id, landA.OriginalSourceSha);
        var holds = new List<(Card Card, string Label, string Cause)>();
        AgentTask Hold(string label, string cause, CardStatus status = CardStatus.Review)
        {
            var c = Seed(status);
            holds.Add((c, label, cause));
            var owner = Work(c, AgentTaskRole.Docs);
            Publish(owner);
            return owner;
        }
        Hold("active-column", "InProgress", CardStatus.InProgress);
        Hold("owner", "owner");
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(), Cols = 120, Rows = 30, CreatedAt = At, StartedAt = At, LastSeenAt = At
        };
        _db.Add(session);
        holds[^1].Card.OwnerSessionId = session.Id;
        foreach (var status in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working,
            AgentTaskStatus.Blocked, AgentTaskStatus.Failed, AgentTaskStatus.Canceled })
        {
            Hold(status switch { AgentTaskStatus.Queued => "pending-work", AgentTaskStatus.Failed => "later-failure",
                _ => status.ToString() }, status.ToString());
            Work(holds[^1].Card, AgentTaskRole.Test, status, offset: 2);
        }
        foreach (var kind in new[] { CardRevisionKind.Reopen, CardRevisionKind.Move })
        {
            Hold(kind == CardRevisionKind.Reopen ? "manual-reopen" : "manual-move", "manual");
            Move(holds[^1].Card, kind, "more work");
        }
        Hold("decision", "Decide").NextStage = PipelineHandoffKind.Decide;
        Hold("next-code", "Code").NextStage = PipelineHandoffKind.Code;
        var tied = Seed();
        var pair = new[] { Work(tied, AgentTaskRole.Docs), Work(tied, AgentTaskRole.Docs) }.OrderBy(t => t.Id).ToArray();
        foreach (var member in pair) Publish(member);
        pair[1].NextStage = PipelineHandoffKind.Code;
        Hold("blocked-by", "block");
        var blocked = holds[^1].Card;
        var blocker = Seed(CardStatus.Backlog);
        _db.Add(new CardRelationship { Id = Guid.NewGuid(), CardId = blocked.Id, RelatedCardId = blocker.Id,
            Kind = CardRelationshipKind.BlockedBy, CreatedAt = At });
        var restored = await Read(() =>
        {
            Proposal();
            foreach (var (c, label, cause) in holds) Advice(c, "Hold", label).ShouldContain(cause);
            Advice(tied, "Hold", "latest-id").ShouldContain("Code");
        });
        var operations = Operations(restored.First(r => Id(r) == card.Id));
        operations.Select(o => o.GetProperty("operationId").GetGuid()).Order().ToArray()
            .ShouldBe(new[] { landA.Id, landB.Id }.Order().ToArray());
        pair[1].NextStage = PipelineHandoffKind.None;
        pair[0].NextStage = PipelineHandoffKind.Code;
        card.Status = CardStatus.Done;
        card.BoardColumnId = _board.Columns.First(c => c.CardStatus == card.Status).Id;
        docs.ArchivedAt = At.AddHours(1);
        var canceled = new BoardColumn { Id = Guid.NewGuid(), BoardId = _board.Id, StateKey = "canceled",
            Name = "Canceled", CardStatus = CardStatus.Canceled, IsTerminal = true, ColumnOrder = 10,
            CreatedAt = At, UpdatedAt = At };
        _db.Add(canceled);
        foreach (var status in new[] { CardStatus.Done, CardStatus.Canceled, CardStatus.Backlog })
        {
            blocker.Status = status;
            blocker.BoardColumnId = status == CardStatus.Canceled ? canceled.Id : _board.Columns.First(c => c.CardStatus == status).Id;
            blocker.ArchivedAt = status == CardStatus.Backlog ? At : null;
            await Read(() =>
            {
                For(card).ShouldBeEmpty();
                For(docs).ShouldBeEmpty();
                Advice(blocked, Draft, "resolved");
                Advice(tied, Draft, "latest-id");
            });
        }
    }

    // Only the child boots. No worker can move a seeded card or consume a request.
    public sealed class Fixture : DbCommandInterceptor, IAsyncDisposable
    {
        private readonly CardReadApiFixture _root = new();
        public AppDbContext Writer() => _root.Writer();
        public HttpClient Client { get; private set; } = null!;
        public IServiceProvider Services { get; private set; } = null!;
        public List<(string Sql, object?[] Parameters)> Commands { get; } = [];

        // TUnit creates data sources during discovery, before the assembly runner guard.
        public void Start()
        {
            if (Client != null) return;
            var child = _root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddDbContext<AppDbContext>(o => o.AddInterceptors(this));
            }));
            Client = child.CreateClient();
            Services = child.Services;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, command.Parameters.Cast<DbParameter>().Select(p => p.Value).ToArray()));
            return new(result);
        }

        public ValueTask DisposeAsync() => _root.DisposeAsync();
    }
}
