using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #237 (D6): architecture iteration on a plan. A person comments on a section; the comments go to an agent, which revises
/// the plan file and commits it; every commit that touched the file is a revision, and any two can be diffed. Plans stay files in
/// git (the plan reader's rule): this stores comments only and reads history with read-only git commands.
/// </summary>
public sealed partial class PlanIterationService(
    PlanCatalogService plans,
    IGitWorkspace git,
    IFlowStore store,
    AgentTaskService tasks,
    TimeProvider time,
    ILogger<PlanIterationService> logger)
{
    public const int MaxCommentChars = 8_000;
    public const int MaxSectionChars = 300;
    public const int MaxRevisions = 50;
    public const int MaxDiffChars = 200_000;

    public async Task<List<PlanCommentDto>> CommentsAsync(string? path, string file, CancellationToken ct)
    {
        var root = await PlanRootAsync(path, file, ct);
        return (await store.PlanCommentsAsync(root, file, ct)).Select(ToDto).ToList();
    }

    public async Task<PlanCommentDto> AddCommentAsync(AddPlanCommentRequest request, string author, CancellationToken ct)
    {
        var body = request.Body?.Trim() ?? "";
        var section = request.Section?.Trim() ?? "";
        if (body.Length == 0 || body.Length > MaxCommentChars)
            throw new ValidationException("body", $"A comment is 1 to {MaxCommentChars} characters.");
        if (section.Length == 0 || section.Length > MaxSectionChars)
            throw new ValidationException("section", $"Name the section (1 to {MaxSectionChars} characters).");
        var root = await PlanRootAsync(request.Path, request.File, ct);
        var revision = Sha(request.Revision) ?? await CurrentRevisionAsync(root, request.File, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var comment = new PlanComment
        {
            Id = Guid.NewGuid(), Root = root, File = request.File, Section = section, Revision = revision, Body = body, Author = author,
            State = PlanComment.Open, CreatedAt = now, UpdatedAt = now,
        };
        await store.AddPlanCommentAsync(comment, ct);
        return ToDto(comment);
    }

    /// <summary>
    /// Sends the plan's open comments to a Plan agent in a worktree of the plan's repo: it applies each comment to its section, commits
    /// only the plan file and replies with the commit. The commit is the next revision (listed here on any branch).
    /// </summary>
    public async Task<SendPlanCommentsResultDto> SendAsync(SendPlanCommentsRequest request, string viewer, CancellationToken ct)
    {
        var root = await PlanRootAsync(request.Path, request.File, ct);
        var open = (await store.PlanCommentsAsync(root, request.File, ct)).Where(c => c.State == PlanComment.Open).ToList();
        if (open.Count == 0)
            throw new ConflictException("The plan has no open comments to send.", "plan_comments_none");
        var plan = (await plans.ReadAsync(root, request.File, null, ct)).Plan;
        var brief = new StringBuilder()
            .AppendLine($"Revise the plan {request.File} (\"{plan.Title}\") for its architecture review (GitHub #237). Requested by {viewer}.")
            .AppendLine("Apply each comment to the section it names and leave the other sections as they are. Commit only the plan file, with the message")
            .AppendLine($"\"docs: revise {Path.GetFileName(request.File)} per review comments\", and reply with the commit SHA and one line per comment (done, or why not).")
            .AppendLine("The plan reader lists your commit as the next revision and shows its diff; the reviewer approves a revision, not the file.");
        if (!string.IsNullOrWhiteSpace(request.Note))
            brief.AppendLine($"Note from {viewer}: {request.Note.Trim()}");
        brief.AppendLine();
        foreach (var group in open.GroupBy(c => c.Section))
        {
            brief.AppendLine($"## {group.Key}");
            foreach (var comment in group)
                brief.AppendLine($"- {comment.Author}{(comment.Revision is { Length: > 0 } r ? $" (on {r[..Math.Min(10, r.Length)]})" : "")}: {comment.Body}");
            brief.AppendLine();
        }

        var caller = new AgentTaskService.Caller(null, null, root, OwnerLogin: viewer);
        var created = await tasks.CreateAsync(new CreateAgentTaskRequest(brief.ToString(), $"Revise plan: {plan.Title}", Role: AgentTaskRole.Plan,
            Workspace: WorkspaceMode.Worktree, WorkingDirectory: root), caller, ct);
        await store.MarkPlanCommentsSentAsync(open.Select(c => c.Id).ToList(), created.Id, time.GetUtcNow().UtcDateTime, ct);
        logger.LogInformation("{Viewer} sent {Count} plan comment(s) on {File} to task {TaskId}", viewer, open.Count, request.File, created.Id);
        return new SendPlanCommentsResultDto(created.Id, open.Count, "worktree");
    }

    /// <summary>Every commit (on any branch) that changed the plan file, newest first.</summary>
    public async Task<List<PlanRevisionDto>> RevisionsAsync(string? path, string file, CancellationToken ct)
    {
        var root = await PlanRootAsync(path, file, ct);
        var (code, stdout, _) = await git.RunReadOnlyAsync(root, ct, "log", "--all", $"-n{MaxRevisions}", "--format=%H%x1f%an%x1f%aI%x1f%s", "--", file);
        if (code != 0)
            return [];
        var revisions = new List<PlanRevisionDto>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\x1f');
            if (parts.Length >= 4 && DateTime.TryParse(parts[2], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at))
                revisions.Add(new PlanRevisionDto(parts[0], parts[1], at, parts[3]));
        }

        return revisions;
    }

    /// <summary>The plan file's diff between two revisions (commits).</summary>
    public async Task<PlanDiffDto> DiffAsync(string? path, string file, string from, string to, CancellationToken ct)
    {
        var root = await PlanRootAsync(path, file, ct);
        var a = Sha(from) ?? throw new ValidationException("from", "from must be a commit SHA.");
        var b = Sha(to) ?? throw new ValidationException("to", "to must be a commit SHA.");
        var (code, stdout, stderr) = await git.RunReadOnlyAsync(root, ct, "diff", "--no-color", a, b, "--", file);
        if (code != 0)
            throw new NotFoundException("PlanRevision", $"{a}..{b}: {stderr.Trim()}");
        return new PlanDiffDto(file, a, b, stdout.Length > MaxDiffChars ? stdout[..MaxDiffChars] + "\n[truncated]" : stdout);
    }

    /// <summary>The last commit that changed the plan file on the checkout's HEAD, or null (an uncommitted file).</summary>
    public async Task<string?> CurrentRevisionAsync(string root, string file, CancellationToken ct)
    {
        var (code, stdout, _) = await git.RunReadOnlyAsync(root, ct, "log", "-1", "--format=%H", "--", file);
        return code == 0 ? Sha(stdout.Trim()) : null;
    }

    /// <summary>The plan's text at <paramref name="revision"/> (null: the file as it is now).</summary>
    public async Task<string?> ContentAsync(string root, string file, string? revision, CancellationToken ct)
    {
        try
        {
            return (await plans.ReadAsync(root, file, revision, ct)).Content;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    /// <summary>The newest plan that is about the card (its header cites the identifier), in the card's repo checkout.</summary>
    public async Task<(string Root, string File)?> PlanForCardAsync(string? repoPath, string identifier, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || string.IsNullOrWhiteSpace(identifier) || plans.ResolveRoot(repoPath) is not { } root)
            return null;
        var catalog = await plans.ListAsync(root, ct);
        var plan = catalog.Plans.Where(p => p.Cards.Contains(identifier, StringComparer.OrdinalIgnoreCase)).OrderByDescending(p => p.ModifiedAt).FirstOrDefault();
        return plan is null ? null : (root, plan.RelativePath);
    }

    public string ResolveRoot(string? path) =>
        plans.ResolveRoot(path) ?? throw new NotFoundException("PlanRoot", path ?? "(server root)");

    /// <summary>The plan's repo root, after the plan reader's own check that the file is a plan inside it.</summary>
    private async Task<string> PlanRootAsync(string? path, string file, CancellationToken ct)
    {
        var root = ResolveRoot(path);
        await plans.ReadAsync(root, file, null, ct);
        return root;
    }

    private static string? Sha(string? text) => text is { } t && ShaPattern().IsMatch(t.Trim()) ? t.Trim().ToLowerInvariant() : null;

    private static PlanCommentDto ToDto(PlanComment c) =>
        new(c.Id, c.File, c.Section, c.Revision, c.Body, c.Author, c.State, c.TaskId, c.CreatedAt);

    [GeneratedRegex("^[0-9a-fA-F]{7,64}$")]
    private static partial Regex ShaPattern();
}
