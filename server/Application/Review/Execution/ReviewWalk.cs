using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Logging;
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
    internal ReviewCost Spend => new(CostUsd, CostRejected, CostCapped);
    internal bool CostRejected { get; init; }
    internal bool CostCapped { get; init; }

    public static NodeUsage From(IReadOnlyList<DecisionCall> calls) => From(calls, ReviewCost.Sum(calls));

    public static NodeUsage From(IReadOnlyList<DecisionCall> calls, decimal cost) => From(calls, new ReviewCost().Add(cost));

    private static NodeUsage From(IReadOnlyList<DecisionCall> calls, ReviewCost cost)
    {
        var first = calls.FirstOrDefault(c => c.Outcome == "ok");
        ReviewTransport? transport = first is not null && Enum.TryParse<ReviewTransport>(first.Transport, ignoreCase: true, out var parsed)
            ? parsed
            : null;
        return new NodeUsage(first?.Provider, first?.ResolvedModel, transport, calls.Sum(c => c.InputTokens), calls.Sum(c => c.OutputTokens),
            cost.Amount, first?.CostBasis ?? "actual")
        {
            Calls = calls,
            CostRejected = cost.Rejected,
            CostCapped = cost.Capped,
        };
    }

    public IReadOnlyList<DecisionAnswerTrace> AnswerTraces { get; init; } = [];

    /// <summary>
    /// GitHub #128: every chain call behind this usage, in the order made. A Decision or Completion execution stores
    /// them, bounded, as <c>decisionCalls</c> in its output (<see cref="NodeDecisionFields"/>).
    /// </summary>
    public IReadOnlyList<DecisionCall> Calls { get; init; } = [];

    public static NodeUsage From(DecisionChainResult result) => From(result.Calls) with
    {
        AnswerTraces = result.AnswerTraces,
    };

    public static NodeUsage? Add(NodeUsage? a, NodeUsage? b)
    {
        if (a is null || b is null)
            return a ?? b;

        var cost = a.Spend.Add(b.Spend);
        return a with
        {
            Provider = a.Provider ?? b.Provider,
            Model = a.Model ?? b.Model,
            Transport = a.Transport ?? b.Transport,
            InputTokens = a.InputTokens + b.InputTokens,
            OutputTokens = a.OutputTokens + b.OutputTokens,
            CostUsd = cost.Amount,
            CostRejected = cost.Rejected,
            CostCapped = cost.Capped,
            AnswerTraces = [.. a.AnswerTraces, .. b.AnswerTraces],
            Calls = [.. a.Calls, .. b.Calls],
        };
    }
}

/// <summary>The change a walk reviews, from delta: the binding, the range, its files and how it was chosen.</summary>
public sealed record DeltaScope(CodeHostBinding Binding, CodeHostRange Range, IReadOnlyList<CodeHostChangedFile> Files, string Description,
    string? Note);

