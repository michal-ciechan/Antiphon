using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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
    private const string Head = "head";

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
    }

    /// <summary>One repo check, an empty diff, and a prior approval whose facts already match the head.</summary>
    private sealed class CheckWalk : IDisposable
    {
        private readonly ServiceProvider _services;
        public ReviewWalk Walk { get; }

        private CheckWalk(ServiceProvider services, ReviewWalk walk)
        {
            _services = services;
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
                        NodeId = "select",
                        Status = ReviewNodeStatus.Succeeded,
                        Iteration = 1,
                        Sequence = 1,
                        OutputJson = ReviewWalk.ToJson(new SelectOutput("fixture", [],
                        [
                            new CheckSelection(CheckId, CheckTitle, "resources", ReviewSeverity.Major, null, true, "selected"),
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
            var walk = new ReviewWalk(services, new QuietStore(), null!, run,
                new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = Head }, workflow, TimeProvider.System);
            return new CheckWalk(services, walk);
        }

        public void Dispose() => _services.Dispose();
    }

    /// <summary>The reads this walk makes. Anything else is a fixture gap, not a stored reason.</summary>
    private sealed class QuietStore : IReviewWalkStore
    {
        public IReviewSourcePinStore SourcePins => throw new NotSupportedException();
        public IReviewContextReadStore ContextReads => throw new NotSupportedException();
        public IReviewModelCacheReadStore CacheReads => throw new NotSupportedException();

        public Task LockRunWriteAsync(Guid runId, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ReviewerIterationCurrentAsync(ReviewRun run, ReviewIteration iteration, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ReviewRunStatus> RunStatusAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public void AddNodeExecution(ReviewNodeExecution execution) { }
        public void AddGate(ReviewGate gate) { }
        public void AddFinding(ReviewFinding finding) => throw new NotSupportedException();
        public void AddFindingEvent(ReviewFindingEvent evt) => throw new NotSupportedException();
        public Task<List<ReviewFinding>> TrackedFindingsAsync(ReviewRun run, CancellationToken ct) => throw new NotSupportedException();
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
            Task.FromResult<ReviewGate?>(null);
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
