using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Scoped save of a workflow revision (GH-62 S2, D-1/D-6). A save re-validates the graph on the server
/// and inserts a new immutable revision at the instance or one repository (by immutable repository
/// identity); runs already pinned keep their revision. Fresh intake pins the newest saved revision
/// of the narrowest scope (<see cref="ReviewService"/>). Since GH-62 S3 a save may add, remove and rewire
/// nodes and edges; only the entry is fixed (<c>workflow_entry_fixed</c>, D-3).
/// </summary>
public sealed class ReviewWorkflowEditorService(
    IReviewWorkflowEditorStore store,
    IReviewStore reviewStore,
    IUnitOfWork unitOfWork,
    ReviewViewer viewer,
    ReviewReadScope reads,
    ReviewWorkflowService workflows,
    TimeProvider time,
    Microsoft.Extensions.Options.IOptions<Settings.ReviewSettings>? settings = null,
    Layers.ReviewLayerResolver? layerResolver = null)
{
    public const int MaxNameLength = 200;
    public const int MaxNoteLength = 2000;
    public const int MaxPageSize = 100;

    /// <summary>The stored revision, or null with the refusing diagnostics; nothing is stored then.</summary>
    public async Task<(WorkflowRevisionSummaryDto? Saved, WorkflowValidationDto Validation)> SaveAsync(
        SaveWorkflowRevisionRequest request, CancellationToken ct)
    {
        // GH-62 S4: a save for one run's next round is checked against that run and its repository.
        Domain.Entities.ReviewRun? nextRoundRun = null;
        string? repositoryKey;
        if (request.Scope == ReviewWorkflowScope.NextRound)
        {
            if (request.RunId is not { } runId)
                throw new ValidationException("runId", "A next-round workflow names the run it is for.");
            nextRoundRun = await reviewStore.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Subject, tracked: true, ct)
                ?? throw reads.RunNotFound(runId);
            if (nextRoundRun.Status is Domain.Enums.ReviewRunStatus.Closed or Domain.Enums.ReviewRunStatus.Merged)
                throw new ConflictException("The run has finished; it has no next round.", "review_run_finished");
            repositoryKey = nextRoundRun.GitHubRepositoryKey ?? nextRoundRun.Subject.ProviderRepositoryKey;
            if (repositoryKey is not null)
                RequireWrite(ReviewWorkflowScope.Repository, repositoryKey);
            else if (!reads.HasInstanceScope(viewer))
                throw new ForbiddenException("Saving a workflow for this run needs instance-wide access.", "review_workflow_instance_scope");
        }
        else
        {
            repositoryKey = RequireScope(request.Scope, request.RepositoryKey);
            RequireWrite(request.Scope, repositoryKey);
        }

        var name = request.Name?.Trim();
        var note = request.Note?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            throw new ValidationException("name", $"A saved workflow needs a name of at most {MaxNameLength} characters.");
        if (string.IsNullOrEmpty(note) || note.Length > MaxNoteLength)
            throw new ValidationException("note", $"A saved workflow needs a note of at most {MaxNoteLength} characters.");

        var definition = ReviewWorkflowService.ReadCandidate(request.Graph) with { Name = name };
        var validation = workflows.Validate(definition);
        if (EntryChange(definition) is { } entry)
            validation = new WorkflowValidationDto(false, [.. validation.Diagnostics, entry]);
        if (!validation.Valid)
            return (null, validation);

        // GitHub #179: repository and next-round revisions must keep the definitions locked by the instance or org layer.
        if (request.Scope != ReviewWorkflowScope.Instance && settings is not null)
        {
            var org = layerResolver is null ? null : await layerResolver.OrgBundleAsync([], ct);
            var guards = Layers.ReviewGuardSet.From(settings.Value.Layers, org is null ? [] : [org]);
            var index = request.Scope == ReviewWorkflowScope.NextRound ? Layers.ReviewGuardSet.RunIndex : guards.RepoIndex;
            var (missing, changed) = workflows.LockedNodeEdits(definition, guards, index);
            if (missing.Count > 0 || changed.Count > 0)
            {
                var detail = changed.Count == 0
                    ? $"The workflow drops {DescribeLockedNodes(missing)}; a repository or run workflow must keep every locked node."
                    : $"The {request.Scope} workflow changes {DescribeLockedNodes(changed)}"
                        + (missing.Count > 0 ? $" and drops {DescribeLockedNodes(missing)}" : "")
                        + "; a repository or run workflow must keep every locked node unchanged.";
                throw new BadRequestException(detail, "review_guard_rejected");
            }
        }

        var revision = new ReviewWorkflowRevision
        {
            Id = Guid.NewGuid(),
            Name = name,
            Hash = definition.Hash(),
            GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(definition, revisionId: null), ReviewWorkflowService.GraphJsonOptions),
            CreatedAt = time.GetUtcNow().UtcDateTime,
            Scope = request.Scope,
            RepositoryKey = repositoryKey,
            Note = note,
            AuthorLogin = viewer.Login,
        };

        // One save per scope at a time, so two saves from the same base cannot both pass the check.
        await using var transaction = await unitOfWork.BeginAsync(ct, joinExisting: false);
        await store.LockScopeAsync(request.Scope, repositoryKey, ct);
        if (request.BaseRevisionId is { } expected && !request.Force)
        {
            var newest = await store.FindNewestIdAsync(request.Scope, repositoryKey, ct);
            if ((newest ?? Guid.Empty) != expected)
                throw new ConflictException(
                    $"The workflow at this scope changed since you started editing (newest is {(newest is null ? "none" : newest.ToString())}). Reload it, or save with force.",
                    "workflow_save_conflict");
        }

        store.Add(revision);
        if (nextRoundRun is not null)
            nextRoundRun.PendingWorkflowRevisionId = revision.Id;
        await unitOfWork.SaveAsync(ct);
        await transaction.CommitAsync(ct);
        return (ToSummary(revision), validation);
    }

    /// <summary>Saved revisions of one scope, newest first.</summary>
    public async Task<ReviewListDto<WorkflowRevisionSummaryDto>> ListAsync(
        ReviewWorkflowScope scope, string? repositoryKey, int? page, int? pageSize, CancellationToken ct)
    {
        var key = RequireScope(scope, repositoryKey);
        if (key is not null && !reads.HasInstanceScope(viewer) && viewer.RepositoryKeys?.Contains(key) != true)
            throw new ForbiddenException("You need access to the repository to read its workflows.", "review_workflow_repo_scope");

        var size = Math.Clamp(pageSize ?? 20, 1, MaxPageSize);
        var skip = (Math.Max(page ?? 1, 1) - 1) * size;
        var (items, total) = await store.ListAsync(scope, key, skip, size, ct);
        return new ReviewListDto<WorkflowRevisionSummaryDto>(items.Select(ToSummary).ToList(), total);
    }

    private static string? RequireScope(ReviewWorkflowScope scope, string? repositoryKey)
    {
        if (scope == ReviewWorkflowScope.Instance)
            return string.IsNullOrWhiteSpace(repositoryKey) ? null
                : throw new ValidationException("repositoryKey", "An instance-wide workflow names no repository.");
        if (scope != ReviewWorkflowScope.Repository)
            throw new ValidationException("scope", "The scope is Instance or Repository.");
        try
        {
            // The canonical issuer|id form, so intake's captured identity matches it exactly.
            return CodeHostRepositoryIdentity.Parse(repositoryKey?.Trim())?.Key
                ?? throw new ValidationException("repositoryKey", "A repository workflow needs the repository identity.");
        }
        catch (CodeHostException)
        {
            throw new ValidationException("repositoryKey", "The repository identity is issuer|id.");
        }
    }

    private void RequireWrite(ReviewWorkflowScope scope, string? repositoryKey)
    {
        if (scope == ReviewWorkflowScope.Instance && reads.HasInstanceScope(viewer) && !reads.IsWorkflowEditor(viewer))
            throw new ForbiddenException(
                $"'{viewer.Login}' is not on the operator allow-list (Review:WorkflowEditors) for instance-wide workflow saves.",
                "review_workflow_editor_not_allowed");
        if (reads.HasInstanceScope(viewer))
            return;
        if (scope == ReviewWorkflowScope.Instance)
            throw new ForbiddenException("Saving the instance workflow needs instance-wide access.", "review_workflow_instance_scope");
        if (viewer.RepositoryKeys?.Contains(repositoryKey!) != true)
            throw new ForbiddenException("You need access to the repository to save its workflow.", "review_workflow_repo_scope");
    }

    private static string DescribeLockedNodes(IEnumerable<Layers.ReviewGuardRule> rules) =>
        string.Join(", ", rules.Select(rule => $"node '{rule.Target}', locked by {rule.Layer} ({rule.Describe()})"));

    // Intake, Refresh and RequestRound create the entry execution as `intake` (ReviewIntake.NodeId), and
    // the executor enters at the first node running Intake: exactly one such node, with that id (GH-62 S3, D-3).
    private static WorkflowDiagnosticDto? EntryChange(WorkflowDefinition draft)
    {
        var entries = draft.Nodes.Where(node => node.Run == ReviewWalk.EntryRun).Select(node => node.Id).ToList();
        if (entries is [ReviewIntake.NodeId])
            return null;
        return new WorkflowDiagnosticDto("workflow_entry_fixed", "Error",
            $"The entry stays fixed: exactly one node runs {ReviewWalk.EntryRun}, and its id is '{ReviewIntake.NodeId}'.",
            entries.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), null);
    }

    private static WorkflowRevisionSummaryDto ToSummary(ReviewWorkflowRevision revision) => new(
        revision.Id, revision.Hash, revision.Name, revision.Scope, revision.RepositoryKey, revision.Note, revision.AuthorLogin, revision.CreatedAt);
}