/// <summary>
/// One run's walk: its tracked rows, the iteration being walked, and per-walk caches (the delta
/// scope, the diffs, the check catalogue). Node steps read and write through it.
/// </summary>
public sealed class ReviewWalk(IServiceProvider services, AppDbContext db, ReviewRun run, ReviewIteration iteration, WorkflowDefinition workflow,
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
    public AppDbContext Db { get; } = db;
    public ReviewRun Run { get; } = run;
    public ReviewIteration Iteration { get; private set; } = iteration;

    internal static Task LockIterationWriteAsync(AppDbContext db, Guid runId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"ReviewRuns\" WHERE \"Id\" = {runId} FOR NO KEY UPDATE", ct);

    internal ReviewNodeExecution CopyReviewer(ReviewNodeExecution child) =>
        (ReviewNodeExecution)Db.Entry(child).CurrentValues.ToObject();

    internal async Task<bool> SaveReviewerIfCurrentAsync(ReviewNodeExecution child, ReviewNodeExecution update,
        ReviewerOutput? expected, decimal codexCharge, bool reserveRetry, CancellationToken ct)
    {
        // A shutdown release saves the walk's tracker. Stage the receipt in a separate context
        // and mirror its committed values only after both the child and run delta are durable.
        var options = (DbContextOptions<AppDbContext>)Db.GetService<IDbContextOptions>();
        await using var ledger = new AppDbContext(options);
        await using var transaction = await ledger.Database.BeginTransactionAsync(ct);
        await LockIterationWriteAsync(ledger, Run.Id, ct);
        var current = await ledger.ReviewRuns.AsTracking().SingleOrDefaultAsync(row => row.Id == Run.Id
            && row.Status != ReviewRunStatus.Closed && row.Status != ReviewRunStatus.Merged
            && row.Iterations.Max(iteration => (int?)iteration.Iteration) == Iteration.Iteration, ct);
        var tracked = Db.Entry(child);
        if (current is null)
            return Reject();

        if (tracked.State == EntityState.Added)
        {
            if (await ledger.ReviewNodeExecutions.AnyAsync(row => row.RunId == child.RunId && row.Iteration == child.Iteration
                && row.NodeId == child.NodeId && row.ItemKey == child.ItemKey, ct))
                return Reject();
            ledger.ReviewNodeExecutions.Add(update);
        }
        else
        {
            // Lock the attempt row through the identity check and its replacement.
            var rows = await ledger.ReviewNodeExecutions.FromSqlInterpolated(
                $"SELECT * FROM \"ReviewNodeExecutions\" WHERE \"Id\" = {child.Id} FOR NO KEY UPDATE").AsTracking().ToListAsync(ct);
            var stored = rows.SingleOrDefault();
            var pending = Output<ReviewerOutput>(stored);
            if (stored?.Status is not (ReviewNodeStatus.Pending or ReviewNodeStatus.Waiting or ReviewNodeStatus.Running)
                || pending?.Handle != expected?.Handle || pending?.Attempts != expected?.Attempts
                || pending?.RetryReserved != expected?.RetryReserved)
                return Reject();

            var storedEntry = ledger.Entry(stored);
            if (reserveRetry)
            {
                // Replace the whole pending output, including its attempt number and handle,
                // only while it still contains the receipt this walker consumed.
                var originalOutput = stored.OutputJson;
                var originalStatus = stored.Status;
                var reserved = await ledger.ReviewNodeExecutions.Where(row => row.Id == child.Id
                    && row.Status == originalStatus && row.OutputJson == originalOutput)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.OutputJson, update.OutputJson), ct);
                if (reserved != 1)
                    return Reject();

                var output = storedEntry.Property(row => row.OutputJson);
                output.OriginalValue = update.OutputJson;
                output.CurrentValue = update.OutputJson;
                output.IsModified = false;
            }

            storedEntry.CurrentValues.SetValues(update);
            update = stored;
        }

        if (codexCharge != 0m)
        {
            var spend = new ReviewCost(current.CostUsd).Add(codexCharge);
            current.CostUsd = spend.Amount;
            RecordCostWarnings(update, spend, RunCostClamped);
        }

        await ledger.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        tracked.CurrentValues.SetValues(update);
        tracked.OriginalValues.SetValues(update);
        tracked.State = EntityState.Unchanged;
        var cost = Db.Entry(Run).Property(row => row.CostUsd);
        cost.OriginalValue = current.CostUsd;
        cost.CurrentValue = current.CostUsd;
        cost.IsModified = false;
        return true;

        bool Reject()
        {
            if (tracked.State == EntityState.Added)
            {
                tracked.State = EntityState.Detached;
                Run.Nodes.Remove(child);
            }
            return false;
        }
    }

    internal const string RunCostClamped = "Review run cost reached the storage limit; the total was capped.";
    private const string NodeCostClamped = "Review node cost reached the storage limit; the total was capped.";
    private const string CostRejected = "Invalid review cost was ignored.";

    internal void SetNodeCost(ReviewNodeExecution node, ReviewCost cost)
    {
        var spend = new ReviewCost().Add(cost);
        node.CostUsd = spend.Amount;
        RecordCostWarnings(node, spend, NodeCostClamped);
    }

    private void RecordCostWarnings(ReviewNodeExecution node, ReviewCost spend, string clampWarning)
    {
        if (spend.Rejected)
            RecordCostWarning(node, CostRejected);
        if (spend.Capped)
            RecordCostWarning(node, clampWarning);
    }

    private void RecordCostWarning(ReviewNodeExecution node, string warning)
    {
        if (node.Warnings?.Contains(warning) == true)
            return;
        node.Warnings = [.. node.Warnings ?? [], warning];
        node.Summary = string.IsNullOrEmpty(node.Summary) ? warning : $"{node.Summary}\n{warning}";
        Services.GetRequiredService<ILogger<ReviewWalkLog>>().LogWarning(
            "Review run {RunId} node {NodeId}: {CostWarning}", Run.Id, node.Id, warning);
    }

    /// <summary>
    /// Saves the walk's changes unless the run was closed or merged under it (GH-56 D-6). The status is
    /// re-read under the run's write lock, so a close that committed first is never overwritten: the
    /// walk's changes are discarded and false is returned. A close after this commit waits on the lock.
    /// </summary>
    internal Task<bool> SaveIfOpenAsync(CancellationToken ct) => SaveIfOpenAsync(null, ct);

    internal async Task<bool> SaveIfOpenAsync(ReviewNodeExecution? billedNode, CancellationToken ct)
    {
        await using var transaction = Db.Database.CurrentTransaction is null ? await Db.Database.BeginTransactionAsync(ct) : null;
        await LockIterationWriteAsync(Db, Run.Id, ct);
        var current = await Db.ReviewRuns.AsNoTracking().Where(row => row.Id == Run.Id)
            .Select(row => new { row.Status, row.CostUsd }).SingleAsync(ct);
        if (current.Status is ReviewRunStatus.Closed or ReviewRunStatus.Merged)
        {
            Db.ChangeTracker.Clear();
            return false;
        }

        if (billedNode is not null)
        {
            var cost = Db.Entry(Run).Property(row => row.CostUsd);
            cost.OriginalValue = current.CostUsd;
            var charge = new ReviewCost(billedNode.CostUsd, Capped: billedNode.Warnings?.Contains(NodeCostClamped) == true);
            var spend = new ReviewCost(current.CostUsd).Add(charge);
            cost.CurrentValue = spend.Amount;
            RecordCostWarnings(billedNode, spend, RunCostClamped);
        }

        await Db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return true;
    }
    public WorkflowDefinition Workflow { get; } = workflow;
    public ReviewPolicySettings Policy => Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;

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

    /// <summary>The recipient backlink to one finding of this run, or null without a valid public base URL.</summary>
    public string? PublicFindingLink(string findingKey) =>
        ReviewRunUrl.FindingLink(Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, Run.Id, findingKey);

    /// <summary>The head the run accepts now: the pinned head, moved forward by a base-only branch update.</summary>
    public string HeadSha => Run.Subject.HeadSha.Length > 0 ? Run.Subject.HeadSha : Iteration.HeadSha ?? "";

    public void MoveTo(ReviewIteration next)
    {
        Iteration = next;
        _scope = null;
        _diffs.Clear();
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
    public ReviewNodeExecution? Frontier() => Run.Nodes
        .Where(n => n.Iteration == Iteration.Iteration && n.ItemKey == null)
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
        Db.ReviewNodeExecutions.Add(execution);
        if (!Run.Nodes.Contains(execution))
            Run.Nodes.Add(execution);
        return execution;
    }

    public static string ToJson(object value) => JsonSerializer.Serialize(value, Json);

    public static T? Output<T>(ReviewNodeExecution? execution) where T : class =>
        execution?.OutputJson is { Length: > 0 } json ? JsonSerializer.Deserialize<T>(json, Json) : null;

    /// <summary>The iteration's checks, loaded once per walk at the base SHA (design 9, D-8).</summary>
    public async Task<ReviewCheckSet> ChecksAsync(CancellationToken ct) =>
        _checks ??= await Services.GetRequiredService<ReviewCheckCatalogue>().LoadAsync(Binding, Iteration.BaseSha ?? Run.Subject.BaseSha, ct);

    internal Task<string?> ReadPinnedReviewFileAsync(string path, CancellationToken ct) =>
        ReadReviewFileAsync(WholeRange.BaseSha, path, ct);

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
        var sources = Policy.ForRepo(Run.Subject.Repo).Policy.ShippedSources;
        if (sources is not { Count: > 0 } || !Host.Capabilities.CanReadFiles)
            return _templateBumps = [];
        return _templateBumps = await ReviewShippedChanges.DetectAsync(Host, Binding.Target,
            WholeRange, await WholeFilesAsync(ct), sources, ct);
    }

    internal async Task<IReadOnlyList<ShippedRange>> TemplateBumpRangesAsync(CancellationToken ct)
    {
        if (_templateBumpRanges is not null)
            return _templateBumpRanges;
        var bumps = await TemplateBumpsAsync(ct);
        return _templateBumpRanges = bumps.Count == 0 ? [] : await ReviewShippedChanges.ResolveAsync(
            Services.GetRequiredService<CodeHostRouter>(), Run.Subject.Host, bumps, ct);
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
        var sections = ReviewDiffAnchors.Sections(await DiffAsync(scope.Range, ct));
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

    private ReviewIteration? PreviousReviewedIteration() =>
        Run.Iterations.Where(i => i.Iteration < Iteration.Iteration && i.HeadSha != null).MaxBy(i => i.Iteration);

    /// <summary>The unified diff over <paramref name="range"/>, or null when the host will not render it (too large).</summary>
    public async Task<string?> DiffAsync(CodeHostRange range, CancellationToken ct)
    {
        var key = $"{range.BaseSha}|{range.HeadSha}|{range.SinceSha}";
        if (_diffs.TryGetValue(key, out var cached))
            return cached;
        try
        {
            return _diffs[key] = await Host.GetDiffAsync(Binding.Target, range, ct);
        }
        catch (CodeHostException ex) when (ex.Kind == CodeHostFailureKind.TooLarge)
        {
            return _diffs[key] = null;
        }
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
        // GH-59: one URL rule with Publish and the withdrawal status; a loopback or invalid base gives no link.
        var link = ReviewRunUrl.Create(Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, Run.Id);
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

    public const string ReviewStatusContext = "antiphon/review";
    public const string ApprovalStatusContext = "antiphon/approval";

    /// <summary>
    /// Delta (design 4.2): the whole change on the first iteration, else the change since the last
    /// iteration's pinned head. An unreachable earlier head (force push) or an unchanged head falls
    /// back to the whole change and says so. Interdiffs by patch id and re-anchoring come later.
    /// Computed once per walk, again after a restart.
    /// </summary>
    public async Task<DeltaScope> ScopeAsync(CancellationToken ct)
    {
        if (_scope is not null)
            return _scope;
        var binding = Binding;
        var baseSha = Iteration.BaseSha ?? Run.Subject.BaseSha;
        var headSha = Iteration.HeadSha ?? Run.Subject.HeadSha;
        var previous = PreviousReviewedIteration();
        var since = previous?.HeadSha;
        string? note = null;
        // After a rebase or a merge of the base, since...head also spans the base's own commits (live,
        // 2026-11-23: a 5-file PR rebased onto master came back as 58 files), so a moved base reviews the whole
        // change again. Open findings are still checked against the author's own commits by fix-verify (GitHub #115).
        if (since is not null && previous?.BaseSha is { Length: > 0 } previousBase && !string.Equals(previousBase, baseSha, StringComparison.OrdinalIgnoreCase))
        {
            note = $"The base moved ({ReviewIntake.Short(previousBase)} -> {ReviewIntake.Short(baseSha)}), so the change since "
                + $"{ReviewIntake.Short(since)} would include the base's own commits; reviewing the whole change.";
        }
        else if (since is not null && !string.Equals(since, headSha, StringComparison.OrdinalIgnoreCase))
        {
            var incremental = new CodeHostRange(baseSha, headSha, since);
            try
            {
                var changed = await binding.Host.ListChangedFilesAsync(binding.Target, incremental, ct);
                return _scope = new DeltaScope(binding, incremental, changed, $"changes since {ReviewIntake.Short(since)}", null);
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest)
            {
                note = $"The last reviewed head {ReviewIntake.Short(since)} is not reachable; reviewing the whole change.";
            }
        }
        else if (since is not null)
        {
            note = "The head has not moved since the last iteration; reviewing the whole change.";
        }

        var whole = new CodeHostRange(baseSha, headSha);
        var files = await binding.Host.ListChangedFilesAsync(binding.Target, whole, ct);
        return _scope = new DeltaScope(binding, whole, files, "full review", note);
    }
}
