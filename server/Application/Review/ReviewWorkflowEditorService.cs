using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Scoped save of a workflow revision (GH-62 S2, D-1/D-6). A save re-validates the graph on the server
/// and inserts a new immutable revision at the instance or one repository (by immutable repository
/// identity); runs already pinned keep their revision. Fresh intake pins the newest saved revision
/// of the narrowest scope (<see cref="ReviewService"/>). Topology stays the embedded default's until S3.
/// </summary>
public sealed class ReviewWorkflowEditorService(
    AppDbContext db,
    ReviewViewer viewer,
    ReviewReadScope reads,
    ReviewWorkflowService workflows,
    TimeProvider time)
{
    public const int MaxNameLength = 200;
    public const int MaxNoteLength = 2000;
    public const int MaxPageSize = 100;

    /// <summary>The stored revision, or null with the refusing diagnostics; nothing is stored then.</summary>
    public async Task<(WorkflowRevisionSummaryDto? Saved, WorkflowValidationDto Validation)> SaveAsync(
        SaveWorkflowRevisionRequest request, CancellationToken ct)
    {
        var repositoryKey = RequireScope(request.Scope, request.RepositoryKey);
        RequireWrite(request.Scope, repositoryKey);

        var name = request.Name?.Trim();
        var note = request.Note?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            throw new ValidationException("name", $"A saved workflow needs a name of at most {MaxNameLength} characters.");
        if (string.IsNullOrEmpty(note) || note.Length > MaxNoteLength)
            throw new ValidationException("note", $"A saved workflow needs a note of at most {MaxNoteLength} characters.");

        var definition = ReviewWorkflowService.ReadCandidate(request.Graph) with { Name = name };
        var validation = workflows.Validate(definition);
        if (TopologyChange(definition, workflows.Default) is { } change)
            validation = new WorkflowValidationDto(false, [.. validation.Diagnostics, change]);
        if (!validation.Valid)
            return (null, validation);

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
        db.ReviewWorkflowRevisions.Add(revision);
        await db.SaveChangesAsync(ct);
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
        var revisions = db.ReviewWorkflowRevisions.AsNoTracking()
            .Where(revision => revision.Scope == scope && revision.RepositoryKey == key);
        var total = await revisions.CountAsync(ct);
        var items = await revisions.OrderByDescending(revision => revision.CreatedAt).ThenByDescending(revision => revision.Id)
            .Skip(skip).Take(size).ToListAsync(ct);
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
        if (reads.HasInstanceScope(viewer))
            return;
        if (scope == ReviewWorkflowScope.Instance)
            throw new ForbiddenException("Saving the instance workflow needs instance-wide access.", "review_workflow_instance_scope");
        if (viewer.RepositoryKeys?.Contains(repositoryKey!) != true)
            throw new ForbiddenException("You need access to the repository to save its workflow.", "review_workflow_repo_scope");
    }

    // Until S3 the review service still reads waits and intake from the embedded topology.
    private static WorkflowDiagnosticDto? TopologyChange(WorkflowDefinition draft, WorkflowDefinition baseline)
    {
        static HashSet<string> Nodes(WorkflowDefinition d) => d.Nodes.Select(n => $"{n.Id}\n{n.Kind}").ToHashSet(StringComparer.Ordinal);
        static List<string> Edges(WorkflowDefinition d) => d.Edges.Select(e => $"{e.From}\n{e.To}\n{e.Label}").Order(StringComparer.Ordinal).ToList();

        var nodes = Nodes(draft);
        nodes.SymmetricExceptWith(Nodes(baseline));
        if (nodes.Count == 0 && Edges(draft).SequenceEqual(Edges(baseline), StringComparer.Ordinal))
            return null;
        return new WorkflowDiagnosticDto("workflow_topology_change", "Error",
            "Saving added, removed or reconnected nodes and edges is not supported yet; edit node configuration only.",
            nodes.Select(n => n[..n.IndexOf('\n')]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), null);
    }

    private static WorkflowRevisionSummaryDto ToSummary(ReviewWorkflowRevision revision) => new(
        revision.Id, revision.Hash, revision.Name, revision.Scope, revision.RepositoryKey, revision.Note, revision.AuthorLogin, revision.CreatedAt);
}
