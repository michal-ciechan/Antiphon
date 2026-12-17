using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #209: one earlier run of a pull request at the same head, as the duplicate-run rule reads it.</summary>
public sealed record ReviewHeadRunRow(Guid Id, bool DryRun, ReviewRunStatus Status, List<string> DryRunWrites, DateTime StartedAt);

/// <summary>
/// GitHub #209: the runs of one pull request at one head SHA (intake's duplicate-run rule) and the run that approved a head (bot-approve and
/// publish-dry-run skip a second approval). Runs are matched by host, repo (or captured provider repository) and PR number; eval case runs
/// are left out, since an eval repeats a case on the same head by design.
/// </summary>
public static class ReviewHeadRunQueries
{
    /// <summary>The dry-run write kinds that mean a dry run's outcome reached the code host (a published review or approval, a promotion).</summary>
    public static readonly string[] PostedDryRunKinds = ["published", "published-approval", "promoted"];

    private const string PublishedApprovalKind = "published-approval";

    private const int MaxRuns = 50;

    internal static IQueryable<ReviewRun> NonEvaluationRuns(AppDbContext db) =>
        db.ReviewRuns.AsNoTracking().Where(r => r.EvalId == null);

    private static IQueryable<ReviewRun> OfPullRequest(AppDbContext db, ReviewHost host, string repo, string? repositoryKey, int prNumber, Guid? exclude) =>
        NonEvaluationRuns(db).Where(r => r.Subject.Host == host && r.Subject.PrNumber == prNumber
            && (r.Subject.Repo == repo || (repositoryKey != null && r.Subject.ProviderRepositoryKey == repositoryKey))
            && (exclude == null || r.Id != exclude));

    /// <summary>The newest runs (at most 50) of the pull request whose head is <paramref name="headSha"/>, newest first.</summary>
    public static Task<List<ReviewHeadRunRow>> RunsAtHeadAsync(AppDbContext db, ReviewHost host, string repo, string? repositoryKey, int prNumber,
        string headSha, CancellationToken ct) =>
        OfPullRequest(db, host, repo, repositoryKey, prNumber, null)
            .Where(r => r.Subject.HeadSha == headSha)
            .OrderByDescending(r => r.StartedAt).ThenBy(r => r.Id).Take(MaxRuns)
            .Select(r => new ReviewHeadRunRow(r.Id, r.DryRun, r.Status, r.DryRunWrites, r.StartedAt)).ToListAsync(ct);

    /// <summary>Whether a dry run's recorded writes include one that reached the code host.</summary>
    public static bool HasPostedOutcome(IEnumerable<string> dryRunWrites) =>
        dryRunWrites.Any(w => Kind(w, out _) is { } kind && PostedDryRunKinds.Contains(kind, StringComparer.Ordinal));

    /// <summary>
    /// The newest other run of the pull request that approved <paramref name="headSha"/> on the code host: a live run whose bot-approve step
    /// succeeded at that head, or a dry run with a published approval at that head. Null when none did.
    /// </summary>
    public static async Task<Guid?> ApprovedAtHeadAsync(AppDbContext db, ReviewHost host, string repo, string? repositoryKey, int prNumber,
        string headSha, Guid? exclude, CancellationToken ct)
    {
        var runs = await OfPullRequest(db, host, repo, repositoryKey, prNumber, exclude)
            .OrderByDescending(r => r.StartedAt).ThenBy(r => r.Id).Take(MaxRuns)
            .Select(r => new { r.Id, r.DryRun, r.DryRunWrites }).ToListAsync(ct);
        var live = runs.Where(r => !r.DryRun).Select(r => r.Id).ToList();
        // The bot-approve step's summary starts "Approved <short sha>" and its output is the approval record (approvedSha).
        var approvals = live.Count == 0 ? []
            : await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => live.Contains(n.RunId) && n.Status == ReviewNodeStatus.Succeeded && n.Summary != null && n.Summary.StartsWith("Approved "))
                .Select(n => new { n.RunId, n.OutputJson }).ToListAsync(ct);
        foreach (var run in runs)
        {
            if (run.DryRun
                    ? run.DryRunWrites.Any(w => Kind(w, out var sha) == PublishedApprovalKind && Same(sha, headSha))
                    : approvals.Any(a => a.RunId == run.Id && Same(ApprovedSha(a.OutputJson), headSha)))
                return run.Id;
        }
        return null;
    }

    private static bool Same(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A dry-run write's <c>kind</c> and <c>sha</c> (JSON, web casing), or null when it does not parse.</summary>
    private static string? Kind(string write, out string? sha)
    {
        sha = null;
        try
        {
            using var doc = JsonDocument.Parse(write);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            sha = Property(doc.RootElement, "sha");
            return Property(doc.RootElement, "kind");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ApprovedSha(string? output)
    {
        if (string.IsNullOrEmpty(output))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(output);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Property(doc.RootElement, "approvedSha") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Property(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
        }
        return null;
    }
}
