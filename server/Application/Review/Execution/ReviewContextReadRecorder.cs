using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #172: after the reviewers of an iteration finish (collate), the files each group opened or searched, read from its
/// retained transcripts, are stored per run iteration and group (<see cref="ReviewContextRead"/>) with whether its pack held them
/// and the context plan's decision. The files a pack did not hold are the context plan's candidates on later runs of the repo,
/// and the eval reads its reads columns from these rows. Without retained transcripts nothing is recorded. Best effort: a failure
/// is logged and never fails collate. GitHub #201: the rows are returned, so collate keeps each group's read counts
/// (<see cref="Summarise"/>) for the cost footer, the run page and the run API.
/// </summary>
public static class ReviewContextReadRecorder
{
    /// <summary>
    /// The rows recorded for the iteration, and (GitHub #172 follow-up) the groups whose transcripts were read, so a group that
    /// opened nothing still counts for the reads the context plan avoided.
    /// </summary>
    public static async Task<ReviewContextReadCapture> RecordAsync(ReviewWalk walk, string childNodeId, CancellationToken ct)
    {
        try
        {
            return await RecordCoreAsync(walk, childNodeId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            walk.Services.GetService<ILogger<ReviewWalkLog>>()?.LogWarning(
                "Review run {RunId}: reviewer reads not recorded ({ErrorType})", walk.Run.Id, ex.GetType().Name);
            return ReviewContextReadCapture.None;
        }
    }

    /// <summary>
    /// GitHub #201: per group, its file reads (the Read calls its transcripts made) and those of files its pack did not hold, with how
    /// many such files; null when nothing was recorded, so the collate output is unchanged.
    /// </summary>
    public static IReadOnlyList<ReviewGroupReads>? Summarise(IReadOnlyList<ReviewContextRead> rows) =>
        rows.Count == 0
            ? null
            : rows.GroupBy(r => r.GroupKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ReviewGroupReads(g.Key, g.Sum(r => r.Reads), g.Where(r => !r.InPack).Sum(r => r.Reads),
                    g.Count(r => !r.InPack && r.Reads > 0)))
                .ToList();

    private static async Task<ReviewContextReadCapture> RecordCoreAsync(ReviewWalk walk, string childNodeId, CancellationToken ct)
    {
        if (walk.Store is null || walk.Services.GetService<IReviewArtifactStore>() is not { Enabled: true } artifacts)
            return ReviewContextReadCapture.None;
        var iteration = walk.Iteration.Iteration;
        var children = walk.Run.Nodes
            .Where(n => n.NodeId == childNodeId && n.Iteration == iteration && n.ItemKey != null
                && n.Status is ReviewNodeStatus.Succeeded or ReviewNodeStatus.Failed)
            .GroupBy(n => n.ItemKey!).Select(g => g.MaxBy(n => n.Sequence)!).ToList();
        if (children.Count == 0)
            return ReviewContextReadCapture.None;

        var transcripts = new List<(string Group, string Text)>();
        foreach (var child in children)
        {
            var location = ReviewArtifactLocation.For(walk.Run, child);
            var parts = await artifacts.ListAsync(location, ct);
            foreach (var part in Choose(parts))
            {
                if (await artifacts.ReadAsync(location, part.Attempt, part.Part, ct) is { Length: > 0 } text)
                    transcripts.Add((child.ItemKey!, text));
            }
        }

        if (transcripts.Count == 0)
            return ReviewContextReadCapture.None;

        var plan = ReviewContextPlanSteps.PlanOf(walk);
        var inDiff = (await walk.Store.DiffLedgerPathsAsync(walk.Key, iteration, ct))
            .ToHashSet(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            known.UnionWith(await walk.TemplateHeadPathsAsync(ct) ?? []);
        }
        catch (CodeHostException)
        {
        }

        var scope = await walk.ScopeAsync(ct);
        known.UnionWith(scope.Files.Select(f => f.Path));
        known.UnionWith(inDiff);
        if (plan is not null)
            known.UnionWith(plan.PlanLedger.Select(e => e.Path));
        // GitHub #275: the prefetched files, so a read of one is matched.
        if (plan?.Prefetch is { } prefetch)
            known.UnionWith(prefetch.Shared.Concat(prefetch.Groups.SelectMany(g => g.Items.Concat(g.Listed))).Select(i => i.Path));

        // GitHub #295: a group's pack also held the files of its share of the diff (a replica its original's share).
        var settingsKeys = (ReviewWalk.Output<GroupOutput>(walk.LatestOf(Workflows.ReviewWorkflowSteps.GroupChecks))?.Groups ?? [])
            .GroupBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().SettingsGroupKey, StringComparer.Ordinal);
        var shardPaths = (ReviewWalk.Output<PacksOutput>(walk.LatestOf(Workflows.ReviewWorkflowSteps.BuildPacks))?.Shards ?? [])
            .ToDictionary(s => s.GroupKey, s => (IReadOnlySet<string>)s.Paths.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        Func<string, IReadOnlySet<string>?> shardHeld = key => shardPaths.GetValueOrDefault(settingsKeys.GetValueOrDefault(key, key));

        var now = walk.Now();
        // GitHub #275: each group's cited files (its findings); a read of one is marked cited (#275 follow-up: the rules' Used evidence).
        var cited = children.ToDictionary(c => c.ItemKey!, c => (ReviewWalk.Output<ReviewerOutput>(c)?.Findings ?? []).Select(f => f.File)
            .ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var rows = Rows(walk.Run.Id, iteration, walk.Run.Subject.Repo, now, transcripts, known, inDiff, plan, shardHeld);
        MarkCited(rows, cited);
        if (rows.Count > 0)
            await walk.Store.ContextReads.ReplaceAsync(walk.Run.Id, iteration, rows, ct);
        // GitHub #274: every call, with its pattern, turn and whether the pack held the file; replaced even when empty, so a re-run of
        // the iteration does not keep the old calls.
        var changed = scope.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        await walk.Store.ContextReads.ReplaceLookupsAsync(walk.Run.Id, iteration,
            Lookups(walk.Run.Id, iteration, walk.Run.Subject.Repo, now, transcripts, known, inDiff, changed, plan, shardHeld), ct);
        var groups = transcripts.Select(t => t.Group).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        // GitHub #275: what each group did with the files prefetched for it (opened, cited in a finding, or neither); replaced even when
        // empty. The context map lowers a file a group keeps ignoring.
        var prefetches = Prefetches(walk.Run.Id, iteration, walk.Run.Subject.Repo, now, plan?.Prefetch, groups, rows, cited);
        await walk.Store.ContextReads.ReplacePrefetchesAsync(walk.Run.Id, iteration, prefetches, ct);
        return new ReviewContextReadCapture(rows, groups) { Prefetches = prefetches };
    }

    /// <summary>
    /// One row per group and file its transcripts read or searched: the counts, whether the pack held it (its whole diff, or the
    /// plan's full file or snippet) and the plan's decision for it.
    /// </summary>
    internal static List<ReviewContextRead> Rows(Guid runId, int iteration, string repo, DateTime now,
        IEnumerable<(string Group, string Text)> transcripts, IReadOnlySet<string> known, IReadOnlySet<string> inDiff, ReviewContextPlanOutput? plan,
        Func<string, IReadOnlySet<string>?>? shardHeld = null)
    {
        var planned = (plan?.PlanLedger ?? []).GroupBy(e => e.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var rows = new List<ReviewContextRead>();
        foreach (var group in transcripts.GroupBy(t => t.Group, StringComparer.Ordinal))
        {
            // GitHub #275: the group's pack also held the files prefetched for it.
            var prefetched = plan?.Prefetch?.HeldFor(group.Key) ?? new HashSet<string>(StringComparer.Ordinal);
            var shard = shardHeld?.Invoke(group.Key);
            var reads = group.SelectMany(t => ReviewTranscriptReads.Parse(t.Text, known)).ToList();
            foreach (var file in reads.GroupBy(r => r.Path, StringComparer.Ordinal))
            {
                var entry = planned.GetValueOrDefault(file.Key);
                var held = entry is { Decision: ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet };
                rows.Add(new ReviewContextRead
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    Iteration = iteration,
                    Repo = Cut(repo, 256),
                    GroupKey = Cut(group.Key, 200),
                    Path = Cut(file.Key, 1000),
                    Reads = file.Count(r => r.Tool == ReviewTranscriptRead.Read),
                    Greps = file.Count(r => r.Tool == ReviewTranscriptRead.Grep),
                    InPack = inDiff.Contains(file.Key) || held || prefetched.Contains(file.Key) || shard?.Contains(file.Key) == true,
                    PlanDecision = entry?.DecisionName ?? (prefetched.Contains(file.Key) ? ReviewContextPlanRoles.Prefetch : null),
                    CreatedAt = now,
                });
            }
        }

        return rows;
    }

    /// <summary>GitHub #275 follow-up: marks each group's read of a file one of its findings cites.</summary>
    internal static void MarkCited(IEnumerable<ReviewContextRead> rows, IReadOnlyDictionary<string, HashSet<string>> cited)
    {
        foreach (var row in rows)
            row.Cited = cited.GetValueOrDefault(row.GroupKey)?.Contains(row.Path) == true;
    }

    /// <summary>The most lookups stored per run iteration (a runaway transcript must not flood the table).</summary>
    internal const int MaxLookups = 5000;

    /// <summary>
    /// GitHub #274: one row per lookup of each group, in call order across its transcripts, with the file's kind: held by the pack (its
    /// diff, or the plan's full file or snippet), a changed file whose diff it did not hold, or an unchanged file.
    /// </summary>
    internal static List<ReviewContextLookup> Lookups(Guid runId, int iteration, string repo, DateTime now,
        IEnumerable<(string Group, string Text)> transcripts, IReadOnlySet<string> known, IReadOnlySet<string> inDiff,
        IReadOnlySet<string> changed, ReviewContextPlanOutput? plan, Func<string, IReadOnlySet<string>?>? shardHeld = null)
    {
        var held = (plan?.PlanLedger ?? []).Where(e => e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet)
            .Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        held.UnionWith(inDiff);
        var rows = new List<ReviewContextLookup>();
        foreach (var group in transcripts.GroupBy(t => t.Group, StringComparer.Ordinal))
        {
            var sequence = 0;
            var prefetched = plan?.Prefetch?.HeldFor(group.Key) ?? new HashSet<string>(StringComparer.Ordinal);
            var shard = shardHeld?.Invoke(group.Key);
            foreach (var (text, part) in group.Select((t, i) => (t.Text, i)))
            {
                foreach (var lookup in ReviewTranscriptLookups.Parse(text, known))
                {
                    if (rows.Count >= MaxLookups)
                        return rows;
                    rows.Add(new ReviewContextLookup
                    {
                        Id = Guid.NewGuid(),
                        RunId = runId,
                        Iteration = iteration,
                        Repo = Cut(repo, 256),
                        GroupKey = Cut(group.Key, 200),
                        Part = part,
                        Turn = lookup.Turn,
                        Sequence = ++sequence,
                        Tool = lookup.Tool,
                        Path = lookup.Path is { } p ? Cut(p, 1000) : null,
                        SearchPath = lookup.SearchPath,
                        Pattern = lookup.Pattern,
                        Glob = lookup.Glob,
                        LineStart = lookup.LineStart,
                        LineEnd = lookup.LineEnd,
                        Files = [.. lookup.Files],
                        Kind = lookup.Path is not { } path ? null
                            : held.Contains(path) || prefetched.Contains(path) || shard?.Contains(path) == true ? ReviewContextLookup.Held
                            : changed.Contains(path) ? ReviewContextLookup.Changed
                            : ReviewContextLookup.Unchanged,
                        CreatedAt = now,
                    });
                }
            }
        }

        return rows;
    }

    /// <summary>
    /// GitHub #275: one row per file prefetched for a group whose transcripts were read (its tail, and the shared files it picked): whether
    /// the group opened it (a read or a search hit) or cited it in a finding.
    /// </summary>
    internal static List<ReviewContextPrefetch> Prefetches(Guid runId, int iteration, string repo, DateTime now, ReviewContextPrefetchOutput? prefetch,
        IReadOnlyList<string> groups, IReadOnlyList<ReviewContextRead> rows, IReadOnlyDictionary<string, HashSet<string>> cited)
    {
        if (prefetch is null)
            return [];
        var opened = rows.Where(r => r.Reads + r.Greps > 0).GroupBy(r => r.GroupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Path).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var result = new List<ReviewContextPrefetch>();
        foreach (var group in groups)
        {
            var seen = opened.GetValueOrDefault(group) ?? [];
            var findings = cited.GetValueOrDefault(group) ?? [];
            foreach (var (item, placement) in prefetch.PlacedFor(group).DistinctBy(p => p.Item.Path, StringComparer.Ordinal))
            {
                var wasOpened = seen.Contains(item.Path);
                var wasCited = findings.Contains(item.Path);
                result.Add(new ReviewContextPrefetch
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    Iteration = iteration,
                    Repo = Cut(repo, 256),
                    GroupKey = Cut(group, 200),
                    Path = Cut(item.Path, 1000),
                    Placement = placement,
                    Decision = item.DecisionName,
                    By = item.By,
                    Reason = Cut(item.Reason, 1000),
                    Tokens = item.Tokens,
                    Opened = wasOpened,
                    Cited = wasCited,
                    Used = wasOpened || wasCited,
                    CreatedAt = now,
                });
            }
        }

        return result;
    }

    /// <summary>Per attempt, the one-shot stream in preference to the CLI's native file (the same run), plus every delegated range.</summary>
    internal static IEnumerable<ReviewArtifactPart> Choose(IReadOnlyList<ReviewArtifactPart> parts) =>
        parts.Where(p => ReviewArtifactParts.IsTranscript(p.Part)).GroupBy(p => p.Attempt).SelectMany(g =>
        {
            var stream = g.Where(p => p.Part == ReviewArtifactParts.Transcript)
                .Concat(g.Where(p => p.Part == ReviewArtifactParts.NativeTranscript)).Take(1);
            return g.Where(p => p.Part is not (ReviewArtifactParts.Transcript or ReviewArtifactParts.NativeTranscript)).Concat(stream);
        });

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>
/// GitHub #201: one reviewer group's reads in one iteration, from the context ledger (GitHub #172): its file reads (Read calls), those
/// of files its pack did not hold, and how many such files. Kept on the collate output.
/// </summary>
public sealed record ReviewGroupReads(string Group, int Reads, int OutsidePack, int FilesOutsidePack);

/// <summary>
/// GitHub #172 follow-up: what the recorder read for one iteration: the rows it stored and the groups whose retained transcripts it
/// read (empty when none was retained).
/// </summary>
public sealed record ReviewContextReadCapture(IReadOnlyList<ReviewContextRead> Rows, IReadOnlyList<string> Groups)
{
    public static readonly ReviewContextReadCapture None = new([], []);

    /// <summary>GitHub #275: what each group did with the files prefetched for it.</summary>
    public IReadOnlyList<ReviewContextPrefetch> Prefetches { get; init; } = [];
}
