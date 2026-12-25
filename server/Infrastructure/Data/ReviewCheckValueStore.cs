using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #358: the per-check report's reads. The select step's output (<c>{ candidates }</c>) and the group step's
/// (<c>{ groups: [{ key, checkIds, ... }] }</c>) are read from each round's latest execution of the node; reviewer calls are the
/// review fan-out's item executions (agent steps keyed by group); verifier drops come from the verifier's output.
/// </summary>
public sealed class ReviewCheckValueStore(AppDbContext db) : IReviewCheckValueStore
{
    /// <summary>ReviewThreadSync.ExternalFlag: a finding imported from a thread on the code host.</summary>
    private const string ExternalFlag = "external";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ReviewCheckValueData> LoadAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var ids = runIds.Distinct().ToArray();
        if (ids.Length == 0)
            return new([], [], [], [], []);

        var outputs = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => ids.Contains(n.RunId) && n.ItemKey == null && n.OutputJson != null
                        && (n.Status == ReviewNodeStatus.Succeeded || n.Status == ReviewNodeStatus.FailedContinued)
                        && (EF.Functions.JsonExists(n.OutputJson, "candidates") || EF.Functions.JsonExists(n.OutputJson, "groups")
                            || EF.Functions.JsonExists(n.OutputJson, "dropped") && EF.Functions.JsonExists(n.OutputJson, "verified")))
            .Select(n => new { n.RunId, n.NodeId, n.Iteration, n.Sequence, n.OutputJson })
            .ToListAsync(ct);
        var latest = outputs.GroupBy(n => (n.RunId, n.NodeId, n.Iteration)).Select(g => g.MaxBy(n => n.Sequence)!).ToList();

        var selections = new List<ReviewCheckValueSelectionRow>();
        var groups = new List<ReviewCheckValueGroupRow>();
        var drops = new List<ReviewCheckValueDropRow>();
        foreach (var output in latest)
        {
            StoredOutput? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<StoredOutput>(output.OutputJson!, Json);
            }
            catch (JsonException)
            {
                continue;
            }

            if (parsed is null)
                continue;
            foreach (var c in parsed.Candidates ?? [])
                if (c.Id is { Length: > 0 } id)
                    selections.Add(new(output.RunId, output.Iteration, id, c.Title, c.Selected, c.Shadow, c.ShadowSelected));
            // The fan-out's own output also has "groups" (a record per group, with a check count and no check ids); only the group step
            // stores the check ids.
            foreach (var g in parsed.Groups ?? [])
                if (g.Key is { Length: > 0 } key && g.CheckIds is { Count: > 0 } checks)
                    groups.Add(new(output.RunId, output.Iteration, key, g.OriginalGroupKey ?? key, checks, g.Own, g.Bypass, g.Shadow));
            foreach (var d in parsed.Dropped ?? [])
                if (d.Check is { Length: > 0 } check)
                    drops.Add(new(output.RunId, check));
        }

        var groupKeys = groups.Select(g => g.Key).Distinct(StringComparer.Ordinal).ToArray();
        var calls = groupKeys.Length == 0 ? []
            : await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => ids.Contains(n.RunId) && n.Kind == ReviewNodeKind.Agent && n.ItemKey != null && groupKeys.Contains(n.ItemKey))
                .Select(n => new ReviewCheckValueCallRow(n.RunId, n.Iteration, n.ItemKey!, n.CostUsd))
                .ToListAsync(ct);

        var findings = await db.ReviewFindings.AsNoTracking()
            .Where(f => ids.Contains(f.RunId) && f.CheckId != null && !f.Flags.Contains(ExternalFlag))
            .Join(db.ReviewRuns.AsNoTracking(), f => f.RunId, r => r.Id, (f, r) => new
            {
                f.RunId, f.CheckId, f.Placement, f.Status, Ended = r.Status == ReviewRunStatus.Merged || r.Status == ReviewRunStatus.Closed,
            })
            .ToListAsync(ct);

        return new(selections, groups, calls,
            findings.Select(f => new ReviewCheckValueFindingRow(f.RunId, f.CheckId!, f.Placement, f.Status, f.Ended)).ToList(), drops);
    }

    private sealed record StoredOutput(List<StoredCandidate>? Candidates, List<StoredGroup>? Groups, List<StoredDrop>? Dropped);

    private sealed record StoredCandidate(string? Id, string? Title, bool Selected, bool Shadow, bool ShadowSelected);

    private sealed record StoredGroup(string? Key, List<string>? CheckIds, bool Bypass, bool Own, bool Shadow, string? OriginalGroupKey);

    private sealed record StoredDrop(string? Check);
}
