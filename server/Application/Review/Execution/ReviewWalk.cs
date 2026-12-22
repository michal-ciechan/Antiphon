using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

public enum NodeResultKind
{
    Succeeded,
    Failed,

    /// <summary>A gate or wait parked the run; an event or decision completes it.</summary>
    Waiting,

    /// <summary>The node did nothing by design (verify with no chain) and the walk goes on.</summary>
    Skipped,

    /// <summary>A fan-out child is still running elsewhere: the run is queued and polled on the next pass.</summary>
    Polling,
}

/// <summary>How a parked run reads while it waits (design 4.11 and api.md statuses).</summary>
public sealed record ParkState(ReviewRunStatus Status, ReviewStage Stage, ReviewWaitingOn WaitingOn);

/// <summary>A node's result: its outcome (the edge label), summary, outputs and any model usage.</summary>
public sealed record NodeResult(NodeResultKind Kind, string? Outcome, string Summary, object? Output = null, NodeUsage? Usage = null,
    ParkState? Park = null)
{
    /// <summary>
    /// Set when the step failed but its failure policy let it fall back (select includes every
    /// candidate, verify passes findings through): the execution shows failed-continued with this reason.
    /// </summary>
    public string? Degraded { get; init; }

    /// <summary>This result as the fallback of a step that failed with <paramref name="reason"/> and may continue.</summary>
    public NodeResult AsDegraded(string reason) => this with { Kind = NodeResultKind.Succeeded, Degraded = reason };

    public static NodeResult Ok(string? outcome, string summary, object? output = null, NodeUsage? usage = null) =>
        new(NodeResultKind.Succeeded, outcome, summary, output, usage);

    public static NodeResult Fail(string reason, NodeUsage? usage = null, object? output = null) =>
        new(NodeResultKind.Failed, null, reason, output, usage);

    public static NodeResult Wait(string summary, ParkState park, object? output = null) => new(NodeResultKind.Waiting, null, summary, output, Park: park);

    public static NodeResult Skip(string summary, object? output = null) => new(NodeResultKind.Skipped, null, summary, output);

    public ReviewRunStatus? FinalStatus { get; init; }

    public static NodeResult Stop(ReviewRunStatus status, string outcome, string summary, object? output = null) =>
        Ok(outcome, summary, output) with { FinalStatus = status };

    public static NodeResult Poll(string summary) => new(NodeResultKind.Polling, null, summary);
}

/// <summary>
/// What a model-backed node records: the first entry that answered (provider, resolved model,
/// transport, cost basis), and the tokens and cost of every call it made.
/// </summary>
public sealed record NodeUsage(string? Provider, string? Model, ReviewTransport? Transport, long InputTokens, long OutputTokens,
    decimal CostUsd, string CostBasis)
{
    public static NodeUsage From(IReadOnlyList<DecisionCall> calls, decimal cost)
    {
        var first = calls.FirstOrDefault(c => c.Outcome == "ok");
        ReviewTransport? transport = first is not null && Enum.TryParse<ReviewTransport>(first.Transport, ignoreCase: true, out var parsed)
            ? parsed
            : null;
        return new NodeUsage(first?.Provider, first?.ResolvedModel, transport, calls.Sum(c => c.InputTokens), calls.Sum(c => c.OutputTokens),
            cost, first?.CostBasis ?? "actual")
        {
            Calls = calls,
        };
    }

    public IReadOnlyList<DecisionAnswerTrace> AnswerTraces { get; init; } = [];

    /// <summary>
    /// GitHub #128: every chain call behind this usage, in the order made. A Decision or Completion execution stores
    /// them, bounded, as <c>decisionCalls</c> in its output (<see cref="NodeDecisionFields"/>).
    /// </summary>
    public IReadOnlyList<DecisionCall> Calls { get; init; } = [];

    /// <summary>
    /// CARD-2309 D-7: the part of <see cref="CostUsd"/> already booked to the execution and the run while the step ran (verify books
    /// each paid attempt in its own save). The executor adds only the remainder to the run. Zero for every other step.
    /// </summary>
    public decimal PrechargedUsd { get; init; }

    /// <summary>
    /// GitHub #152 follow-up: where the calls' cost came from (<c>cli</c>, <c>price-table</c>, <c>mixed</c>, <c>unpriced</c>), from
    /// the calls that said (a <c>claude-cli</c> dialect's); null when none did.
    /// </summary>
    public string? CostSource => Calls.Aggregate((string?)null, (source, c) => ReviewModelPricing.Combine(source, c.CostSource));

    /// <summary>GitHub #152 follow-up: which tables priced the calls (<see cref="ReviewModelPricing.CombineTable"/>); null when none said.</summary>
    public string? CostTable => Calls.Aggregate((string?)null, (table, c) => ReviewModelPricing.CombineTable(table, c.CostTable));

    public static NodeUsage From(DecisionChainResult result) => From(result.Calls, result.CostUsd) with
    {
        AnswerTraces = result.AnswerTraces,
    };

    public static NodeUsage? Add(NodeUsage? a, NodeUsage? b) => (a, b) switch
    {
        (null, _) => b,
        (_, null) => a,
        _ => a with
        {
            Provider = a.Provider ?? b.Provider,
            Model = a.Model ?? b.Model,
            Transport = a.Transport ?? b.Transport,
            InputTokens = a.InputTokens + b.InputTokens,
            OutputTokens = a.OutputTokens + b.OutputTokens,
            CostUsd = a.CostUsd + b.CostUsd,
            PrechargedUsd = a.PrechargedUsd + b.PrechargedUsd,
            AnswerTraces = [.. a.AnswerTraces, .. b.AnswerTraces],
            Calls = [.. a.Calls, .. b.Calls],
        },
    };
}

/// <summary>
/// CARD-2309: the walk's executor no longer holds the run's claim (another executor took the lease over). The walk's changes were
/// discarded; the walk ends quietly and the run goes on under its new owner.
/// </summary>
public sealed class ClaimLostException(Guid runId)
    : Exception($"Review run {runId}: this executor no longer holds the run's claim; its changes were discarded.")
{
    public Guid RunId { get; } = runId;

    /// <summary>The priced finish refused before the walk could write it.</summary>
    internal VerifyPayment? Payment { get; init; }
}

internal sealed class ApprovalPendingException(Exception? cause = null) : Exception("Approval publication is unconfirmed.", cause);
internal sealed class ApprovalRefusedException : Exception
{
    public ApprovalRefusedException() : base($"status {ReviewWalk.ApprovalStatusContext} not posted: refused or superseded") { }
}

// Saved with the intent on the unfinished node. A retry must not repeat the vote, branch update or drift decision.
internal sealed record ApprovalStep<T>(string Head, CodeHostStatusState State, string Description, string? Outcome,
    string Summary, T Output, NodeUsage? Usage = null, string? Watch = null);

/// <summary>A terminal run refused the walk's changes. A priced finish still needs settlement.</summary>
internal sealed class RunFinishedUnderWalkException(VerifyPayment? payment = null) : Exception
{
    public VerifyPayment? Payment { get; } = payment;
}

/// <summary>The change a walk reviews, from delta: the binding, the range, its files and how it was chosen.</summary>
public sealed record DeltaScope(CodeHostBinding Binding, CodeHostRange Range, IReadOnlyList<CodeHostChangedFile> Files, string Description,
    string? Note)
{
    /// <summary>
    /// GitHub #163: set when a moved base was scoped by interdiff. <see cref="Range"/> is then the whole change, and
    /// <see cref="Files"/> only the files whose PR diff changed against the previous round; <see cref="ReviewWalk.DiffAsync(DeltaScope, CancellationToken)"/>
    /// gives the diff of those files alone.
    /// </summary>
    public DeltaInterdiff? Interdiff { get; init; }
    internal bool IsRelative => Range.IsIncremental || Interdiff is not null;
    internal int RemovedPaths { get; init; }
    internal string? Warning { get; init; }
}

/// <summary>GitHub #163: a moved-base round's interdiff: the previous round's base and head, and how many PR files it left out as unchanged.</summary>
public sealed record DeltaInterdiff(string PreviousBase, string PreviousHead, int Unchanged);

