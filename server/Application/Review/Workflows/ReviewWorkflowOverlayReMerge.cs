using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Workflows;

/// <summary>CARD-2164: one stored copy of the embedded default a rebased overlay extends.</summary>
public sealed record StoredWorkflowDefault(string Name, string Hash, WorkflowDefinition Graph);

/// <summary>The instance-overlay gate a run reads, and the routes under <c>/api/review-workflow-overlay/remerge</c>.</summary>
public sealed record WorkflowOverlayRemergeDto(
    bool Open,
    IReadOnlyList<string> Conflicts,
    string? CurrentOverlay,
    string? Proposal,
    IReadOnlyList<WorkflowOverlayRemergePart> Parts,
    double? Confidence,
    string? Model,
    string? MergeMethod,
    string? FromSha,
    string? ToSha,
    string? OverlayHash,
    IReadOnlyList<string> Reasons)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewActivationHold? Activation { get; init; }
}

/// <summary>One both-sides field: the old default, the new default, and the overlay's value.</summary>
public sealed record WorkflowOverlayRemergePart(string Path, string? OldValue, string? NewValue, string? OverlayValue);

/// <summary>
/// CARD-2164: the graph <see cref="ReviewService"/> stacks a run on after the instance overlay is classified.
/// A null <see cref="GraphForIntake"/> keeps the last good revision.
/// </summary>
internal sealed record OverlayIntake(
    WorkflowDefinition? Graph,
    WorkflowDefinition? GraphForIntake,
    WorkflowOverlayResult? Overlay,
    bool RecordSkips,
    bool Mechanical,
    string? Name,
    string? OverlayHash,
    string? BaseHash)
{
    internal static OverlayIntake FromResolved(WorkflowDefinition? workflow, WorkflowOverlayResult? overlay) =>
        new(workflow, workflow, overlay, overlay is { Applied: true }, false, null, overlay?.OverlayHash, overlay?.BaseHash);
}

/// <summary>The in-process admission around the pin read and the insert. A database unique key would need a migration.</summary>
internal interface IWorkflowOverlayAdmission
{
    bool Inside { get; }

    Task WaitAsync(CancellationToken ct);

    void Release();
}

/// <summary>One process-wide lock. Two requests have two database contexts, so the row is not a lock.</summary>
internal sealed class ProcessAdmission : IWorkflowOverlayAdmission
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _inside;

    public bool Inside => Volatile.Read(ref _inside) > 0;

    public async Task WaitAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        Interlocked.Increment(ref _inside);
    }

    public void Release()
    {
        Interlocked.Decrement(ref _inside);
        Gate.Release();
    }
}

/// <summary>The stored defaults, pins and graphs the re-merge reads. The unit test supplies a memory ledger.</summary>
internal interface IWorkflowOverlayLedger
{
    string CurrentDefaultHash { get; }

    WorkflowDefinition CurrentBase { get; }

    Task<IReadOnlyList<StoredWorkflowDefault>> StoredDefaultsAsync(CancellationToken ct);

    Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct);

    Task<WorkflowDefinition?> FindGraphByHashAsync(string hash, CancellationToken ct);

    Task AddPinAsync(ReviewSourcePinEvent pin, CancellationToken ct);

    Task SaveRejectedAsync(ReviewSourcePinEvent pin, CancellationToken ct);

    Task ReplacePendingAsync(ReviewSourcePinEvent pending, ReviewSourcePinEvent accepted, CancellationToken ct);

    Task RememberAsync(WorkflowDefinition graph, string name, CancellationToken ct);

    Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct);

    Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct);
}

/// <summary>The production ledger over the request's <see cref="AppDbContext"/>.</summary>
internal sealed class DbWorkflowOverlayLedger(AppDbContext db, ReviewWorkflowService workflows) : IWorkflowOverlayLedger
{
    public string CurrentDefaultHash => workflows.DefaultHash;

    public WorkflowDefinition CurrentBase => workflows.Default;

    public async Task<IReadOnlyList<StoredWorkflowDefault>> StoredDefaultsAsync(CancellationToken ct)
    {
        var name = workflows.Default.Name;
        var rows = await db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(row => row.Scope == null && row.Name == name)
            .Select(row => new { row.Name, row.Hash, row.GraphJson })
            .ToListAsync(ct);
        return rows.Select(row => new StoredWorkflowDefault(row.Name, row.Hash, ReviewWorkflowService.FromStoredGraph(row.GraphJson))).ToList();
    }

