using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2409: a gate keeps the check id, title and severity beside the sentence it already stores.
/// </summary>
[Category("Unit")]
public sealed class Card2409CheckReasonTests
{
    private const string CheckId = "SOME_CHECK";
    private const string CheckTitle = "The change adds, removes or rewires resources and needs a person";
    private const string UnverifiedId = "UNVERIFIED_HIGH";
    private const string Head = "head";
    private const string Sentinel = """[{"kind":"sentinel","checkId":"SENTINEL","title":"sentinel","severity":"Nit"}]""";
    private static readonly string UnverifiedTitle = new string('u', 4081) + " <b>not-html</b>";

    [Test]
    public async Task Approval_and_gate_outputs_carry_the_check_id_title_and_severity()
    {
        using var walk = CheckWalk.Open();
        var node = walk.Workflow.Node("needs-human-approval").ShouldNotBeNull();
        var execution = new ReviewNodeExecution
        {
            NodeId = node.Id,
            Status = ReviewNodeStatus.Running,
            Iteration = 1,
            Sequence = 3,
        };

        var result = await ReviewDecideSteps.NeedsHumanApprovalAsync(walk.Walk, node, execution, CancellationToken.None);

        using var approval = JsonDocument.Parse(ReviewWalk.ToJson(result.Output!));
        approval.RootElement.TryGetProperty("checkReasons", out _).ShouldBeTrue();
        var first = approval.RootElement.GetProperty("checkReasons")[0];
        first.GetProperty("kind").GetString().ShouldBe("check-requires-human");
        first.GetProperty("checkId").GetString().ShouldBe(CheckId);
        first.GetProperty("title").GetString().ShouldBe(CheckTitle);
        first.GetProperty("severity").GetString().ShouldBe("Major");
        approval.RootElement.GetProperty("reasons")[0].GetString().ShouldBe($"check {CheckId} requires a human");
        var unverified = approval.RootElement.GetProperty("checkReasons").EnumerateArray()
            .Single(item => item.GetProperty("kind").GetString() == "check-unverified-high");
        unverified.GetProperty("checkId").GetString().ShouldBe(UnverifiedId);
        unverified.GetProperty("title").GetString().ShouldBe(UnverifiedTitle);
        unverified.GetProperty("severity").GetString().ShouldBe("Major");
        unverified.GetProperty("title").GetString()!.Length.ShouldBe(4097);

        var projected = ReviewService.ToDto(new ReviewNodeExecution
        {
            Kind = ReviewNodeKind.Code,
            OutputJson = ReviewWalk.ToJson(result.Output!),
        });
        projected.CheckReasons.ShouldNotBeNull();
        projected.CheckReasons.ShouldContain(item => item.Kind == "check-requires-human" && item.CheckId == CheckId);
        projected.Approval.ShouldNotBeNull();
        using (var approvalDto = JsonDocument.Parse(JsonSerializer.Serialize(projected.Approval, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        {
            approvalDto.RootElement.TryGetProperty("checkReasons", out _).ShouldBeFalse();
            approvalDto.RootElement.GetProperty("reasons")[0].GetString().ShouldBe($"check {CheckId} requires a human");
        }

        walk.Walk.Run.Nodes.Add(new ReviewNodeExecution
        {
            NodeId = node.Id,
            Status = ReviewNodeStatus.Succeeded,
            Iteration = 1,
            Sequence = 3,
            OutputJson = ReviewWalk.ToJson(result.Output!),
        });
        var gateNode = walk.Workflow.Node("human-approve").ShouldNotBeNull();
        var gateExecution = new ReviewNodeExecution
        {
            NodeId = gateNode.Id,
            Status = ReviewNodeStatus.Running,
            Iteration = 1,
            Sequence = 4,
        };
        walk.Walk.Run.DryRun = true;
        var dry = await ReviewDecideSteps.GateAsync(walk.Walk, gateNode, gateExecution, CancellationToken.None);
        walk.Store.Gates.ShouldBeEmpty();
        var dryOutput = dry.Output.ShouldBeOfType<GateOutput>();
        dryOutput.CheckReasons.ShouldNotBeNull();
        dryOutput.CheckReasons.ShouldContain(item => item.Kind == "check-requires-human" && item.CheckId == CheckId && item.Title == CheckTitle);

        walk.Walk.Run.DryRun = false;
        var live = await ReviewDecideSteps.GateAsync(walk.Walk, gateNode, gateExecution, CancellationToken.None);
        var gate = walk.Store.Gates.ShouldHaveSingleItem();
        var liveOutput = live.Output.ShouldBeOfType<GateOutput>();
        liveOutput.CheckReasons.ShouldNotBeNull();
        liveOutput.CheckReasons.ShouldContain(item => item.CheckId == CheckId && item.Kind == "check-requires-human" && item.Severity == "Major");
        var stored = ReviewCheckReasonJson.Read(gate.CheckReasonsJson).ShouldNotBeNull();
        var storedHigh = stored.Single(item => item.Kind == "check-unverified-high");
        storedHigh.Title.ShouldBe(UnverifiedTitle);
        storedHigh.Title.Length.ShouldBe(4097);
        storedHigh.CheckId.ShouldBe(UnverifiedId);

        var saved = gate.CheckReasonsJson;
        gate.CheckReasonsJson = Sentinel;
        await ReviewDecideSteps.GateAsync(walk.Walk, gateNode, gateExecution, CancellationToken.None);
        gate.CheckReasonsJson.ShouldBe(Sentinel);
        gate.CheckReasonsJson = saved;

        var events = CaptureLife(gate);
        foreach (var type in new[] { "review.gate.opened", "review.gate.assigned", "review.gate.decided", "review.gate.superseded" })
        {
            using var payload = JsonDocument.Parse(events.Single(row => row.Type == type).Data);
            payload.RootElement.GetProperty("checkReasons")[0].GetProperty("checkId").GetString().ShouldBe(CheckId);
            if (type == "review.gate.opened")
            {
                var openedHigh = payload.RootElement.GetProperty("checkReasons").EnumerateArray()
                    .Single(item => item.GetProperty("kind").GetString() == "check-unverified-high");
                openedHigh.GetProperty("title").GetString().ShouldBe(UnverifiedTitle);
                openedHigh.GetProperty("title").GetString()!.Length.ShouldBe(4097);
            }
        }
    }

    [Test]
    public void Free_text_reasons_stay_on_the_string_list()
    {
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            Kind = ReviewGateKind.ApprovalGate,
            Status = ReviewQueueItemStatus.Unassigned,
            OpenedAt = DateTime.UtcNow,
            Reasons = [$"check {CheckId} requires a human", "head now abcdef0", "superseded: a later round"],
            CheckReasonsJson = ReviewCheckReasonJson.Write(
                [new ReviewCheckReason("check-requires-human", CheckId, CheckTitle, "Major")]),
        };
        using (var db = CreateContext())
        {
            db.ReviewGates.Add(gate);
            new ReviewOutboxCapture().Capture(db);
            using var payload = JsonDocument.Parse(db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Data);
            payload.RootElement.TryGetProperty("reasons", out _).ShouldBeFalse();
            var checks = payload.RootElement.GetProperty("checkReasons");
            checks.GetArrayLength().ShouldBe(1);
            checks[0].GetProperty("checkId").GetString().ShouldBe(CheckId);
            checks[0].GetProperty("title").GetString().ShouldBe(CheckTitle);
        }

        gate.Reasons.ShouldBe(["check SOME_CHECK requires a human", "head now abcdef0", "superseded: a later round"]);

        var bare = ReviewService.ToDto(new ReviewNodeExecution
        {
            Kind = ReviewNodeKind.Code,
            OutputJson = ReviewWalk.ToJson(new ApprovalVerdict(true, [$"check {CheckId} requires a human"], ["author is new to the repo"])),
        });
        bare.CheckReasons.ShouldBeNull();
        ReviewService.ToDto(new ReviewNodeExecution
        {
            Kind = ReviewNodeKind.Code,
            OutputJson = """{"checkReasons":{"not":"an array"}}""",
        }).CheckReasons.ShouldBeNull();
        ReviewService.ToDto(new ReviewNodeExecution { Kind = ReviewNodeKind.Code, OutputJson = "{" }).CheckReasons.ShouldBeNull();

        foreach (var column in new string?[] { null, """{"nope":true}""", "{" })
        {
            using var db = CreateContext();
            db.ReviewGates.Add(new ReviewGate
            {
                Id = Guid.NewGuid(),
                RunId = Guid.NewGuid(),
                Kind = ReviewGateKind.ApprovalGate,
                Status = ReviewQueueItemStatus.Unassigned,
                OpenedAt = DateTime.UtcNow,
                Reasons = ["the workflow routes here"],
                CheckReasonsJson = column,
            });
            new ReviewOutboxCapture().Capture(db);
            using var payload = JsonDocument.Parse(db.ReviewOutboxEvents.Local.ShouldHaveSingleItem().Data);
            payload.RootElement.TryGetProperty("checkReasons", out _).ShouldBeFalse();
            ReviewCheckReasonJson.Read(column).ShouldBeNull();
        }
    }

    private static List<(string Type, string Data)> CaptureLife(ReviewGate gate)
    {
        using var db = CreateContext();
        var captured = new List<(string Type, string Data)>();
        var capture = new ReviewOutboxCapture();

        // Sequence is an identity key and stays 0 until a real save. Leaving that row
        // tracked makes the next DetectChanges refuse a second event with the same key.
        void Take(bool added, Action? edit)
        {
            if (added)
                db.ReviewGates.Add(gate);
            else
                db.ReviewGates.Attach(gate);
            edit?.Invoke();
            capture.Capture(db);
            captured.AddRange(db.ReviewOutboxEvents.Local.Select(row => (row.Type, row.Data)));
            db.ChangeTracker.Clear();
        }

        Take(added: true, edit: null);
        Take(added: false, edit: () => gate.AssigneeLogin = "ada");
        Take(added: false, edit: () => gate.Decision = ReviewGateDecision.Approve);
        Take(added: false, edit: () =>
        {
            gate.Status = ReviewQueueItemStatus.Done;
            gate.Decision = null;
        });
        return captured;
    }

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);

    /// <summary>One repo check that needs a person, one long unverified major check, and an empty diff.</summary>
    private sealed class CheckWalk : IDisposable
    {
        private readonly ServiceProvider _services;
        public ReviewWalk Walk { get; }
        public QuietStore Store { get; }

        private CheckWalk(ServiceProvider services, QuietStore store, ReviewWalk walk)
        {
            _services = services;
            Store = store;
            Walk = walk;
        }

        public WorkflowDefinition Workflow => Walk.Workflow;

        public static CheckWalk Open()
        {
            var host = new ScriptedCodeHost { Capabilities = new ScriptedCodeHost().Capabilities with { CanReadFiles = true } };
            host.Open(7, "Rewire resources", "author", "base", Head, [], "");
            host.FileContents[("base", ".antiphon/review/checks/some-check.md")] = $"""
                ---
                id: {CheckId}
                title: {CheckTitle}
                severity: major
                requiresHuman: true
                ---
                # @model: Check
                A person decides.
                """;
            host.FileContents[("base", ".antiphon/review/checks/unverified-high.md")] = $"""
                ---
                id: {UnverifiedId}
                title: "{UnverifiedTitle}"
                severity: major
                requiresHuman: false
                ---
                # @model: Check
                Left unverified.
                """;

            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            var services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(Options.Create(new ReviewSettings { IncludeSeeds = false }))
                .AddSingleton(new ReviewCheckCatalogue(Options.Create(new ReviewSettings { IncludeSeeds = false }),
                    NullLogger<ReviewCheckCatalogue>.Instance))
                .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
                .BuildServiceProvider();

            var workflow = ReviewWorkflowYaml.LoadDefault();
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(),
                Subject = new ReviewSubject
                {
                    Host = ReviewHost.GitHub,
                    Repo = "acme/widgets",
                    PrNumber = 7,
                    BaseSha = "base",
                    HeadSha = Head,
                },
                Nodes =
                [
                    new ReviewNodeExecution
                    {
                        NodeId = "collate",
                        Status = ReviewNodeStatus.Succeeded,
                        Iteration = 1,
                        Sequence = 0,
                        OutputJson = ReviewWalk.ToJson(new CollateOutput([], [], [UnverifiedId])),
                    },
                    new ReviewNodeExecution
                    {
                        NodeId = "select",
                        Status = ReviewNodeStatus.Succeeded,
                        Iteration = 1,
                        Sequence = 1,
                        OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [],
                        [
                            new CheckSelection(CheckId, CheckTitle, "resources", ReviewSeverity.Major, null, true, "selected"),
                            new CheckSelection(UnverifiedId, UnverifiedTitle, "resources", ReviewSeverity.Major, null, true, "selected"),
                        ])),
                    },
                    new ReviewNodeExecution
                    {
                        NodeId = "needs-human-approval",
                        Status = ReviewNodeStatus.Succeeded,
                        Iteration = 1,
                        Sequence = 2,
                        OutputJson = ReviewWalk.ToJson(new ApprovalVerdict(false, [], ["author is new to the repo"])
                        {
                            Facts = new ReviewFactSet(Head, [], []),
                        }),
                    },
                ],
            };
            var store = new QuietStore();
            var built = new ReviewWalk(services, store, null!, run,
                new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = Head }, workflow, TimeProvider.System);
            return new CheckWalk(services, store, built);
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>The reads this walk makes. Anything else is a fixture gap, not a stored reason.</summary>
    private sealed class QuietStore : IReviewWalkStore
    {
        private readonly List<ReviewGate> _gates = [];
        public IReadOnlyList<ReviewGate> Gates => _gates;

        public IReviewSourcePinStore SourcePins => throw new NotSupportedException();
        public IReviewContextReadStore ContextReads => throw new NotSupportedException();
        public IReviewModelCacheReadStore CacheReads => throw new NotSupportedException();

        public Task LockRunWriteAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public void AddNodeExecution(ReviewNodeExecution execution) { }
        public void AddGate(ReviewGate gate) => _gates.Add(gate);
        public void AddFinding(ReviewFinding finding) => throw new NotSupportedException();
        public void AddFindingEvent(ReviewFindingEvent evt) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct) =>
            Task.FromResult(new List<ReviewFinding>());
        public Task<List<ReviewFinding>> TrackedFindingsWithEventsAsync(ReviewWalkKey walk, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedOpenFindingsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedOpenFindingsWithEventsAsync(ReviewWalkKey walk, List<ReviewFindingStatus> open, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> ConcededDisputesAsync(ReviewRun run, CancellationToken ct) => Task.FromResult(0);
        public Task<Dictionary<string, ReviewFinding>> FindingsByKeyAsync(ReviewWalkKey walk, List<string> keys, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewFinding>> EarlierRoundFindingsAsync(ReviewWalkKey walk, CancellationToken ct) =>
            Task.FromResult(new List<ReviewFinding>());
        public Task<ReviewGate?> TrackedOpenGateAsync(ReviewWalkKey walk, ReviewWalkNodeKey node, CancellationToken ct) =>
            Task.FromResult(_gates.FirstOrDefault(gate => gate.NodeId == node.Id && gate.Status != ReviewQueueItemStatus.Done));
        public Task<ReviewGate?> ApprovingGateAsync(ReviewWalkKey walk, ReviewNodeExecution execution, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<Dictionary<string, ReviewContextPack>> ContextPacksAsync(ReviewWalkKey walk, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewContextPack>> TrackedContextPacksAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) =>
            throw new NotSupportedException();
        public void AddContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public void RemoveContextPack(ReviewContextPack pack) => throw new NotSupportedException();
        public Task DeletePackLedgerAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) => throw new NotSupportedException();
        public void AddPackLedgerEntry(ReviewPackLedgerEntry entry) => throw new NotSupportedException();
        public Task<List<string>> DiffLedgerPathsAsync(ReviewWalkKey walk, int iteration, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> PinTemplateSnapshotAsync(ReviewWalkKey walk, string? original, string candidate, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> TemplateSnapshotAsync(ReviewWalkKey walk, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewEarlierRunRow?> EarlierRunAsync(ReviewWalkKey walk, ReviewSubject subject, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewEarlierVerdictRow>> EarlierVerdictsAsync(ReviewEarlierRunRow earlier, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<List<ReviewEarlierFindingRow>> EarlierFindingsAsync(ReviewWalkKey walk, ReviewSubject subject, string path, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