/// <summary>
/// One run's walk: its tracked rows, the iteration being walked, and per-walk caches (the delta
/// scope, the diffs, the check catalogue). Node steps read and write through it.
/// </summary>
public sealed class ReviewWalk(IServiceProvider services, IReviewWalkStore store, IUnitOfWork work, ReviewRun run, ReviewIteration iteration, WorkflowDefinition workflow,
    TimeProvider time)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public const string EntryRun = "Intake";
    public const string BotLogin = "antiphon[bot]";

    private DeltaScope? _scope;
    private CodeHostBinding? _binding;
    private ReviewCheckSet? _checks;
    private readonly Dictionary<string, string?> _diffs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _diffSources = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Sha, string Path), string?> _reviewFiles = new();
    internal const int MaxContextFiles = 64;
    private const int MaxContextDocuments = 192;
    private readonly Dictionary<string, ReviewContextDocument?> _contextDocuments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _relatedDiscoveries = new(StringComparer.Ordinal);
    private IReadOnlyList<CodeHostReviewThread>? _reviewThreads;
    private IReadOnlyList<CodeHostCommit>? _templateCommits;
    private bool _templateCommitsRead;
    private IReadOnlyList<string>? _templateHeadPaths;
    private string? _templatePostingLogin;
    private bool _templatePostingLoginRead;
    private IReadOnlyList<CodeHostChangedFile>? _wholeFiles;
    private AuthorChange? _templateInterdiff;

    public IServiceProvider Services { get; } = services;
    public IReviewWalkStore Store { get; } = store;

    /// <summary>The walk's unit of work: its transactions and its save, over the context its <see cref="Store"/> reads.</summary>
    public IUnitOfWork Work { get; } = work;
    public ReviewRun Run { get; } = run;
    public ReviewIteration Iteration { get; private set; } = iteration;

    /// <summary>The run and iteration the walk is on, for the store's reads.</summary>
    public ReviewWalkKey Key => new(Run, Iteration);

    /// <summary>
    /// CARD-2309: the executor claim this walk runs under; every save is fenced by it. Null for a walk outside the executor (the deck
    /// service, unit fixtures), which is not fenced. The executor always sets it.
    /// </summary>
    public Guid? ClaimId { get; init; }
    private int _persistedIteration = iteration.Iteration;
    private string _acceptedHead = run.Subject.HeadSha;
    private bool _intake;
    internal void AcceptedIntake() => _intake = true;

    internal async Task<bool> SaveReviewerIfCurrentAsync(CancellationToken ct)
    {
        await using var transaction = await Work.BeginAsync(ct, joinExisting: false);
        await Store.LockRunWriteAsync(Run.Id, ct);
        await EnsureClaimHeldAsync(null, ct);
        var current = await Store.ReviewerIterationCurrentAsync(Run, Iteration, ct);
        if (!current)
            return false;
        // CARD-2638: a refresh may have billed a stopped reviewer since the walk read the run.
        await Store.RebaseRunCostAsync(Run, ct);
        await Work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Saves the walk's changes unless the run was closed, merged, or spend-skipped under it (GH-56 D-6). The status is
    /// re-read under the run's write lock, so a close that committed first is never overwritten: the
    /// walk's changes are discarded and false is returned. A close after this commit waits on the lock.
    /// CARD-2309: an executor walk whose claim was taken over discards its changes and throws <see cref="ClaimLostException"/>.
    /// </summary>
    internal Task<bool> SaveIfOpenAsync(CancellationToken ct) => SaveIfOpenAsync(null, ct);

    internal Task<bool> SaveIfOpenAsync(VerifyPayment? payment, CancellationToken ct) =>
        SaveAsync(payment, null, ct);

    private async Task<bool> SaveAsync(VerifyPayment? payment, Func<ReviewApprovalPublisher, Task>? stage, CancellationToken ct)
    {
        // A paid finish must know its own commit outcome before the next provider call.
        await using var transaction = await Work.BeginAsync(ct, joinExisting: payment is null);
        await Store.LockRunWriteAsync(Run.Id, ct);
        await EnsureClaimHeldAsync(payment, ct);
        var status = await Store.RunStatusAsync(Run, ct);
        var publisher = Services.GetService<ReviewApprovalPublisher>();
        if (ReviewRunActivityRule.IsTerminal(status) || publisher is not null
            && !await publisher.Store.CurrentAsync(Run.Id, _persistedIteration, _acceptedHead, ct))
        {
            Work.Discard();
            return false;
        }

        // CARD-2638: preserve stopped reviewer charges under the same lock as the save.
        await Store.RebaseRunCostAsync(Run, ct);
        if (payment is not null)
        {
            if (!payment.IsValid || payment.RunId != Run.Id || payment.ClaimId != ClaimId || !Run.Nodes.Any(n => n.Id == payment.ExecutionId))
                throw new InvalidOperationException("Verify payment does not belong to this claimed walk.");
            await Services.GetRequiredService<IReviewWorkflowExecutorStore>().StageVerifyPaymentAsync(Run, payment, runOnly: false, ct);
        }
        ReviewApprovalIntent? returning = null;
        if (publisher is not null)
        {
            if (Iteration.Iteration != _persistedIteration || ReviewRunActivityRule.IsTerminal(Run.Status))
                await publisher.Store.RetireAsync(Run.Id, ct);
            if (_intake && !ReviewRunActivityRule.IsTerminal(Run.Status))
                returning = await publisher.ReenterAsync(Run, Iteration.Iteration, ct);
            if (stage is not null)
                await stage(publisher);
        }
        await Work.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        _persistedIteration = Iteration.Iteration;
        _acceptedHead = Run.Subject.HeadSha;
        _intake = false;
        if (returning is not null)
            await publisher!.AfterCommitAsync(returning, ct);
        return true;
    }

    /// <summary>
    /// CARD-2309: under the run's write lock, an executor walk (<see cref="ClaimId"/> set) that no longer holds the run's claim
    /// discards its changes and throws <see cref="ClaimLostException"/>. A walk outside the executor is not fenced.
    /// </summary>
    private async Task EnsureClaimHeldAsync(VerifyPayment? payment, CancellationToken ct)
    {
        if (ClaimId is not { } claim || await Store.HoldsClaimAsync(Run.Id, claim, ct))
            return;
        Work.Discard();
        throw new ClaimLostException(Run.Id) { Payment = payment };
    }

    public WorkflowDefinition Workflow { get; } = workflow;
    /// <summary>
    /// The review policy this run reads. GitHub #160: a run whose stamp applied a layer above the instance (org, team, graph,
    /// repo file, run overrides) reads its stamped policy for its whole life; any other run reads the instance policy as before.
    /// </summary>
    public ReviewPolicySettings Policy => (_layeredPolicy ??= new(ReviewPolicyLayering.LayeredPolicyOf(Run.EffectivePolicy))).Value
        ?? Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;

    /// <summary><see cref="Policy"/>, or null when neither a stamped layer nor instance options exist (a bare step-level test host).</summary>
    public ReviewPolicySettings? PolicyOrNull => (_layeredPolicy ??= new(ReviewPolicyLayering.LayeredPolicyOf(Run.EffectivePolicy))).Value
        ?? Services.GetService<IOptions<ReviewPolicySettings>>()?.Value;

    private StrongBox<ReviewPolicySettings?>? _layeredPolicy;

    public DateTime Now() => time.GetUtcNow().UtcDateTime;

    /// <summary>Problems this node noted without failing (a refused commit status); the executor adds them to its summary.</summary>
    public List<string> Warnings { get; } = [];
    internal bool PinTemplates { get; init; }
    internal ReviewTemplateSnapshot? TemplateSnapshot { get; set; }
    internal ReviewTemplateRender? TemplateRender { get; set; }
    internal ReviewExtensionCallCache ExtensionCalls { get; init; } = new();

    /// <summary>
    /// Whether a failure of <paramref name="node"/> lets the run go on: <c>Review:Policy:OnFailure:&lt;node&gt;</c>
    /// when set, else the workflow's <c>onFailure</c> param; the default is stop.
    /// </summary>
    public bool ContinuesOnFailure(WorkflowNode node) => OnFailure(Policy, node) == "continue";

    public static string OnFailure(ReviewPolicySettings policy, WorkflowNode node) =>
        ReviewWorkflowPolicy.OnFailure(policy, node).Value;

    public string EntryNodeId => ReviewWorkflowRouting.Entry(Workflow)?.Id
        ?? throw new InvalidOperationException($"Workflow '{Workflow.Name}' has no entry node.");

    public CodeHostBinding Binding => _binding ??= BindHost();

    private CodeHostBinding BindHost()
    {
        var router = Services.GetRequiredService<CodeHostRouter>();
        var binding = router.Resolve(Run.Subject);
        // GitHub #259: a run pinned by an eval case (GitHub #212) reads its range's files and diffs for the pinned SHAs, so the pack matches
        // the worktree even after the PR moved on or merged.
        if (ReviewIntake.Pin(Run.Nodes) is not null)
            binding = binding with { Target = binding.Target with { PinnedRange = true } };
        return Run.DryRun ? DryRunAware(binding) : router.AuditWrites(binding, Run.Id, HeadSha);
    }

    /// <summary>GitHub #88: a dry run's writes are recorded on the run, never sent.</summary>
    private CodeHostBinding DryRunAware(CodeHostBinding binding) =>
        Run.DryRun ? binding with { Host = new ReviewDryRunCodeHost(binding.Host, Run, Now) } : binding;

    public ICodeHost Host => Binding.Host;

    /// <summary>GH-62 S4: the run's pinned revision changed as a round started; the walk ends so the next one loads the new graph.</summary>
    public bool GraphSwitched { get; set; }

    private CodeHostPullRequest? _pullRequest;
    private bool _pullRequestRead;

    /// <summary>GitHub #71: the PR description from the code host, read once per walk; null when there is none or it cannot be read.</summary>
    public async Task<string?> PullRequestDescriptionAsync(CancellationToken ct) =>
        (await PullRequestAsync(ct))?.Description;

    internal async Task<CodeHostPullRequest?> PullRequestAsync(CancellationToken ct)
    {
        if (_pullRequestRead)
            return _pullRequest;
        try
        {
            _pullRequest = await Host.GetPullRequestAsync(Binding.Target, ct);
        }
        catch (CodeHostException)
        {
            _pullRequest = null;
        }

        _pullRequestRead = true;
        return _pullRequest;
    }

    private ReviewFactSet? _facts;

    /// <summary>
    /// GitHub #117: the change's facts at the accepted head, cached per run: resolved once per walk, and taken from an earlier
    /// needs-human-approval execution of this run at the same head instead of asking the sources again.
    /// </summary>
    public async Task<ReviewFactSet> FactsAsync(CancellationToken ct)
    {
        if (_facts is not null && string.Equals(_facts.HeadSha, HeadSha, StringComparison.OrdinalIgnoreCase))
            return _facts;
        var ids = NodesOf("NeedsHumanApproval");
        var earlier = Run.Nodes
            .Where(n => ids.Contains(n.NodeId) && n.ItemKey == null && n.Status == ReviewNodeStatus.Succeeded)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(n => Output<ApprovalVerdict>(n)?.Facts)
            .FirstOrDefault(f => f is not null && string.Equals(f.HeadSha, HeadSha, StringComparison.OrdinalIgnoreCase));
        if (earlier is not null)
            return _facts = earlier;

        var settings = Policy.ForRepo(Run.Subject.Repo).Policy.Facts;
        var files = await Host.ListChangedFilesAsync(Binding.Target, WholeRange, ct);
        ReviewFactsResolver.PullRequestText? text = null;
        if (!string.IsNullOrWhiteSpace(settings?.ChangeTicketPattern))
            text = new(Run.Subject.Title, await PullRequestDescriptionAsync(ct), Run.Subject.HeadRef);
        return _facts = await Services.GetRequiredService<ReviewFactsResolver>()
            .ResolveAsync(Run.Subject.Repo, HeadSha, settings, files.Select(f => f.Path).ToList(), text, ct);
    }

    /// <summary>The recipient backlink to this run, or null without a valid public base URL.</summary>
    public string? PublicRunLink =>
        ReviewRunUrl.Link(Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, Run.Id);

    /// <summary>
    /// The recipient backlink to one finding of this run, or null without a valid public base URL. GitHub #317: followed by the link to
    /// the finding's deck, unless finding decks are off for the run (<c>deck.kinds.finding</c> or <c>deck.generation</c> never).
    /// </summary>
    public string? PublicFindingLink(string findingKey)
    {
        var publicBaseUrl = Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl;
        if (ReviewRunUrl.FindingLink(publicBaseUrl, Run.Id, findingKey) is not { } link)
            return null;
        return Deck.ReviewDeckSteps.SettingOf(this, Deck.ReviewDeckKinds.Finding).Disabled
            ? link
            : $"{link} · {ReviewRunUrl.FindingDeckLink(publicBaseUrl, Run.Id, findingKey)}";
    }

    /// <summary>
    /// GitHub #202: links check ids in this run's PR comments to their detail pages, titled from the run's latest check selection; null
    /// without a valid public base URL (the comments keep plain ids).
    /// </summary>
    public ReviewCheckLinks? CheckLinks()
    {
        var baseUrl = Services?.GetService<IOptions<ReviewSettings>>()?.Value.PublicBaseUrl;
        if (ReviewRunUrl.Root(baseUrl) is null)
            return null;
        var selection = Output<SelectOutput>(LatestAnywhereOf(ReviewWorkflowSteps.SelectChecks, n => n.OutputJson is not null));
        return ReviewCheckLinks.For(baseUrl, Run.Id, selection?.Candidates.Select(c => (c.Id, c.Title)));
    }

    /// <summary>The head the run accepts now: the pinned head, moved forward by a base-only branch update.</summary>
    public string HeadSha => Run.Subject.HeadSha.Length > 0 ? Run.Subject.HeadSha : Iteration.HeadSha ?? "";

    public void MoveTo(ReviewIteration next)
    {
        Iteration = next;
        _scope = null;
        _diffs.Clear();
        _diffSources.Clear();
        _reviewFiles.Clear();
        _contextDocuments.Clear();
        _relatedDiscoveries.Clear();
        _reviewThreads = null;
        _templateCommitsRead = false;
        _templateHeadPaths = null;
        _templatePostingLoginRead = false;
        _wholeFiles = null;
        _templateInterdiff = null;
        _pullRequestRead = false;
    }

    /// <summary>The latest top-level execution of the iteration: where the walk stands.</summary>
    public ReviewNodeExecution? Frontier() => FrontierOf(Run, Iteration.Iteration);

    internal static ReviewNodeExecution? FrontierOf(ReviewRun run, int iteration) => run.Nodes
        .Where(n => n.Iteration == iteration && n.ItemKey == null)
        .OrderByDescending(n => n.Sequence)
        .ThenByDescending(n => n.StartedAt ?? DateTime.MaxValue)
        .FirstOrDefault();

    /// <summary>The latest execution of <paramref name="nodeId"/> in the iteration (top-level unless <paramref name="itemKey"/> is given).</summary>
    public ReviewNodeExecution? Latest(string nodeId, string? itemKey = null, int? iteration = null) => Run.Nodes
        .Where(n => n.NodeId == nodeId && n.Iteration == (iteration ?? Iteration.Iteration) && n.ItemKey == itemKey)
        .MaxBy(n => n.Sequence);

    /// <summary>The latest top-level execution in the iteration of any node whose yaml <c>run</c> is <paramref name="run"/>.</summary>
    public ReviewNodeExecution? LatestOf(string run) => Workflow.Nodes.Where(n => n.Run == run)
        .Select(n => Latest(n.Id)).OfType<ReviewNodeExecution>().MaxBy(n => n.Sequence);

    /// <summary>The node ids whose yaml <c>run</c> is <paramref name="run"/>.</summary>
    public IReadOnlyList<string> NodesOf(string run) => Workflow.Nodes.Where(n => n.Run == run).Select(n => n.Id).ToList();

    /// <summary>The latest top-level execution in any iteration of a node whose yaml <c>run</c> is <paramref name="run"/>.</summary>
    public ReviewNodeExecution? LatestAnywhereOf(string run, Func<ReviewNodeExecution, bool>? where = null)
    {
        var ids = NodesOf(run);
        return Run.Nodes.Where(n => ids.Contains(n.NodeId) && n.ItemKey == null && (where is null || where(n)))
            .OrderBy(n => n.Iteration).ThenBy(n => n.Sequence)
            .LastOrDefault();
    }

    /// <summary>The top-level execution created just before <paramref name="execution"/> in its iteration.</summary>
    public ReviewNodeExecution? Before(ReviewNodeExecution execution) => Run.Nodes
        .Where(n => n.Iteration == execution.Iteration && n.ItemKey == null && n.Sequence < execution.Sequence)
        .MaxBy(n => n.Sequence);

    public int NextSequence() => Run.Nodes.Select(n => n.Sequence).DefaultIfEmpty(0).Max() + 1;

    /// <summary>A new Pending execution, added through the context (see <c>ReviewService.Apply</c> on client-set keys).</summary>
    public ReviewNodeExecution NewExecution(string nodeId, ReviewNodeKind kind, string? itemKey = null)
    {
        var execution = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(),
            RunId = Run.Id,
            NodeId = nodeId,
            Iteration = Iteration.Iteration,
            Sequence = NextSequence(),
            Kind = kind,
            ItemKey = itemKey,
            Status = ReviewNodeStatus.Pending,
        };
        Store.AddNodeExecution(execution);
        if (!Run.Nodes.Contains(execution))
            Run.Nodes.Add(execution);
        return execution;
    }

    public static string ToJson(object value) => JsonSerializer.Serialize(value, Json);

    public static T? Output<T>(ReviewNodeExecution? execution) where T : class =>
        execution?.OutputJson is { Length: > 0 } json ? JsonSerializer.Deserialize<T>(json, Json) : null;

    /// <summary>
    /// The iteration's checks, loaded once per walk at the base SHA (design 9, D-8). GitHub #165: a run with its own check set
    /// (<see cref="Overrides"/>) reads its checks folder in place of the instance one and keeps only its check ids.
    /// </summary>
    public async Task<ReviewCheckSet> ChecksAsync(CancellationToken ct)
    {
        if (_checks is not null)
            return _checks;
        var overrides = Overrides;
        // GitHub #174: the run's layer bundles (org, team, facets, repo) add, replace and patch checks between the instance and the repo.
        var bundles = await BundlesAsync(ct);
        var set = await Services.GetRequiredService<ReviewCheckCatalogue>().LoadAsync(Binding, Iteration.BaseSha ?? Run.Subject.BaseSha, ct,
            overrides?.ChecksFolder, bundles.Count == 0 ? null : bundles);
        if (BundleProblems.Count > 0)
            set = set with { Problems = [.. set.Problems, .. BundleProblems] };
        // GitHub #176: each check the layers patched by anchor, as resolved, on the run's stamp.
        foreach (var prompt in set.Prompts)
            RecordPrompt(prompt);
        // GitHub #177: each layer's checks patch, with its lock state, on the run's stamp.
        RecordItems(set.LayerItems);
        // GitHub #179: each change to a check a guard refused (and a run check list that would leave a locked check out) on the stamp.
        RecordGuards(set.Guards);
        if (overrides is null)
            return _checks = set;
        var applied = overrides.Apply(set, await GuardsAsync(ct));
        RecordGuards(applied.Guards.Except(set.Guards).ToList());
        return _checks = applied;
    }

    private Layers.ReviewGuardSet? _guards;

    /// <summary>GitHub #179: the guards in force for this run: the instance's and each of its stamped layers' <c>layer.yaml</c> guards.</summary>
    public async Task<Layers.ReviewGuardSet> GuardsAsync(CancellationToken ct)
    {
        if (_guards is not null)
            return _guards;
        _guards = Layers.ReviewGuardSet.From(Services.GetService<IOptions<ReviewSettings>>()?.Value.Layers, await BundlesAsync(ct),
            Services.GetService<IOptions<ReviewPolicySettings>>()?.Value.Guards);
        // A guard entry that does not read is reported on the step, never ignored.
        Warnings.AddRange(_guards.Problems.Where(p => !Warnings.Contains(p)).ToList());
        return _guards;
    }

    /// <summary>
    /// GitHub #179: records guard decisions (a refused change, a raised model route) on the run's stamp; a run with no layer bundle gets a
    /// stamp that only carries them. Each is a warning on the step too.
    /// </summary>
    internal void RecordGuards(IReadOnlyList<Layers.ReviewGuardDecision> decisions)
    {
        if (decisions.Count == 0)
            return;
        var stamp = Layers.ReviewConfigBundleStamp.Read(Run.ConfigBundles) ?? Layers.ReviewConfigBundleStamp.ForGuards();
        var json = stamp.WithGuards(decisions).ToJson();
        if (!string.Equals(json, Run.ConfigBundles, StringComparison.Ordinal))
            Run.ConfigBundles = json;
        Warnings.AddRange(decisions.Select(d => d.Describe()).Where(d => !Warnings.Contains(d)).ToList());
    }

    private IReadOnlyList<Layers.ReviewBundle>? _bundles;

    /// <summary>GitHub #174: what reading the run's stamped bundles reported (a bundle left out, a hash that changed); empty for none.</summary>
    internal List<string> BundleProblems { get; } = [];

    /// <summary>
    /// GitHub #174: the layer bundles stamped on the run at intake (<c>ReviewRuns.ConfigBundles</c>), read once per walk at the stamped
    /// commits; the repo bundle at the iteration's base SHA. Empty for a run with no stamp (no bundle configured): today's behaviour.
    /// </summary>
    public async Task<IReadOnlyList<Layers.ReviewBundle>> BundlesAsync(CancellationToken ct)
    {
        if (_bundles is not null)
            return _bundles;
        if (Layers.ReviewConfigBundleStamp.Read(Run.ConfigBundles) is not { Bundles.Count: > 0 } stamp
            || Services.GetService<Layers.ReviewLayerResolver>() is not { } resolver)
            return _bundles = [];
        // GitHub #177: the items intake flagged (a workflow overlay kept at its last merged nodes or left out) ask for their re-merge.
        RequestReMerges(stamp.Items ?? []);
        // GitHub #192: with the run's candidate files (an eval variant's learn proposal patch) written into their layers again.
        return _bundles = await resolver.LoadAsync(stamp, Binding, Iteration.BaseSha ?? Run.Subject.BaseSha, BundleProblems, ct, Overrides?.Files);
    }

    /// <summary>
    /// GitHub #176: records one prompt as the run resolved it (its sections' provenance and what each anchored patch did) on the run's
    /// stamp, in place of that prompt's earlier entry. A run with no stamp (no bundle configured) has no patches and records nothing.
    /// GitHub #177: with each patch file's lock state as a stamp item.
    /// </summary>
    internal void RecordPrompt(Layers.ReviewPromptStampEntry entry)
    {
        if (Layers.ReviewConfigBundleStamp.Read(Run.ConfigBundles) is not { } stamp)
            return;
        var updated = stamp.WithPrompt(entry);
        var json = updated.ToJson();
        if (!string.Equals(json, Run.ConfigBundles, StringComparison.Ordinal))
            Run.ConfigBundles = json;
        RequestReMerges(updated.Items?.Where(i => entry.Items.Any(e => e.Key == i.Key)) ?? []);
    }

    /// <summary>
    /// GitHub #177 point 5: records layer items (their lock state and what the run did) on the run's stamp, in place of the same items'
    /// earlier states; a flagged item asks the watcher for its re-merge. A run with no stamp records nothing.
    /// </summary>
    internal void RecordItems(IReadOnlyList<Layers.ReviewLayerItemState> items)
    {
        if (items.Count == 0 || Layers.ReviewConfigBundleStamp.Read(Run.ConfigBundles) is not { } stamp)
            return;
        var updated = stamp.WithItems(items);
        var json = updated.ToJson();
        if (!string.Equals(json, Run.ConfigBundles, StringComparison.Ordinal))
            Run.ConfigBundles = json;
        var keys = items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        RequestReMerges(updated.Items?.Where(i => keys.Contains(i.Key)) ?? []);
    }

    /// <summary>GitHub #177: asks the source watcher (GitHub #68) to re-merge the watched upstream of each flagged item.</summary>
    private void RequestReMerges(IEnumerable<Layers.ReviewLayerItemState> items)
    {
        if (Services.GetService<ReviewSourceWatcher>() is not { } watcher)
            return;
        foreach (var item in items.Where(i => i.ReMerge is not null && Layers.ReviewDriftStates.Flags(i.State)))
            watcher.RequestReMerge(item.ReMerge!, item.Describe());
    }

    private IReadOnlyDictionary<string, string>? _configKinds;
    private bool _configKindsRead;

    /// <summary>
    /// GitHub #177 point 5: the per-kind hashes of the run's layer bundles (its stamp's <c>kinds</c>), which the model-call cache keys
    /// take; null for a run with no bundles (its keys are as before).
    /// </summary>
    public IReadOnlyDictionary<string, string>? ConfigKinds
    {
        get
        {
            if (!_configKindsRead)
            {
                _configKinds = Layers.ReviewConfigBundleStamp.Read(Run.ConfigBundles) is { Bundles.Count: > 0, Kinds: { Count: > 0 } kinds } ? kinds : null;
                _configKindsRead = true;
            }

            return _configKinds;
        }
    }

    private StrongBox<ReviewRunOverrides?>? _overrides;

    /// <summary>GitHub #165: this run's own layers outside the policy (an eval variant's check set, chains and reviewer routing); null for none.</summary>
    public ReviewRunOverrides? Overrides => (_overrides ??= new(ReviewRunOverrides.Read(Run.RunOverrides))).Value;

    /// <summary>GitHub #165: the chain <paramref name="node"/> runs: the run's own chain for the step's family when set, else the step's.</summary>
    internal string ChainName(WorkflowNode node) => ReviewWorkflowSteps.ChainName(node, Overrides);

    private Layers.ReviewBundleModelResolution? _reviewModels;

    /// <summary>The reviewer settings, tier aliases and routing provenance of this walk's pinned bundles and overrides.</summary>
    internal async Task<Layers.ReviewBundleModelResolution> ReviewModelsAsync(CancellationToken ct) =>
        _reviewModels ??= Layers.ReviewBundleModels.Resolve(Services.GetService<IOptions<ReviewReviewerSettings>>()?.Value, await BundlesAsync(ct),
            Services.GetService<IOptions<ReviewAgentSettings>>()?.Value ?? new ReviewAgentSettings(), Overrides?.Reviewers);

    internal Task<string?> ReadPinnedReviewFileAsync(string path, CancellationToken ct) =>
        ReadReviewFileAsync(WholeRange.BaseSha, path, ct);

    /// <summary>GitHub #315: a file's bytes at <paramref name="sha"/> (a deck's screenshot), at most <paramref name="maxBytes"/>; null when unread.</summary>
    internal async Task<byte[]?> ReadReviewFileBytesAsync(string sha, string path, int maxBytes, CancellationToken ct)
    {
        if (!Host.Capabilities.CanReadFiles || string.IsNullOrEmpty(sha))
            return null;
        try
        {
            return await Host.ReadFileBytesAsync(Binding.Target, sha, path, maxBytes, ct).WaitAsync(ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported or CodeHostFailureKind.TooLarge
                                           or CodeHostFailureKind.InvalidRequest)
        {
            return null;
        }
    }

    internal async Task<string?> ReadReviewFileAsync(string sha, string path, CancellationToken ct)
    {
        if (!Host.Capabilities.CanReadFiles || string.IsNullOrEmpty(sha))
            return null;

        var key = (sha, path);
        if (_reviewFiles.TryGetValue(key, out var cached))
            return cached;

        string? content;
        try
        {
            content = await Host.ReadFileAsync(Binding.Target, sha, path, ct).WaitAsync(ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported or CodeHostFailureKind.TooLarge)
        {
            content = null;
        }
        if (_reviewFiles.Count < 128 && (content?.Length ?? 0) <= 256_000)
            _reviewFiles[key] = content;
        return content;
    }

    internal async Task<IReadOnlyList<CodeHostReviewThread>> ReviewThreadsAsync(CancellationToken ct) =>
        _reviewThreads ??= await Host.ListReviewThreadsAsync(Binding.Target, ct).WaitAsync(ct);

    internal async Task<IReadOnlyList<CodeHostCommit>?> TemplateCommitsAsync(CancellationToken ct)
    {
        if (!_templateCommitsRead)
        {
            _templateCommits = await Host.ListCommitsAsync(Binding.Target, WholeRange.BaseSha, WholeRange.HeadSha, ct);
            _templateCommitsRead = true;
        }
        return _templateCommits;
    }

    private readonly Dictionary<(CodeHostTemplateEvidence Kind, string Sha), IReadOnlyList<string>?> _templateEvidence = [];
    private IReadOnlyList<ShippedBump>? _templateBumps;
    private IReadOnlyList<ShippedRange>? _templateBumpRanges;

    internal async Task<IReadOnlyList<string>?> TemplateEvidenceAsync(CodeHostTemplateEvidence kind, string sha, CancellationToken ct)
    {
        var key = (kind, sha);
        if (_templateEvidence.TryGetValue(key, out var value))
            return value;

        try
        {
            value = await Host.ReadTemplateEvidenceAsync(Binding.Target, kind, sha, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.Unsupported or CodeHostFailureKind.NotFound
            or CodeHostFailureKind.Rejected or CodeHostFailureKind.InvalidRequest)
        {
            value = null;
        }

        if (_templateEvidence.Count < 64)
            _templateEvidence.Add(key, value);
        return value;
    }

    internal async Task<IReadOnlyList<ShippedBump>> TemplateBumpsAsync(CancellationToken ct)
    {
        if (_templateBumps is not null)
            return _templateBumps;
        var policy = Policy.ForRepo(Run.Subject.Repo).Policy;
        IReadOnlyList<ReviewShippedSource> sources = policy.ShippedSources ?? [];
        // CARD-2418 (D-5): Chart.yaml dependencies and kustomize images map each entry name to its own source repo.
        IReadOnlyList<ReviewShippedNamedSource> named = policy.ShippedNamedSources ?? [];
        if (sources.Count == 0 && named.Count == 0)
            return _templateBumps = [];
        IReadOnlyList<ShippedBump> detected = Host.Capabilities.CanReadFiles
            ? await ReviewShippedChanges.DetectAsync(Host, Binding.Target,
                WholeRange, await Host.ListChangedFilesAsync(Binding.Target, WholeRange, ct), sources, named, ct)
            : [];
        // CARD-2418 (D-3): a compare link in the body the walk already read is a bump too; the link is never requested.
        var links = ReviewShippedLinks.LinkBumps(await PullRequestDescriptionAsync(ct));
        return _templateBumps = detected.Concat(links).DistinctBy(b => (b.SourceRepo, b.FromRef, b.ToRef)).ToList();
    }

    internal async Task<IReadOnlyList<ShippedRange>> TemplateBumpRangesAsync(CancellationToken ct)
    {
        if (_templateBumpRanges is not null)
            return _templateBumpRanges;
        var bumps = await TemplateBumpsAsync(ct);
        return _templateBumpRanges = bumps.Count == 0 ? [] : await ReviewShippedChanges.ResolveAsync(
            Services.GetRequiredService<CodeHostRouter>(), Run.Subject.Host, bumps, ct, Services.GetService<IImageRevisionReader>());
    }

    internal async Task<string?> TemplatePostingLoginAsync(CancellationToken ct)
    {
        if (!_templatePostingLoginRead)
        {
            _templatePostingLogin = await Host.GetPostingLoginAsync(Binding.Target, ct);
            _templatePostingLoginRead = true;
        }
        return _templatePostingLogin;
    }

    internal async Task<IReadOnlyList<string>?> TemplateHeadPathsAsync(CancellationToken ct)
    {
        if (!Host.Capabilities.CanReadFiles || string.IsNullOrEmpty(WholeRange.HeadSha))
            return null;
        return _templateHeadPaths ??= (await Host.ListFilesAsync(Binding.Target, WholeRange.HeadSha, "", ct))
            .Order(StringComparer.Ordinal).ToArray();
    }

    internal async Task<IReadOnlyList<ReviewVerifyUnits.Unit>> ContextUnitsAsync(string path, CancellationToken ct) =>
        (await ContextDocumentAsync(path, ct))?.Units ?? [];

    internal async Task<ReviewContextDocument?> ContextDocumentAsync(string path, CancellationToken ct)
    {
        if (_contextDocuments.TryGetValue(path, out var cached))
            return cached;
        if (_contextDocuments.Count >= MaxContextDocuments)
            return null;

        string? content;
        try
        {
            content = await ReadReviewFileAsync(WholeRange.HeadSha, path, ct);
        }
        catch (CodeHostException)
        {
            content = null;
        }
        ReviewContextDocument? document = null;
        if (content is { Length: <= 256_000 } && !string.IsNullOrWhiteSpace(content) && !content.Contains('\0'))
        {
            var text = content.ReplaceLineEndings("\n");
            var maxChars = (Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Splitters.MaxUnitTokens ?? 1500) * 4;
            var parsed = Services.GetServices<IReviewUnitSplitter>().FirstOrDefault(splitter => splitter.Supports(path))
                ?.Parse(path, text, maxChars, ct) ?? new ReviewUnitParse([], [], []);
            var units = ReviewVerifyUnits.Split(path, text, maxChars, parsed.Spans, ct).ToArray();
            document = new(text, parsed, units, ReviewVerifyUnits.Words(text));
        }
        return _contextDocuments[path] = document;
    }

    internal async Task<IReadOnlyList<string>> RelatedPathsAsync(IEnumerable<string> checkIds, CancellationToken ct,
        DeltaScope? scope = null, string? anchorPath = null)
    {
        var ids = checkIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checks = (await ChecksAsync(ct)).Checks.Where(check => ids.Contains(check.Id)).ToArray();
        if (checks.Length == 0 && anchorPath is null)
            return [];
        var declarations = checks.SelectMany(check => check.RelatedFiles)
            .Where(path => path.Length <= 1024 && path.Split('/').All(segment => segment is not ("" or "." or ".."))
                && !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).ToArray();
        var literals = declarations.Where(path => !path.Contains('*')).Take(ReviewRelatedFiles.MaxRelatedPaths).ToArray();
        var globs = declarations.Where(path => path.Contains('*')).ToArray();
        if (literals.Length == ReviewRelatedFiles.MaxRelatedPaths || !Host.Capabilities.CanReadFiles
            || (globs.Length == 0 && scope is null))
            return literals;

        IReadOnlyList<string>? headPaths;
        try
        {
            headPaths = await TemplateHeadPathsAsync(ct);
        }
        catch (CodeHostException)
        {
            return literals.ToArray();
        }

        var matcher = new Matcher(StringComparison.Ordinal);
        foreach (var glob in globs)
            matcher.AddInclude(glob);
        var declared = literals.Concat((headPaths ?? []).Where(path => matcher.Match(path).HasMatches))
            .Distinct(StringComparer.Ordinal).Take(ReviewRelatedFiles.MaxRelatedPaths).ToArray();
        if (scope is null || headPaths is null || declared.Length == ReviewRelatedFiles.MaxRelatedPaths)
            return declared;

        var changed = scope.Files.Select(file => file.Path).Order(StringComparer.Ordinal).ToArray();
        var existing = scope.Files.Where(file => file.Status != CodeHostFileStatus.Deleted).ToArray();
        var sections = ReviewDiffAnchors.Sections(await DiffAsync(scope, ct));
        var matched = existing.Where(file => checks.Any(check => ReviewSelectionSteps.MatchesContextPath(
            check, file.Path, sections.GetValueOrDefault(file.Path)))).ToArray();
        var hasPathTriggers = checks.Any(check => check.Triggers.Globs.Count + check.Triggers.Languages.Count
            + check.Triggers.Symbols.Count > 0);
        var seeds = (hasPathTriggers ? matched : existing)
            .OrderByDescending(file => (long)file.Additions + file.Deletions).ThenBy(file => file.Path, StringComparer.Ordinal)
            .Select(file => file.Path);
        if (anchorPath is not null)
            seeds = [anchorPath];
        var orderedSeeds = seeds.Concat(declared).Where(ReviewRelatedFiles.IsSource)
            .Distinct(StringComparer.Ordinal).Take(ReviewRelatedFiles.MaxSeeds).ToArray();
        var key = ToJson(new { scope.Range, Seeds = orderedSeeds });
        if (!_relatedDiscoveries.TryGetValue(key, out var discovered))
        {
            discovered = await ReviewRelatedFiles.DiscoverAsync(this, orderedSeeds, headPaths, changed, ct);
            if (_relatedDiscoveries.Count < MaxContextFiles)
                _relatedDiscoveries[key] = discovered;
        }
        return declared.Concat(discovered).Distinct(StringComparer.Ordinal).Take(ReviewRelatedFiles.MaxRelatedPaths).ToArray();
    }

    internal async Task<IReadOnlyList<CodeHostChangedFile>> WholeFilesAsync(CancellationToken ct) =>
        _wholeFiles ??= await Host.ListChangedFilesAsync(Binding.Target,
            WholeRange with { SinceSha = WholeRange.BaseSha }, ct);

    internal async Task<AuthorChange?> TemplateInterdiffAsync(CancellationToken ct)
    {
        if (_templateInterdiff is not null)
            return _templateInterdiff;
        var previous = PreviousReviewedIteration();
        if (previous?.HeadSha is not { Length: > 0 } since
            || string.Equals(since, WholeRange.HeadSha, StringComparison.OrdinalIgnoreCase))
            return null;

        // Only use proven patch-ID matches for a rewritten history. The template's normal
        // scope already supplies the range or whole-change fallback when matching fails.
        return _templateInterdiff = await ReviewAuthorChange.ComputeAsync(Host, Binding.Target, WholeRange.BaseSha,
            previous.BaseSha, since, WholeRange.HeadSha, 10, [], ct);
    }

    private ReviewIteration? PreviousReviewedIteration() => PreviousReviewedIteration(Iteration.Iteration);

    /// <summary>The last iteration before <paramref name="before"/> whose change was reviewed (see <see cref="ReviewedIterations"/>).</summary>
    internal ReviewIteration? PreviousReviewedIteration(int before)
    {
        var reviewed = ReviewedIterations();
        return Run.Iterations.Where(i => i.Iteration < before && i.HeadSha != null && reviewed.Contains(i.Iteration))
            .MaxBy(i => i.Iteration);
    }

    /// <summary>
    /// CARD-2523: the steps that end the review of a round's change. Publish posts the reviewers' findings at the round's head;
    /// needs-human-approval follows a clean route, or a simple change its rules fully explained (GitHub #86).
    /// </summary>
    private static readonly string[] ReviewedSteps = ["Publish", "NeedsHumanApproval"];

    /// <summary>
    /// CARD-2523: the iterations whose change was reviewed: a top-level <see cref="ReviewedSteps"/> execution in them succeeded (or
    /// failed and continued). An iteration that only intook its head (a round still queued when the head moved again) is not one,
    /// so the next round's delta never treats its head as reviewed.
    /// </summary>
    private HashSet<int> ReviewedIterations()
    {
        var ids = ReviewedSteps.SelectMany(NodesOf).ToHashSet(StringComparer.Ordinal);
        return Run.Nodes.Where(n => n.ItemKey == null && ids.Contains(n.NodeId)
                && n.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.FailedContinued)
            .Select(n => n.Iteration).ToHashSet();
    }

    /// <summary>
    /// The unified diff over <paramref name="range"/>, or null when nothing will render it. GitHub #295: GitHub refuses a pull request's
    /// diff past 300 files (406 too large) while <c>compare/{base}...{head}</c> still renders it, so a refused pull request diff is read
    /// from compare, then (GitHub #296) from the changed files' patches, then from the server's git mirror (the reviewers' checkout source);
    /// <see cref="DiffSourceOf"/> says which.
    /// </summary>
    public async Task<string?> DiffAsync(CodeHostRange range, CancellationToken ct)
    {
        var key = DiffKey(range);
        if (_diffs.TryGetValue(key, out var cached))
            return cached;
        var (diff, source) = await FetchDiffAsync(range, ct);
        _diffSources[key] = source;
        return _diffs[key] = diff;
    }

    /// <summary>GitHub #295: where <see cref="DiffAsync(CodeHostRange, CancellationToken)"/> read <paramref name="range"/>'s diff, once read.</summary>
    public string? DiffSourceOf(CodeHostRange range) => _diffSources.GetValueOrDefault(DiffKey(range));

    private static string DiffKey(CodeHostRange range) => $"{range.BaseSha}|{range.HeadSha}|{range.SinceSha}";

    private async Task<(string? Diff, string Source)> FetchDiffAsync(CodeHostRange range, CancellationToken ct)
    {
        var target = Binding.Target;
        var pullRequest = Run.Subject.Host == ReviewHost.GitHub && !range.IsIncremental && !target.PinnedRange && target.PrNumber is not null;
        try
        {
            return (await Host.GetDiffAsync(target, range, ct), pullRequest ? ReviewDiffSources.PullRequest : ReviewDiffSources.Host);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.TooLarge)
        {
        }

        if (pullRequest)
        {
            try
            {
                // A pinned target reads the range's compare (GitHub #259), which GitHub renders past the pull request diff's file cap.
                return (await Host.GetDiffAsync(target with { PinnedRange = true }, range, ct), ReviewDiffSources.Compare);
            }
            catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.TooLarge)
            {
            }
        }

        // GitHub #296: then the changed files' patches; patches that leave a changed file out lose to the git mirror, and are used when
        // it renders nothing (the coverage counts the files without diff text).
        CodeHostPatchDiff? patches = null;
        try
        {
            patches = await Host.GetPatchDiffAsync(target, range, ct);
        }
        catch (CodeHostException)
        {
        }

        if (patches is { Diff.Length: > 0, Missing.Count: 0 })
            return (patches.Diff, ReviewDiffSources.Patches);
        if (await MirrorDiffAsync(range, ct) is { } mirrored)
            return (mirrored, ReviewDiffSources.Mirror);
        return patches is { Diff.Length: > 0 } ? (patches.Diff, ReviewDiffSources.Patches) : (null, ReviewDiffSources.None);
    }

    /// <summary>
    /// GitHub #295: the range's diff from the repo's configured local path or the server's bare mirror (<c>Review:Agents:MirrorRoot</c>,
    /// created and fetched as for a reviewer's checkout); null for a host or server without one, or when git cannot render it (a warning).
    /// </summary>
    private async Task<string?> MirrorDiffAsync(CodeHostRange range, CancellationToken ct)
    {
        if (Run.Subject.Host != ReviewHost.GitHub || Services.GetService<IReviewCheckout>() is not { } checkout
            || Services.GetService<IOptions<ReviewAgentSettings>>()?.Value is not { } agents)
            return null;
        var mirror = ReviewAgentSettings.MirrorPath(agents.MirrorRoot, Run.Subject.Repo);
        var path = agents.FindRepo(Run.Subject.Repo)?.LocalPath is { Length: > 0 } configured ? configured : mirror;
        if (path is null)
            return null;
        try
        {
            return await checkout.DiffAsync(path, new ReviewCheckoutRemote(Run.Subject.Repo, CreateMirror: path == mirror), Run.Subject.PrNumber,
                range.SinceSha ?? range.BaseSha, range.HeadSha, ct);
        }
        catch (ReviewAgentRunnerException ex)
        {
            Warnings.Add($"the git mirror could not render the diff the code host refused: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// GitHub #163: the diff of <paramref name="scope"/>: its range's diff, limited to the scope's files when a PR membership check or interdiff narrowed
    /// them; null when the host will not render it (too large).
    /// </summary>
    public async Task<string?> DiffAsync(DeltaScope scope, CancellationToken ct)
    {
        if (scope.RemovedPaths > 0 && scope.Files.Count == 0)
            return "";
        var diff = await DiffAsync(scope.Range, ct);
        if (diff is null || (scope.Interdiff is null && scope.RemovedPaths == 0))
            return diff;
        var paths = scope.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return string.Concat(ReviewDiffAnchors.Sections(diff).Where(s => paths.Contains(s.Key)).Select(s => s.Value));
    }

    /// <summary>The whole change this iteration reviews: base to head.</summary>
    public CodeHostRange WholeRange => new(Iteration.BaseSha ?? Run.Subject.BaseSha, Iteration.HeadSha ?? Run.Subject.HeadSha);

    /// <summary>
    /// Sets a commit status on <paramref name="sha"/> (the accepted head by default) when the host
    /// supports statuses (design 4.11); a host without them is skipped.
    /// </summary>
    public async Task<bool> SetStatusAsync(string context, CodeHostStatusState state, string description, CancellationToken ct, string? sha = null)
    {
        if (!Host.Capabilities.SupportsCommitStatuses || Run.Subject.Host != ReviewHost.GitHub)
            return false;
        if (context == ApprovalStatusContext && !Run.DryRun)
            return await SetApprovalAsync(state, description, sha ?? HeadSha, ct);

        // GH-59: one URL rule with Publish and the withdrawal status; a loopback or invalid base gives no link.
        var link = ReviewRunUrl.Create(Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, Run.Id);
        // GitHub #356: a repository that refused a status write because the reviewer account cannot write there is skipped for a while,
        // with one line per walk instead of a warning per write. Review:Policy:StatusesRequired still fails the step.
        if (await Host.StatusWritesRefusedAsync(Binding.Target, ct) is { } refused)
        {
            if (Policy.StatusesRequired)
                throw new CodeHostException(CodeHostFailureKind.Rejected, $"status {context} not posted: {refused}");
            if (!_statusRefusalNoted)
            {
                _statusRefusalNoted = true;
                Warnings.Add($"statuses not posted: {refused}");
            }
            return false;
        }

        try
        {
            await Host.SetCommitStatusAsync(Binding.Target, sha ?? HeadSha, new CodeHostCommitStatus(context, state, description, link), ct);
            return true;
        }
        catch (CodeHostException ex) when (!Policy.StatusesRequired)
        {
            // A status is a courtesy to the PR; Review:Policy:StatusesRequired makes a refused one fail the step.
            Warnings.Add($"status {context} not posted: {ex.Message}");
            return false;
        }
    }

    internal async Task SaveWatchAsync(ReviewChecksWatch.Change change, CancellationToken ct)
    {
        ReviewApprovalIntent? intent = null;
        if (!await SaveAsync(null, async publisher => intent = await publisher.StageWatchAsync(Run, Iteration.Iteration, change, ct), ct))
            throw new RunFinishedUnderWalkException();
        await Services.GetRequiredService<ReviewApprovalPublisher>().WatchCommittedAsync(Run, change, intent, ct);
    }

    internal async Task<NodeResult> CompleteApprovalAsync<T>(ReviewNodeExecution execution, ApprovalStep<T> step, CancellationToken ct)
    {
        if (!string.Equals(step.Head, HeadSha, StringComparison.OrdinalIgnoreCase))
            throw new ApprovalRefusedException();
        if (!Run.DryRun && execution.OutputJson is null)
            execution.OutputJson = ToJson(step);
        await SetStatusAsync(ApprovalStatusContext, step.State, step.Description, ct, step.Head);
        if (step.Output is ApprovalRecord)
        {
            Run.Status = ReviewRunStatus.Approved;
            if (step.Watch is not null)
                Run.ChecksJson = step.Watch;
        }
        else if (step.Output is BaseDriftOutput)
            Run.Status = ReviewRunStatus.Running;
        return NodeResult.Ok(step.Outcome, step.Summary, step.Output, step.Usage);
    }

    private async Task<bool> SetApprovalAsync(CodeHostStatusState state, string description, string sha, CancellationToken ct)
    {
        var publisher = Services.GetRequiredService<ReviewApprovalPublisher>();
        var execution = Frontier();
        var required = Policy.StatusesRequired;
        ReviewApprovalIntent? decision = null;
        async Task StageAsync(ReviewApprovalPublisher approvals)
        {
            if (execution is not null)
                decision = await approvals.Store.ForStepAsync(Run.Id, Iteration.Iteration, execution.Id, state.ToString(), ct);
            decision ??= approvals.Stage(Run, Iteration.Iteration, sha, state, description, required, execution?.Id);
        }

        try
        {
            // This save leaves the execution at its unfinished frontier. Re-entry consumes its original confirmation.
            if (!await SaveAsync(null, StageAsync, ct))
                throw new RunFinishedUnderWalkException();
            if (decision is null)
                return false;
            var result = await publisher.DriveAsync(decision, ct);
            if (result == ReviewApprovalDelivery.Published)
                return true;
            if (decision.Required || required)
            {
                if (result != ReviewApprovalDelivery.PendingPublish)
                    throw new ApprovalRefusedException();
                Run.Status = ReviewRunStatus.Queued;
                if (!await SaveIfOpenAsync(ct))
                    throw new RunFinishedUnderWalkException();
                throw new ApprovalPendingException();
            }
            Warnings.Add($"status {ApprovalStatusContext} not posted: refused, superseded or pending delivery");
            return false;
        }
        catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested) && (required || decision?.Required == true)
            && ex is not (ApprovalPendingException or ApprovalRefusedException or ClaimLostException or RunFinishedUnderWalkException))
        {
            // The commit may have succeeded. Leave the durable frontier to lease recovery in a fresh scope.
            throw new ApprovalPendingException(ex);
        }
    }

    private bool _statusRefusalNoted;

    public const string ReviewStatusContext = "antiphon/review";
    public const string ApprovalStatusContext = "antiphon/approval";

    /// <summary>
    /// Review the whole change on the first round. Later rounds start from the last head actually reviewed
    /// (CARD-2523). Cache the decision, including any warning, until MoveTo advances the walk.
    /// </summary>
    public async Task<DeltaScope> ScopeAsync(CancellationToken ct)
    {
        if (_scope is not null)
            return _scope;
        var whole = WholeRange;
        var previous = PreviousReviewedIteration();
        var previousBase = previous?.BaseSha is { Length: > 0 } tip ? tip : whole.BaseSha;
        var since = previous?.HeadSha;
        var moved = SameSha(previousBase, whole.BaseSha) ? null
            : $"The base moved ({ReviewIntake.Short(previousBase)} -> {ReviewIntake.Short(whole.BaseSha)})";
        if (since is not null && !SameSha(since, whole.HeadSha))
            return _scope = await ChangedHeadScopeAsync(whole, previousBase, since, moved, ct);

        var files = await Host.ListChangedFilesAsync(Binding.Target, whole, ct);
        if (since is not null && moved is not null)
            return _scope = await BaseChangeScopeAsync(files, previousBase, since, moved, false, 0, ct);

        string? note = null;
        if (since is not null)
            note = "The head has not moved since the last iteration; reviewing the whole change.";
        else if (Run.Iterations.Any(i => i.Iteration < Iteration.Iteration && i.HeadSha != null))
            note = "No earlier round reached its review; reviewing the whole change.";
        return _scope = new DeltaScope(Binding, whole, files, "full review", note);
    }

    private static bool SameSha(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // GitHub #347: a PR can merge the base even when both rounds recorded the same tip.
    private async Task<DeltaScope> ChangedHeadScopeAsync(CodeHostRange whole, string previousBase, string since, string? moved, CancellationToken ct)
    {
        var target = Binding.Target;
        var sameBase = SameSha(since, whole.BaseSha);
        CodeHostComparison? increment = null;
        CodeHostComparison? current = null;
        var unknown = $"Could not establish ancestry since {ReviewIntake.Short(since)}";
        try
        {
            increment = await Host.CompareAsync(target, since, whole.HeadSha, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest or CodeHostFailureKind.Unsupported)
        {
            if (ex.Kind != CodeHostFailureKind.Unsupported)
                unknown = $"The last reviewed head {ReviewIntake.Short(since)} is not reachable";
        }

        try
        {
            current = sameBase ? increment : await Host.CompareAsync(target, whole.BaseSha, whole.HeadSha, ct);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.Unsupported)
        {
            // The live PR can still supply a whole change.
        }

        var warnings = new List<string>();
        IReadOnlyList<CodeHostChangedFile> files;
        if (current is { FilesComplete: true })
            files = current.Files;
        else
        {
            if (target.PinnedRange || target.PrNumber is null)
                throw new CodeHostException(CodeHostFailureKind.TooLarge,
                    "The current comparison is incomplete and a live PR file list cannot be used for this range.");
            warnings.Add($"{Incomplete(whole.BaseSha, current)} Using the paged PR file list.");
            files = await Host.ListChangedFilesAsync(target, whole, ct);
        }

        var ancestor = increment?.MergeBaseSha;
        var rewrite = !string.IsNullOrEmpty(ancestor) && !SameSha(ancestor, since);
        int? merged = null;
        var forkMoved = false;
        if (!string.IsNullOrEmpty(ancestor) && !rewrite && current?.MergeBaseSha is { Length: > 0 })
        {
            try
            {
                var old = sameBase ? new CodeHostBranchState(since, since, 0, 0)
                    : await Host.GetBranchStateAsync(target, whole.BaseSha, since, ct);
                if (!string.IsNullOrEmpty(old.MergeBaseSha))
                {
                    // For a descendant, the base commits H lacks are a subset of those S lacked.
                    // Measure both gaps against B, even when the previous round recorded a different tip.
                    merged = old.BehindBy - current.BehindBy;
                    forkMoved = !SameSha(old.MergeBaseSha, current.MergeBaseSha);
                }
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest or CodeHostFailureKind.Unsupported)
            {
                // Unknown fork: keep the moved-tip route, otherwise review the whole PR.
            }
        }

        DeltaScope scope;
        if (moved is not null || rewrite || forkMoved || merged > 0)
            scope = await BaseChangeScopeAsync(files, previousBase, since, moved, rewrite, merged ?? 0, ct);
        else if (merged is null || increment is not { FilesComplete: true })
        {
            var reason = merged is null ? unknown : "The incremental file list is incomplete";
            scope = new DeltaScope(Binding, whole, files, "full review", $"{reason}; reviewing the whole change.");
        }
        else
        {
            var paths = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            var kept = increment.Files.Where(f => paths.Contains(f.Path)).ToList();
            var removed = increment.Files.Count - kept.Count;
            // After a reviewed rename, the increment deletes the new path but the PR deletes
            // the original. An unmatched deletion on both sides makes pruning ambiguous.
            if (removed > 0 && DeletedPaths(increment.Files).Any(path => !paths.Contains(path))
                && DeletedPaths(files).Except(DeletedPaths(kept), StringComparer.Ordinal).Any())
            {
                scope = new DeltaScope(Binding, whole, files, "full review",
                    "A deletion may refer to a file renamed in an earlier round. Reviewing the whole change.");
            }
            else
            {
                if (removed > 0)
                    warnings.Add($"Left out {removed} {(removed == 1 ? "path" : "paths")} outside the current PR.");
                scope = new DeltaScope(Binding, whole with { SinceSha = since }, kept, $"changes since {ReviewIntake.Short(since)}", null)
                    { RemovedPaths = removed };
            }

            static IEnumerable<string> DeletedPaths(IEnumerable<CodeHostChangedFile> changes) =>
                changes.Where(f => f.Status == CodeHostFileStatus.Deleted).Select(f => f.Path);
        }

        if (!sameBase && increment is { FilesComplete: false })
        {
            var recovery = scope.Interdiff is not null ? "Using the PR interdiff." : "Reviewing the whole change.";
            warnings.Add($"{Incomplete(since, increment)} {recovery}");
        }
        return warnings.Count == 0 ? scope : scope with { Warning = string.Join(" ", warnings) };

        string Incomplete(string from, CodeHostComparison? comparison) =>
            $"Comparison {ReviewIntake.Short(from)}...{ReviewIntake.Short(whole.HeadSha)} returned {comparison?.Files.Count ?? 0} files. "
            + "The file list may be truncated or missing.";
    }

    private async Task<DeltaScope> BaseChangeScopeAsync(IReadOnlyList<CodeHostChangedFile> files,
        string previousBase, string since, string? moved, bool rewrite, int merged, CancellationToken ct)
    {
        var (reason, explanation) = (moved, rewrite, merged) switch
        {
            ({ } tip, _, _) => ("base moved", tip),
            (_, true, _) => ("history rewritten", $"The head was rewritten since {ReviewIntake.Short(since)}"),
            (_, _, > 0) => ("base merged", $"The head merged the base since {ReviewIntake.Short(since)}"),
            _ => ("merge base changed", "The merge base changed"),
        };
        var count = merged > 0 ? $" Left out {merged} base {(merged == 1 ? "commit" : "commits")}." : "";
        string note;
        if (Policy.ForRepo(Run.Subject.Repo).Policy.BaseMovedScope == ReviewBaseMovedScope.Full)
        {
            note = moved is not null && merged == 0
                ? $"{moved}, so the change since {ReviewIntake.Short(since)} would include the base's own commits; reviewing the whole change."
                : $"{explanation}; reviewing the whole change (Review:Policy:BaseMovedScope full).";
        }
        else
        {
            var (interdiff, why) = await InterdiffScopeAsync(WholeRange, files, previousBase, since, reason, explanation, ct);
            if (interdiff is not null)
                return interdiff with { Note = interdiff.Note + count };
            note = $"{explanation} and the previous round's diff could not be compared ({why}); reviewing the whole change.";
        }
        return new DeltaScope(Binding, WholeRange, files, "full review", note + count);
    }

    /// <summary>
    /// GitHub #163: the interdiff of a moved base. The previous round's PR diff (its base...its head, from their merge base) and
    /// this round's are compared file by file by patch id (added and removed lines only, whitespace squashed), so a file whose
    /// hunks only moved or whose context lines came from the base is unchanged. A file new to the PR, or whose diff changed, is
    /// in scope. Null, with the reason, when either diff cannot be read (a force push that rewrote history out of reach, or a
    /// diff too large to render).
    /// </summary>
    private async Task<(DeltaScope? Scope, string? Why)> InterdiffScopeAsync(CodeHostRange whole, IReadOnlyList<CodeHostChangedFile> files,
        string previousBase, string since, string reason, string moved, CancellationToken ct)
    {
        string? before;
        try
        {
            before = await DiffAsync(new CodeHostRange(previousBase, since, previousBase), ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest or CodeHostFailureKind.Unsupported)
        {
            return (null, $"the last reviewed head {ReviewIntake.Short(since)} is not reachable: {ex.Message}");
        }

        if (before is null)
            return (null, "the code host will not render the previous round's diff (too large)");
        var after = await DiffAsync(whole, ct);
        if (after is null)
            return (null, "the code host will not render this round's diff (too large)");

        var previousIds = ReviewDiffAnchors.Sections(before).ToDictionary(s => s.Key, s => FilePatchId(s.Key, s.Value), StringComparer.Ordinal);
        var current = ReviewDiffAnchors.Sections(after);
        var changed = files.Where(file => !(current.TryGetValue(file.Path, out var section)
            && previousIds.TryGetValue(file.Path, out var id) && id == FilePatchId(file.Path, section))).ToList();
        var unchanged = files.Count - changed.Count;
        var description = $"{reason}; reviewing {Count(changed.Count)} the author changed since {ReviewIntake.Short(since)} "
            + $"({Count(unchanged)} unchanged against the previous round)";
        var note = $"{moved}; only the files whose PR diff changed against the previous round are reviewed (Review:Policy:BaseMovedScope interdiff).";
        return (new DeltaScope(Binding, whole, changed, description, note) { Interdiff = new(previousBase, since, unchanged) }, null);

        static string FilePatchId(string path, string section) =>
            ReviewAuthorChange.PatchId(new Dictionary<string, string>(StringComparer.Ordinal) { [path] = section });

        static string Count(int n) => n == 1 ? "1 file" : $"{n} files";
    }
}