    public Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.ConfigSha == configSha && row.FromSha == fromSha && row.ToSha == toSha)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);

    public async Task<WorkflowDefinition?> FindGraphByHashAsync(string hash, CancellationToken ct)
    {
        var json = await db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(row => row.Scope == null && row.Hash == hash)
            .Select(row => row.GraphJson)
            .FirstOrDefaultAsync(ct);
        return json is null ? null : ReviewWorkflowService.FromStoredGraph(json);
    }

    public async Task AddPinAsync(ReviewSourcePinEvent pin, CancellationToken ct)
    {
        db.ReviewSourcePinEvents.Add(pin);
        RecordAccepted(pin);
        await db.SaveChangesAsync(ct);
    }

    public Task SaveRejectedAsync(ReviewSourcePinEvent pin, CancellationToken ct) => db.SaveChangesAsync(ct);

    public async Task ReplacePendingAsync(ReviewSourcePinEvent pending, ReviewSourcePinEvent accepted, CancellationToken ct)
    {
        db.ReviewSourcePinEvents.Remove(pending);
        db.ReviewSourcePinEvents.Add(accepted);
        RecordAccepted(accepted);
        await db.SaveChangesAsync(ct);
    }

    // The save interceptor that owns this arm is registered only when review Kafka events are on.
    // Enqueue is that arm, and it dedupes when the interceptor also runs on the same save.
    private void RecordAccepted(ReviewSourcePinEvent pin)
    {
        if (pin.Action != ReviewSourcePins.Accepted)
            return;
        ReviewOutboxCapture.Enqueue(db, Guid.Empty, "review.source.pin_moved",
            new { pin.Id, pin.SourceName, pin.FromSha, pin.ToSha, pin.ConfigSha, pin.Actor },
            "review:source:" + pin.SourceName);
    }

    public async Task RememberAsync(WorkflowDefinition graph, string name, CancellationToken ct)
    {
        var hash = graph.Hash();
        var existing = await db.ReviewWorkflowRevisions.Where(row => row.Scope == null && row.Hash == hash)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct);
        if (existing is not null)
            return;
        var revision = new ReviewWorkflowRevision
        {
            Id = Guid.NewGuid(),
            Name = name.Length <= 200 ? name : name[..200],
            Hash = hash,
            GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(graph, null), ReviewWorkflowService.GraphJsonOptions),
            CreatedAt = DateTime.UtcNow,
        };
        db.ReviewWorkflowRevisions.Add(revision);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(revision).State = EntityState.Detached;
        }
    }

    public Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.Action == ReviewWorkflowOverlayReMerge.Pending)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);

    public Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct) =>
        db.ReviewSourcePinEvents
            .Where(row => row.SourceName == ReviewWorkflowOverlayReMerge.SourceName && row.Action == ReviewWorkflowOverlayReMerge.Pending && row.ToSha == toSha)
            .OrderByDescending(row => row.At).ThenByDescending(row => row.Id)
            .FirstOrDefaultAsync(ct);
}

/// <summary>
/// CARD-2164: three-way re-merge of a rebased instance overlay. <see cref="Classify"/> is pure.
/// Intake writes one <see cref="ReviewSourcePinEvent"/> and keeps the last good graph while the gate is open.
/// </summary>
public sealed class ReviewWorkflowOverlayReMerge
{
    public const string SourceName = "workflow-overlay";
    public const string MechanicalActor = "antiphon:workflow-overlay";
    public const string MechanicalMethod = "mechanical";
    public const string Pending = "Pending";
    public const string ProposalFile = "workflow-overlay.yaml";
    public const string DefaultCopy = "pr-review.yaml";
    public const string ProposalMustBeOverlay = "the proposal must be an overlay, not a copy of the default";

    private static readonly ProcessAdmission Process = new();
    private readonly IWorkflowOverlayLedger _ledger;
    private readonly IReviewLayerMergeAgent? _agent;
    private readonly ReviewLayerSettings _layers;
    private readonly ReviewViewer _viewer;
    private readonly TimeProvider _time;
    private readonly ReviewWorkflowService? _workflows;
    private readonly IOptions<ReviewSettings>? _settings;
    private readonly IWorkflowOverlayAdmission _admission;
    private readonly ReviewActivationEvalGate? _activation;

    internal ReviewWorkflowOverlayReMerge(
        IWorkflowOverlayLedger ledger,
        IReviewLayerMergeAgent? agent,
        ReviewLayerSettings? layers,
        ReviewViewer viewer,
        TimeProvider time,
        ReviewWorkflowService? workflows = null,
        IOptions<ReviewSettings>? settings = null,
        IWorkflowOverlayAdmission? admission = null,
        ReviewActivationEvalGate? activation = null)
    {
        _ledger = ledger;
        _agent = agent;
        _layers = layers ?? new ReviewLayerSettings();
        _viewer = viewer;
        _time = time;
        _workflows = workflows;
        _settings = settings;
        _admission = admission ?? Process;
        _activation = activation;
    }

    /// <summary>The both-sides classification. A non-rebased overlay is <see cref="ReviewWorkflowOverlay.Apply"/> unchanged.</summary>
    public static WorkflowOverlayResult Classify(WorkflowDefinition? oldBase, WorkflowDefinition newBase, string overlayYaml)
    {
        var applied = ReviewWorkflowOverlay.Apply(newBase, overlayYaml);
        var prefixInvalid = applied.ExtendsHash is { } prefix && !ValidStoredPrefix(prefix);
        if (!applied.Rebased && !prefixInvalid)
            return applied;
        if (oldBase is null)
        {
            var name = ReadExtends(overlayYaml).Name ?? newBase.Name;
            var conflicts = applied.Conflicts.ToList();
            conflicts.Add($"The overlay extends {name}@{applied.ExtendsHash} and that default is not stored, so the re-merge cannot see the old base.");
            return applied with { Effective = null, Conflicts = conflicts, Skipped = [] };
        }

        if (!applied.Rebased)
            return applied;
        var hits = Compare(oldBase, newBase, overlayYaml);
        if (hits.Count == 0)
            return applied;
        return applied with
        {
            Effective = null,
            Conflicts = applied.Conflicts.Concat(hits.Select(Message)).ToList(),
            Skipped = [],
        };
    }

    /// <summary>The single unscoped default whose hash starts with a 12 to 64 hex prefix, or null when that base is not stored.</summary>
    public static WorkflowDefinition? StoredOldBase(string? prefix, string defaultName, IReadOnlyList<StoredWorkflowDefault> rows)
    {
        if (!ValidStoredPrefix(prefix))
            return null;
        var matches = rows.Where(row => row.Name == defaultName && row.Hash.StartsWith(prefix!, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0].Graph : null;
    }

    internal async Task<OverlayIntake> IntakeAsync(string overlayYaml, string? path, CancellationToken ct)
    {
        var baseline = _ledger.CurrentBase;
        var overlayHash = ReviewWorkflowOverlay.HashOf(overlayYaml);
        var baseHash = baseline.Hash();
        var extends = ReadExtends(overlayYaml);
        var rebased = extends.Hash is { Length: > 0 } prefix && !baseHash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        var rows = await _ledger.StoredDefaultsAsync(ct);
        var old = StoredOldBase(extends.Hash, baseline.Name, rows);
        var fromSha = Trim64(old is not null ? old.Hash() : extends.Hash ?? "");
        var toSha = Trim64(baseHash);

        await _admission.WaitAsync(ct);
        try
        {
            if (rebased && _activation is { Enabled: true } && await _activation.OverlayAttemptedAsync(overlayHash, baseHash, ct))
                return OverlayIntake.FromResolved(null, null);

            if (rebased && await _ledger.FindPinAsync(overlayHash, fromSha, toSha, ct) is { } existing)
            {
                var prior = await ReuseAsync(existing, ct);
                if (_activation is { Enabled: true } && prior.Graph is { } previouslyApproved
                    && await _activation.HoldOverlayAsync(previouslyApproved, $"{baseline.Name}+overlay {overlayHash[..12]} on {baseHash[..12]}",
                        baseHash, overlayHash, existing.Draft, existing.Actor, automatic: true, ct) is not null)
                    return OverlayIntake.FromResolved(null, null);
                return prior;
            }

            var classified = Classify(old, baseline, overlayYaml);
            if (!classified.Rebased)
                return await AppliedWithoutGateAsync(classified, ct);
            if (Mechanical(classified, old))
            {
                var blocked = Guarded(baseline, overlayYaml, classified.Effective);
                if (blocked.Count == 0)
                    return await ActivateMechanicalAsync(classified, overlayYaml, overlayHash, fromSha, toSha, path, ct);
                classified = classified with { Conflicts = classified.Conflicts.Concat(blocked).ToList() };
            }

            return await OpenGateAsync(classified, old, baseline, overlayYaml, overlayHash, fromSha, toSha, ct);
        }
        finally
        {
            _admission.Release();
        }
    }

    public async Task<WorkflowOverlayRemergeDto> GetAsync(CancellationToken ct)
    {
        var pending = await _ledger.NewestPendingAsync(ct);
        var overlay = ReadOverlay();
        if (_activation is { Enabled: true } && overlay is not null
            && await _activation.OverlayAcceptedAsync(ReviewWorkflowOverlay.HashOf(overlay), _ledger.CurrentDefaultHash, ct))
        {
            return new WorkflowOverlayRemergeDto(false, [], overlay, null, [], null, null, null, null, _ledger.CurrentDefaultHash,
                ReviewWorkflowOverlay.HashOf(overlay), []);
        }
        var conflicts = new List<string>();
        var parts = new List<WorkflowOverlayRemergePart>();
        if (overlay is not null)
        {
            var rows = await _ledger.StoredDefaultsAsync(ct);
            var old = StoredOldBase(ReadExtends(overlay).Hash, _ledger.CurrentBase.Name, rows);
            var classified = Classify(old, _ledger.CurrentBase, overlay);
            if (classified.Rebased || classified.Conflicts.Any(IsBothSides))
                conflicts.AddRange(classified.Conflicts);
            if (old is not null)
                parts.AddRange(Compare(old, _ledger.CurrentBase, overlay).Select(hit => new WorkflowOverlayRemergePart(hit.Path, hit.OldValue, hit.NewValue, hit.OverlayValue)));
        }

        if (conflicts.Count == 0 && pending?.Note is { Length: > 0 } note)
            conflicts.AddRange(note.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return new WorkflowOverlayRemergeDto(
            pending is not null, conflicts, overlay, pending?.Draft, parts, pending?.MergeConfidence, pending?.MergeModel, pending?.MergeMethod,
            pending?.FromSha, pending?.ToSha ?? _ledger.CurrentDefaultHash,
            pending?.ConfigSha ?? (overlay is null ? null : ReviewWorkflowOverlay.HashOf(overlay)), conflicts);
    }

    public async Task<WorkflowOverlayRemergeDto> AcceptAsync(ReviewSourceDecisionRequest request, CancellationToken ct)
    {
        var toSha = request.ToSha?.Trim() ?? "";
        await _admission.WaitAsync(ct);
        try
        {
            var pending = await _ledger.PendingForToShaAsync(toSha, ct)
                ?? throw new ConflictException("No open workflow overlay re-merge matches that default.", "review_overlay_remerge_not_open");
            if (!string.Equals(_ledger.CurrentDefaultHash, toSha, StringComparison.Ordinal))
                throw new ConflictException("The default moved since this re-merge was opened.", "review_overlay_remerge_base_moved");
            var draft = request.Draft ?? pending.Draft;
            if (string.IsNullOrWhiteSpace(draft))
                throw new ValidationException("draft", "The re-merge needs an overlay draft.", "review_overlay_remerge_invalid");
            var applied = ReviewWorkflowOverlay.Apply(_ledger.CurrentBase, draft, locked: InstanceLock());
            var blocked = GuardMessages(applied, _ledger.CurrentBase);
            if (applied.Effective is not { } graph || applied.Conflicts.Count > 0 || blocked.Count > 0 || !ReviewWorkflowValidator.Validate(graph).Valid)
                throw new ValidationException("draft",
                    blocked.Count > 0 ? string.Join("; ", blocked)
                    : applied.Conflicts.Count > 0 ? string.Join("; ", applied.Conflicts)
                    : "The overlay does not validate.",
                    "review_overlay_remerge_invalid");
            var name = RevisionName(_ledger.CurrentBase.Name, applied);
            if (_activation is { Enabled: true })
            {
                var hold = await _activation.HoldOverlayAsync(graph, name, toSha, pending.ConfigSha, draft, _viewer.Login, automatic: false, ct);
                return (await GetAsync(ct)) with { Activation = hold };
            }
            var origin = Origin(request.Draft, pending.Draft);
            await _ledger.RememberAsync(graph, name, ct);
            await _ledger.ReplacePendingAsync(pending, AcceptedFrom(pending, draft, origin, graph.Hash(), request.Note), ct);
        }
        finally
        {
            _admission.Release();
        }

        return await GetAsync(ct);
    }

    public async Task<WorkflowOverlayRemergeDto> RejectAsync(ReviewSourceDecisionRequest request, CancellationToken ct)
    {
        var toSha = request.ToSha?.Trim() ?? "";
        await _admission.WaitAsync(ct);
        try
        {
            var pending = await _ledger.PendingForToShaAsync(toSha, ct)
                ?? throw new ConflictException("No open workflow overlay re-merge matches that default.", "review_overlay_remerge_not_open");
            if (!string.Equals(_ledger.CurrentDefaultHash, toSha, StringComparison.Ordinal))
                throw new ConflictException("The default moved since this re-merge was opened.", "review_overlay_remerge_base_moved");
            pending.Action = ReviewSourcePins.Rejected;
            pending.Actor = _viewer.Login;
            if (request.Note is not null)
                pending.Note = Cap(request.Note);
            pending.At = _time.GetUtcNow().UtcDateTime;
            await _ledger.SaveRejectedAsync(pending, ct);
        }
        finally
        {
            _admission.Release();
        }

        return await GetAsync(ct);
    }

    private async Task<OverlayIntake> ReuseAsync(ReviewSourcePinEvent existing, CancellationToken ct)
    {
        if (existing.Action == ReviewSourcePins.Accepted && existing.NewHash is { Length: > 0 } hash
            && await _ledger.FindGraphByHashAsync(hash, ct) is { } graph)
            return new OverlayIntake(graph, graph, null, false, existing.MergeMethod == MechanicalMethod, null, existing.OldHash, existing.ToSha);
        if (existing.Action == ReviewSourcePins.Accepted)
            await _ledger.AddPinAsync(Copy(existing, Pending, "", null), ct);
        return new OverlayIntake(null, null, null, false, false, null, existing.OldHash, existing.ToSha);
    }

    private async Task<OverlayIntake> AppliedWithoutGateAsync(WorkflowOverlayResult classified, CancellationToken ct)
    {
        if (classified.Effective is not { } graph || !classified.Applied)
            return new OverlayIntake(null, null, classified, false, false, null, classified.OverlayHash, classified.BaseHash);
        var name = RevisionName(_ledger.CurrentBase.Name, classified);
        await _ledger.RememberAsync(graph, name, ct);
        return new OverlayIntake(graph, graph, classified, true, false, name, classified.OverlayHash, classified.BaseHash);
    }

    private async Task<OverlayIntake> ActivateMechanicalAsync(WorkflowOverlayResult classified, string overlayYaml, string overlayHash, string fromSha, string toSha, string? path, CancellationToken ct)
    {
        var graph = classified.Effective!;
        var name = RevisionName(_ledger.CurrentBase.Name, classified);
        if (_activation is { Enabled: true })
        {
            var hold = await _activation.HoldOverlayAsync(graph, name, toSha, overlayHash, overlayYaml, MechanicalActor, automatic: true, ct);
            return hold is null ? new OverlayIntake(graph, graph, classified, true, true, name, overlayHash, classified.BaseHash)
                : OverlayIntake.FromResolved(null, classified with { Effective = null, Skipped = [] });
        }
        await _ledger.RememberAsync(graph, name, ct);
        await _ledger.AddPinAsync(Pin(overlayHash, fromSha, toSha, ReviewSourcePins.Accepted, MechanicalActor, MechanicalMethod, 1, graph.Hash(), null, [], null, null, null), ct);
        _workflows?.ReportRebase(path, classified);
        return new OverlayIntake(graph, graph, classified, true, true, name, overlayHash, classified.BaseHash);
    }

    private async Task<OverlayIntake> OpenGateAsync(
        WorkflowOverlayResult classified, WorkflowDefinition? old, WorkflowDefinition baseline, string overlayYaml, string overlayHash, string fromSha, string toSha, CancellationToken ct)
    {
        var conflicts = classified.Conflicts.ToList();
        if (classified.Effective is { } candidate)
            conflicts.AddRange(ReviewWorkflowValidator.Validate(candidate).Diagnostics
                .Where(diagnostic => diagnostic.Severity == WorkflowDiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.Message));
        var hits = old is null ? [] : Compare(old, baseline, overlayYaml);
        ReviewLayerMergeProposal? proposal = null;
        string? method = null;
        if (_agent is not null)
        {
            method = ReviewLayerReMerge.AgentMethod;
            try
            {
                proposal = await _agent.MergeAsync(Request(old, baseline, overlayYaml, fromSha, toSha, hits), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                conflicts.Add(ex.Message);
            }
        }

        var decision = Decide(proposal, baseline, overlayYaml, conflicts);
        if (decision.Graph is { } graph)
        {
            var name = RevisionName(baseline.Name, decision.Applied!);
            if (_activation is { Enabled: true })
            {
                var hold = await _activation.HoldOverlayAsync(graph, name, toSha, overlayHash, decision.Draft,
                    ReviewLayerReMerge.Actor, automatic: true, ct);
                return hold is null ? new OverlayIntake(graph, graph, decision.Applied, true, false, name, overlayHash, classified.BaseHash)
                    : OverlayIntake.FromResolved(null, classified with { Effective = null, Skipped = [] });
            }
            await _ledger.RememberAsync(graph, name, ct);
            await _ledger.AddPinAsync(Pin(overlayHash, fromSha, toSha, ReviewSourcePins.Accepted, ReviewLayerReMerge.Actor, ReviewLayerReMerge.AgentMethod,
                proposal!.Confidence, graph.Hash(), proposal.Model, hits.Select(hit => hit.Path).ToList(), null, decision.Draft, ReviewLayerReMerge.DraftOrigin), ct);
            return new OverlayIntake(graph, graph, decision.Applied, true, false, name, overlayHash, classified.BaseHash);
        }

        var note = Cap(string.Join('\n', decision.Conflicts.Distinct(StringComparer.Ordinal)));
        await _ledger.AddPinAsync(Pin(overlayHash, fromSha, toSha, Pending, "", method, proposal?.Confidence, null, proposal?.Model,
            hits.Select(hit => hit.Path).ToList(), note, decision.Draft, decision.Draft is null ? null : ReviewSourcePins.DraftProposed), ct);
        return new OverlayIntake(null, null, classified, false, false, null, overlayHash, classified.BaseHash);
    }

    private Decision Decide(ReviewLayerMergeProposal? proposal, WorkflowDefinition baseline, string overlayYaml, List<string> conflicts)
    {
        if (proposal is null)
            return new Decision(null, null, null, conflicts);
        if (proposal.Files.Count > 0 && !proposal.Files.ContainsKey(ProposalFile))
            conflicts.Add(ProposalMustBeOverlay);
        conflicts.AddRange(proposal.Conflicts);
        if (!proposal.Files.TryGetValue(ProposalFile, out var draft) || string.IsNullOrWhiteSpace(draft))
            return new Decision(null, null, null, conflicts);
        var diff = ReviewLayerMergeInputs.DiffLines(
            new Dictionary<string, string> { [ProposalFile] = overlayYaml },
            new Dictionary<string, string> { [ProposalFile] = draft });
        var applied = ReviewWorkflowOverlay.Apply(baseline, draft, locked: InstanceLock());
        var blocked = GuardMessages(applied, baseline);
        conflicts.AddRange(blocked);
        var valid = applied.Effective is { } graph && applied.Conflicts.Count == 0 && blocked.Count == 0
            && ReviewWorkflowValidator.Validate(graph).Valid;
        var within = _layers.MergeMaxDiffLines <= 0 || diff <= _layers.MergeMaxDiffLines;
        var approve = proposal.Conflicts.Count == 0 && !conflicts.Contains(ProposalMustBeOverlay, StringComparer.Ordinal)
            && proposal.Confidence >= _layers.MergeMinConfidence && within && valid;
        return approve
            ? new Decision(applied.Effective, applied, draft, conflicts)
            : new Decision(null, null, draft, conflicts);
    }

    private ReviewLayerMergeRequest Request(WorkflowDefinition? old, WorkflowDefinition baseline, string overlayYaml, string fromSha, string toSha, IReadOnlyList<SideChange> hits)
    {
        var items = new List<ReviewLayerMergeItem>();
        foreach (var hit in hits)
        {
            var missing = old is null || hit.OldValue is null || hit.NewValue is null;
            var state = missing ? ReviewDriftStates.Conflict : ReviewDriftStates.DriftedTouched;
            var node = hit.Path.Split('.')[0];
            items.Add(new ReviewLayerMergeItem(ProposalFile, "workflow", state, node,
                [new ReviewLayerMergePart(hit.Path, state, null, null, hit.OldValue, hit.NewValue)], hit.OverlayValue));
        }

        if (old is null)
            items.Add(new ReviewLayerMergeItem(ProposalFile, "workflow", ReviewDriftStates.Conflict, null,
                [new ReviewLayerMergePart("extends", ReviewDriftStates.Conflict, null, null, null, GraphJson(baseline))], overlayYaml));
        IReadOnlyDictionary<string, string> basis = old is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { [DefaultCopy] = GraphJson(old) };
        return new ReviewLayerMergeRequest("instance", baseline.Name, fromSha, toSha, basis,
            new Dictionary<string, string> { [DefaultCopy] = GraphJson(baseline) },
            new Dictionary<string, string> { [ProposalFile] = overlayYaml }, _layers.EffectiveMergeChain)
        {
            Items = items,
            Guards = [],
            Commits = [],
        };
    }

    private ReviewSourcePinEvent AcceptedFrom(ReviewSourcePinEvent pending, string draft, string origin, string newHash, string? note) => new()
    {
        Id = Guid.NewGuid(),
        SourceName = pending.SourceName,
        ConfigSha = pending.ConfigSha,
        FromSha = pending.FromSha,
        ToSha = pending.ToSha,
        Action = ReviewSourcePins.Accepted,
        Actor = _viewer.Login,
        Note = note ?? pending.Note,
        ChangedPaths = pending.ChangedPaths?.ToList() ?? [],
        At = _time.GetUtcNow().UtcDateTime,
        Draft = draft,
        DraftOrigin = origin,
        MergeMethod = pending.MergeMethod,
        MergeModel = pending.MergeModel,
        MergeConfidence = pending.MergeConfidence,
        OldHash = pending.OldHash,
        NewHash = Trim64(newHash),
    };

    private ReviewSourcePinEvent Copy(ReviewSourcePinEvent existing, string action, string actor, string? newHash) => new()
    {
        Id = Guid.NewGuid(),
        SourceName = existing.SourceName,
        ConfigSha = existing.ConfigSha,
        FromSha = existing.FromSha,
        ToSha = existing.ToSha,
        Action = action,
        Actor = actor,
        Note = existing.Note,
        ChangedPaths = existing.ChangedPaths?.ToList() ?? [],
        At = _time.GetUtcNow().UtcDateTime,
        Draft = existing.Draft,
        DraftOrigin = existing.DraftOrigin,
        MergeMethod = existing.MergeMethod,
        MergeModel = existing.MergeModel,
        MergeConfidence = existing.MergeConfidence,
        OldHash = existing.OldHash,
        NewHash = newHash,
    };

    private ReviewSourcePinEvent Pin(
        string overlayHash, string fromSha, string toSha, string action, string actor, string? method, double? confidence, string? newHash,
        string? model, IReadOnlyList<string> paths, string? note, string? draft, string? origin) => new()
    {
        Id = Guid.NewGuid(),
        SourceName = SourceName,
        ConfigSha = Trim64(overlayHash),
        FromSha = Trim64(fromSha),
        ToSha = Trim64(toSha),
        Action = action,
        Actor = actor,
        Note = Cap(note),
        ChangedPaths = paths.ToList(),
        At = _time.GetUtcNow().UtcDateTime,
        Draft = draft,
        DraftOrigin = draft is null ? null : origin,
        MergeMethod = method,
        MergeModel = model,
        MergeConfidence = confidence,
        OldHash = Trim64(overlayHash),
        NewHash = newHash is null ? null : Trim64(newHash),
    };

    private string? ReadOverlay()
    {
        var path = _settings?.Value.WorkflowOverlayPath;
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return File.ReadAllText(path.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>Review:Layers:Guards</c> <c>lockNodes</c>. Instance rules sit at <see cref="ReviewGuardSet.InstanceIndex"/>;
    /// with no bundle, <see cref="ReviewGuardSet.RepoIndex"/> is the index a repository save uses, so those rules match.
    /// </summary>
    private Func<string, ReviewGuardRule?>? InstanceLock()
    {
        var guards = ReviewGuardSet.From(_layers, []);
        if (!guards.Any(ReviewGuardKinds.Workflow))
            return null;
        var index = guards.RepoIndex;
        return node => guards.LockedNode(node, index);
    }

    /// <summary>The locked re-apply of <paramref name="overlayYaml"/>, plus a gate-field change on the graph that would be stored.</summary>
    private List<string> Guarded(WorkflowDefinition baseline, string overlayYaml, WorkflowDefinition? wouldStore)
    {
        var locked = ReviewWorkflowOverlay.Apply(baseline, overlayYaml, locked: InstanceLock());
        var reasons = new List<string>();
        foreach (var refusal in locked.Refused)
            reasons.Add(LockReason(refusal));
        if (GateTouch(baseline, wouldStore ?? locked.Effective) is { } gate)
            reasons.Add(gate);
        return reasons;
    }

    private static List<string> GuardMessages(WorkflowOverlayResult applied, WorkflowDefinition baseline)
    {
        var reasons = new List<string>();
        foreach (var refusal in applied.Refused)
            reasons.Add(LockReason(refusal));
        if (GateTouch(baseline, applied.Effective) is { } gate)
            reasons.Add(gate);
        return reasons;
    }

    private static string? GateTouch(WorkflowDefinition baseline, WorkflowDefinition? applied)
    {
        if (applied is null)
            return null;
        foreach (var node in baseline.Nodes)
        {
            if (node.Kind != ReviewNodeKind.Gate)
                continue;
            var next = applied.Node(node.Id);
            if (next is null || next.Kind != ReviewNodeKind.Gate || !SameDecisions(node, next)
                || !string.Equals(node.StringParam("queue"), next.StringParam("queue"), StringComparison.Ordinal)
                || !string.Equals(node.StringParam("gateKind"), next.StringParam("gateKind"), StringComparison.Ordinal))
                return GateNodeChanged(node.Id);
        }

        foreach (var node in applied.Nodes)
        {
            if (node.Kind != ReviewNodeKind.Gate)
                continue;
            var previous = baseline.Node(node.Id);
            if (previous is null || previous.Kind != ReviewNodeKind.Gate)
                return GateNodeChanged(node.Id);
        }

        return ChangedGateEdge(baseline, applied);
    }

    private static string GateNodeChanged(string id) =>
        $"gate node '{id}' changed and the re-merge stays pending";

    /// <summary>
    /// An edge is a gate edge when either end is a gate on either graph. The comparison key is the
    /// two ends, the label, the iteration limit and the overflow. A description edit is not a gate
    /// change. A removed edge is named before an added one.
    /// </summary>
    private static string? ChangedGateEdge(WorkflowDefinition baseline, WorkflowDefinition applied)
    {
        var before = GateEdgeCounts(baseline.Edges, baseline, applied);
        var after = GateEdgeCounts(applied.Edges, baseline, applied);
        foreach (var edge in baseline.Edges)
        {
            if (GateEdgeSurplus(edge, baseline, applied, before, after) is { } removed)
                return removed;
        }

        foreach (var edge in applied.Edges)
        {
            if (GateEdgeSurplus(edge, baseline, applied, after, before) is { } added)
                return added;
        }

        return null;
    }

    private static Dictionary<GateEdgeKey, int> GateEdgeCounts(
        IReadOnlyList<WorkflowEdge> edges, WorkflowDefinition baseline, WorkflowDefinition applied)
    {
        var counts = new Dictionary<GateEdgeKey, int>();
        foreach (var edge in edges)
        {
            if (!TouchesGate(edge, baseline, applied))
                continue;
            var key = GateEdgeKey.FromEdge(edge);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts;
    }

    private static string? GateEdgeSurplus(
        WorkflowEdge edge,
        WorkflowDefinition baseline,
        WorkflowDefinition applied,
        Dictionary<GateEdgeKey, int> more,
        Dictionary<GateEdgeKey, int> less)
    {
        if (!TouchesGate(edge, baseline, applied))
            return null;
        var key = GateEdgeKey.FromEdge(edge);
        return more[key] > less.GetValueOrDefault(key)
            ? $"gate edge '{edge.From}' -> '{edge.To}' changed and the re-merge stays pending"
            : null;
    }

    private static bool TouchesGate(WorkflowEdge edge, WorkflowDefinition baseline, WorkflowDefinition applied) =>
        IsGate(edge.From, baseline, applied) || IsGate(edge.To, baseline, applied);

    private static bool IsGate(string id, WorkflowDefinition baseline, WorkflowDefinition applied)
    {
        var before = baseline.Node(id);
        var after = applied.Node(id);
        return before?.Kind == ReviewNodeKind.Gate || after?.Kind == ReviewNodeKind.Gate;
    }

    /// <summary>Gate-edge identity. <see cref="WorkflowEdge.Description"/> is intentionally absent.</summary>
    private readonly record struct GateEdgeKey(string From, string To, string Label, int? MaxIterations, string? Overflow)
    {
        public static GateEdgeKey FromEdge(WorkflowEdge edge) =>
            new(edge.From, edge.To, edge.Label ?? "", edge.MaxIterations, edge.Overflow);
    }

    private static bool SameDecisions(WorkflowNode left, WorkflowNode right)
    {
        var a = left.Decisions;
        var b = right.Decisions;
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static string LockReason(WorkflowGuardRefusal refusal) =>
        $"node '{refusal.Node}' is locked by {refusal.Rule.Layer} ({refusal.Rule.Describe()})";

    private static bool Mechanical(WorkflowOverlayResult classified, WorkflowDefinition? old) =>
        old is not null && classified.Effective is { } graph && classified.Applied && !classified.Conflicts.Any(IsBothSides)
        && ReviewWorkflowValidator.Validate(graph).Valid;

    private static string Origin(string? submitted, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return ReviewSourcePins.DraftManual;
        if (submitted is null || string.Equals(submitted.Trim(), stored.Trim(), StringComparison.Ordinal))
            return ReviewSourcePins.DraftProposed;
        return ReviewSourcePins.DraftEdited;
    }

    private static string RevisionName(string workflowName, WorkflowOverlayResult result) =>
        $"{workflowName}+overlay {result.OverlayHash[..12]} on {result.BaseHash[..12]}";

    private static string GraphJson(WorkflowDefinition graph) =>
        JsonSerializer.Serialize(ReviewWorkflowService.ToDto(graph, null), ReviewWorkflowService.GraphJsonOptions);

    private static bool ValidStoredPrefix(string? prefix) =>
        prefix is { Length: >= 12 and <= 64 } && prefix.All(Uri.IsHexDigit);

    private static bool IsBothSides(string conflict) =>
        conflict.Contains("changed on the default and in the overlay", StringComparison.Ordinal);

    private static string Message(SideChange hit) =>
        $"{hit.Operation}: '{hit.Path}' changed on the default and in the overlay";

    private static string? Cap(string? note) =>
        string.IsNullOrEmpty(note) ? null : note.Length <= 2000 ? note : note[..2000];

    private static string Trim64(string value) => value.Length <= 64 ? value : value[..64];

    private static List<SideChange> Compare(WorkflowDefinition oldBase, WorkflowDefinition newBase, string overlayYaml)
    {
        var hits = new List<SideChange>();
        if (!TryRoot(overlayYaml, out var root))
            return hits;
        if (Child(root, "override") is YamlMappingNode overrides)
        {
            foreach (var (key, value) in overrides.Children)
            {
                if (key is not YamlScalarNode idNode || value is not YamlMappingNode body)
                    continue;
                var id = idNode.Value ?? "";
                if (Scalar(body, "description") is { } description)
                    Add(hits, "override", $"{id}.description", Text(oldBase, id, node => node.Description), Text(newBase, id, node => node.Description), description);
                if (Scalar(body, "run") is { } run)
                    Add(hits, "override", $"{id}.run", Text(oldBase, id, node => node.Run), Text(newBase, id, node => node.Run), run);
                if (Scalar(body, "kind") is { } kind)
                    Add(hits, "override", $"{id}.kind", Kind(oldBase, id), Kind(newBase, id), kind);
                foreach (var (name, parameter) in ReviewWorkflowYaml.ParseParams(body))
                    Add(hits, "override", $"{id}.{name}", Param(oldBase, id, [name]), Param(newBase, id, [name]), JsonSerializer.Serialize(parameter, ReviewWorkflowService.GraphJsonOptions));
            }
        }

        if (Child(root, "set") is YamlMappingNode sets)
        {
            foreach (var (key, value) in sets.Children)
            {
                if (key is not YamlScalarNode pathNode)
                    continue;
                var path = pathNode.Value ?? "";
                var dot = path.IndexOf('.');
                if (dot <= 0 || dot == path.Length - 1)
                    continue;
                var (id, field) = (path[..dot], path[(dot + 1)..]);
                var overlay = value is YamlScalarNode scalar ? scalar.Value : JsonSerializer.Serialize(ReviewWorkflowYaml.ParseParams(new YamlMappingNode(new YamlScalarNode("value"), value)).GetValueOrDefault("value"), ReviewWorkflowService.GraphJsonOptions);
                switch (field)
                {
                    case "description":
                        Add(hits, "set", path, Text(oldBase, id, node => node.Description), Text(newBase, id, node => node.Description), overlay);
                        break;
                    case "run":
                        Add(hits, "set", path, Text(oldBase, id, node => node.Run), Text(newBase, id, node => node.Run), overlay);
                        break;
                    case "kind":
                        Add(hits, "set", path, Kind(oldBase, id), Kind(newBase, id), overlay);
                        break;
                    default:
                        if (ParamPath(path, field) is { } segments)
                            Add(hits, "set", path, Param(oldBase, id, segments), Param(newBase, id, segments), overlay);
                        break;
                }
            }
        }

        return hits.GroupBy(hit => (hit.Operation, hit.Path)).Select(group => group.First())
            .OrderBy(hit => hit.Path, StringComparer.Ordinal).ThenBy(hit => hit.Operation, StringComparer.Ordinal).ToList();
    }

    private static void Add(List<SideChange> hits, string operation, string path, ValueSide left, ValueSide right, string? overlay)
    {
        if (left.Present == right.Present && (!left.Present || string.Equals(left.Canonical, right.Canonical, StringComparison.Ordinal)))
            return;
        hits.Add(new SideChange(operation, path, left.Present ? left.Canonical : null, right.Present ? right.Canonical : null, overlay));
    }

    private static ValueSide Text(WorkflowDefinition graph, string id, Func<WorkflowNode, string?> read)
    {
        var node = graph.Node(id);
        if (node is null || read(node) is not { } text)
            return default;
        return new ValueSide(true, text);
    }

    private static ValueSide Kind(WorkflowDefinition graph, string id)
    {
        var node = graph.Node(id);
        return node is null ? default : new ValueSide(true, node.Kind.ToString());
    }

    private static ValueSide Param(WorkflowDefinition graph, string id, IReadOnlyList<string> segments)
    {
        var node = graph.Node(id);
        if (node is null || !TryRead(node.Params, segments, out var value))
            return default;
        return new ValueSide(true, JsonSerializer.Serialize(value, ReviewWorkflowService.GraphJsonOptions));
    }

    private static bool TryRead(object? current, IReadOnlyList<string> segments, out object? value)
    {
        foreach (var segment in segments)
        {
            if (current is not IReadOnlyDictionary<string, object?> map || !map.TryGetValue(segment, out current))
            {
                value = null;
                return false;
            }
        }

        value = current;
        return true;
    }

    private static IReadOnlyList<string>? ParamPath(string path, string field)
    {
        const string Prefix = "params.";
        var segments = (field.StartsWith(Prefix, StringComparison.Ordinal) ? field[Prefix.Length..] : field).Split('.');
        if (field == "params" || segments.Any(segment => segment.Trim().Length == 0))
            return null;
        if (segments[0] is "kind" or "run" or "description" or ReviewWorkflowOverlay.OriginParam or ReviewWorkflowOverlay.LayerParam)
            return null;
        return segments;
    }

    private static (string? Name, string? Hash) ReadExtends(string overlayYaml)
    {
        if (!TryRoot(overlayYaml, out var root))
            return (null, null);
        var extends = Scalar(root, "extends");
        if (string.IsNullOrWhiteSpace(extends))
            return (null, null);
        var at = extends.IndexOf('@');
        return at < 0 ? (extends.Trim(), null) : (extends[..at].Trim(), extends[(at + 1)..].Trim());
    }

    private static bool TryRoot(string overlayYaml, out YamlMappingNode root)
    {
        root = null!;
        try
        {
            var stream = SafeYaml.Load(overlayYaml);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode mapping)
                return false;
            root = mapping;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode node, string key) => Child(node, key) is YamlScalarNode scalar ? scalar.Value : null;

    private readonly record struct ValueSide(bool Present, string? Canonical);

    private sealed record SideChange(string Operation, string Path, string? OldValue, string? NewValue, string? OverlayValue);

    private sealed record Decision(WorkflowDefinition? Graph, WorkflowOverlayResult? Applied, string? Draft, List<string> Conflicts);
}
