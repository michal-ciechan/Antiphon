using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #172 follow-up: one run iteration's context metrics, recorded on the collate output of every run (started by the API, a
/// webhook or an eval), so the context plan's trade-off can be measured on live dry runs and not only in evals: the plan's mode and
/// shared section, the reviewer groups, the packs' tokens (each reviewer's first request), the reviewers' prompt-cache reads and
/// writes and their shared-prefix hit (GitHub #162 follow-up), and, when transcripts were retained, the reviewers' reads (of files
/// the pack held and of files it did not) and the reads the plan avoided.
/// </summary>
/// <param name="PlanMode">The context plan's mode (<c>rules</c>, <c>model</c>), or <c>off</c> when no plan ran.</param>
/// <param name="Groups">The reviewer groups that got a pack.</param>
public sealed record ReviewContextMetrics(int Iteration, string PlanMode, int Groups)
{
    /// <summary>Every group's pack (each reviewer's first request), summed; tokens at four characters a token.</summary>
    public long PackTokens { get; init; }

    /// <summary>The context plan's shared section, which every group's pack carries; 0 without a plan.</summary>
    public long SharedPlanTokens { get; init; }

    /// <summary>The shared section over the groups: the extra prompt tokens the plan added to the run's first requests.</summary>
    public long ExtraPlanTokens => SharedPlanTokens * Groups;

    /// <summary>The reviewer calls' input tokens read from the provider's prompt cache, over every attempt.</summary>
    public long CacheReadTokens { get; init; }

    /// <summary>The reviewer calls' input tokens written to the provider's prompt cache, over every attempt.</summary>
    public long CacheWriteTokens { get; init; }

    /// <summary>GitHub #162 follow-up: the shared prefix over the reviewer calls that reported it; null when none did.</summary>
    public long? PrefixTokens { get; init; }

    /// <summary>GitHub #162 follow-up: the part of it their first turns read from the cache; null when none reported it.</summary>
    public long? PrefixHitTokens { get; init; }

    /// <summary>Whether any reviewer transcript was read (without retained transcripts the read counts are zero, not measured).</summary>
    public bool ReadsRecorded { get; init; }

    /// <summary>The reviewers' <c>Read</c> and <c>Grep</c> calls on files.</summary>
    public int Reads { get; init; }

    /// <summary>Of <see cref="Reads"/>, those of files the pack already held (its diff, or the plan's full file or snippet).</summary>
    public int HeldReads { get; init; }

    /// <summary>Of <see cref="Reads"/>, those of files the pack did not hold.</summary>
    public int MissedReads { get; init; }

    /// <summary>Files reviewers opened that the context plan had marked <c>skip</c>.</summary>
    public int OpenedSkipped { get; init; }

    /// <summary>
    /// The reads the context plan avoided, at most: per group whose transcripts were read, the files the plan held for it (full or
    /// snippet, shared or in its tail) that it did not open. 0 without a plan; compare <see cref="Reads"/> with a plan-off run of the
    /// same change for the measured difference.
    /// </summary>
    public int ReadsAvoided { get; init; }

    /// <summary>GitHub #275: the per-group prefetch's mode (<c>rules</c>, <c>model</c>), or null when it was off.</summary>
    public string? PrefetchMode { get; init; }

    /// <summary>GitHub #275: group and file pairs prefetched (each group's tail, and the shared files it picked).</summary>
    public int PrefetchItems { get; init; }

    /// <summary>GitHub #275: of <see cref="PrefetchItems"/>, those whose group opened the file or cited it (when transcripts were read).</summary>
    public int PrefetchUsed { get; init; }

    /// <summary>GitHub #275: the prompt tokens the prefetch added to the run's first requests (expected; the cache columns are measured).</summary>
    public long PrefetchTokens { get; init; }

    /// <summary>Measured first-turn writes for the packs carrying prefetch, including the rest of those prompts.
    /// Null when prefetch was off, a receiving group did not report valid writes or the total is out of range.</summary>
    public long? PrefetchCacheWriteTokens { get; init; }

    /// <summary>The estimated prefetch share of those writes. Providers report usage for a request as a whole.</summary>
    public long? EstimatedPrefetchCacheWriteTokens { get; init; }

    /// <summary>
    /// The metrics of one iteration from its plan, groups, packs, reviewer executions (every attempt) and the reads the recorder took
    /// from their transcripts.
    /// </summary>
    public static ReviewContextMetrics From(int iteration, ReviewContextPlanOutput? plan, IReadOnlyList<ReviewGroup> groups, PacksOutput? packs,
        IReadOnlyList<ReviewNodeExecution> reviewers, ReviewContextReadCapture reads)
    {
        var byGroup = reviewers.Where(r => r.ItemKey is not null).GroupBy(r => r.ItemKey!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Sequence).Select(PrefixCacheOf).FirstOrDefault(p => p is not null),
                StringComparer.Ordinal);
        var prefixes = byGroup.Values.OfType<ReviewPrefixCacheUse>().ToList();
        var (writes, estimated) = PrefetchWrites(plan?.Prefetch, groups, packs, byGroup);
        var rows = reads.Rows;
        var groupCount = packs?.Packs.Count ?? groups.Count;
        return new ReviewContextMetrics(iteration, plan?.Mode ?? "off", groupCount)
        {
            PackTokens = packs?.Packs.Sum(p => (long)p.Tokens) ?? 0,
            SharedPlanTokens = packs?.ContextPlanTokens ?? (plan is null ? 0 : plan.SharedTokens),
            CacheReadTokens = reviewers.Aggregate(0L, (sum, r) => ReviewTokenCount.Add(sum, r.PromptCacheReadTokens ?? 0)),
            CacheWriteTokens = reviewers.Aggregate(0L, (sum, r) => ReviewTokenCount.Add(sum, r.PromptCacheWriteTokens ?? 0)),
            PrefixTokens = prefixes.Count == 0 ? null : prefixes.Aggregate(0L, (sum, p) => ReviewTokenCount.Add(sum, p.PrefixTokens)),
            PrefixHitTokens = prefixes.Count == 0 ? null : prefixes.Aggregate(0L, (sum, p) => ReviewTokenCount.Add(sum, p.PrefixHitTokens)),
            ReadsRecorded = reads.Groups.Count > 0 || rows.Count > 0,
            Reads = rows.Sum(r => r.Reads + r.Greps),
            HeldReads = rows.Where(r => r.InPack).Sum(r => r.Reads + r.Greps),
            MissedReads = rows.Where(r => !r.InPack).Sum(r => r.Reads + r.Greps),
            OpenedSkipped = rows.Where(r => r.PlanDecision == "skip").Select(r => r.Path).Distinct(StringComparer.Ordinal).Count(),
            ReadsAvoided = plan is null ? 0 : ReadsAvoidedBy(plan, groups, reads),
            PrefetchMode = plan?.Prefetch?.Mode,
            PrefetchItems = plan?.Prefetch is { } prefetch ? prefetch.Groups.Sum(g => g.Items.Count + g.SharedPaths.Count) : 0,
            PrefetchUsed = reads.Prefetches.Count(p => p.Used),
            PrefetchTokens = plan?.Prefetch?.ExpectedExtraTokens ?? 0,
            PrefetchCacheWriteTokens = writes,
            EstimatedPrefetchCacheWriteTokens = estimated,
        };
    }

    private static (long? Measured, long? Estimated) PrefetchWrites(ReviewContextPrefetchOutput? prefetch,
        IReadOnlyList<ReviewGroup> groups, PacksOutput? packs, IReadOnlyDictionary<string, ReviewPrefixCacheUse?> byGroup)
    {
        if (prefetch is null)
            return (null, null);

        // A shared file reaches every pack, including groups that didn't pick it. Replicas receive their original's tail.
        var shared = prefetch.Shared.Sum(i => (long)i.Tokens);
        var keys = packs?.Packs.Select(p => p.Group) ?? (groups.Count > 0 ? groups.Select(g => g.Key) : prefetch.Groups.Select(g => g.Group));
        long measured = 0, estimated = 0;
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            var group = groups.FirstOrDefault(g => g.Key == key);
            var tail = group?.Shadow == true ? 0 : prefetch.For(group?.SettingsGroupKey ?? key)?.Items.Sum(i => (long)i.Tokens) ?? 0;
            if (tail + shared == 0)
                continue;
            if (byGroup.GetValueOrDefault(key) is not { } use || use.FirstTurnCacheWrite < 0
                || use.FirstTurnCacheWrite > long.MaxValue - measured || use.PrefixTokens < 0
                || use.PrefixHitTokens < 0 || use.PrefixHitTokens > use.PrefixTokens)
                return (null, null);

            measured += use.FirstTurnCacheWrite;
            // The shared part can cost at most the prefix miss. A prompt with no separate prefix carries everything in its tail.
            var missed = use.PrefixTokens == 0 ? shared : use.PrefixTokens - use.PrefixHitTokens;
            estimated += Math.Min(use.FirstTurnCacheWrite, tail + Math.Min(shared, missed));
        }
        return (measured, estimated);
    }

    /// <summary>
    /// Per group whose transcripts were read: the plan's held files for it (a file only one group's checks declared is that group's;
    /// every other full file or snippet is shared) that it did not open.
    /// </summary>
    internal static int ReadsAvoidedBy(ReviewContextPlanOutput plan, IReadOnlyList<ReviewGroup> groups, ReviewContextReadCapture reads)
    {
        var held = plan.PlanLedger.Where(e => e.Decision is ReviewContextPlanDecision.Full or ReviewContextPlanDecision.Snippet).ToList();
        var opened = reads.Rows.GroupBy(r => r.GroupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Path).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var avoided = 0;
        foreach (var group in reads.Groups.Union(opened.Keys, StringComparer.Ordinal))
        {
            var seen = opened.GetValueOrDefault(group) ?? [];
            avoided += held.Count(e => HeldFor(e, group, groups) && !seen.Contains(e.Path));
            // GitHub #275: and the files prefetched for it that it did not open.
            if (plan.Prefetch is { } prefetch)
                avoided += prefetch.HeldFor(group).Count(p => !seen.Contains(p) && held.All(e => e.Path != p));
        }

        return avoided;
    }

    /// <summary>Whether a held entry is in <paramref name="group"/>'s pack, as <c>ReviewContextPlanPack</c> places it.</summary>
    private static bool HeldFor(ReviewContextPlanEntry entry, string group, IReadOnlyList<ReviewGroup> groups)
    {
        if (entry is not { Role: ReviewContextPlanRoles.Declared, Checks: { Count: > 0 } declaredBy })
            return true;
        var owners = groups.Where(g => g.CheckIds.Any(id => declaredBy.Contains(id, StringComparer.OrdinalIgnoreCase))).Select(g => g.Key).ToList();
        return owners.Count != 1 || owners[0] == group;
    }

    /// <summary>
    /// "plan rules: shared 19.8k x 4 groups = 79.2k extra; packs 340.0k tokens; prompt cache 120.0k read, 380.0k written; prefix hit 0 of
    /// 79.2k; reads 11 (2 of files the pack held, 9 outside it), 6 avoided". Without retained transcripts: "reads not recorded".
    /// </summary>
    public string Text()
    {
        var text = new StringBuilder("plan ").Append(PlanMode);
        if (SharedPlanTokens > 0)
            text.Append(": shared ").Append(Kilo(SharedPlanTokens)).Append(" x ").Append(GroupCount()).Append(" = ").Append(Kilo(ExtraPlanTokens))
                .Append(" extra");
        else
            text.Append(", ").Append(GroupCount());
        text.Append("; packs ").Append(Kilo(PackTokens)).Append(" tokens; prompt cache ").Append(Kilo(CacheReadTokens)).Append(" read, ")
            .Append(Kilo(CacheWriteTokens)).Append(" written");
        if (PrefixTokens is { } prefix)
            text.Append("; prefix hit ").Append(Kilo(PrefixHitTokens ?? 0)).Append(" of ").Append(Kilo(prefix));
        if (PrefetchMode is not null)
        {
            text.Append("; prefetch ").Append(PrefetchMode).Append(' ').Append(PrefetchItems.ToString(CultureInfo.InvariantCulture))
                .Append(PrefetchItems == 1 ? " file" : " files");
            if (ReadsRecorded)
                text.Append(" (").Append(PrefetchUsed.ToString(CultureInfo.InvariantCulture)).Append(" used)");
            text.Append(", +").Append(Kilo(PrefetchTokens)).Append(" tokens expected");
            if (PrefetchCacheWriteTokens is { } writes && EstimatedPrefetchCacheWriteTokens is { } estimated)
                text.Append(", first-turn cache writes on those packs ").Append(Kilo(writes)).Append(" tokens (estimated prefetch share ")
                    .Append(Kilo(estimated)).Append(')');
            else
                text.Append(", first-turn cache writes unavailable");
        }
        if (!ReadsRecorded)
            return text.Append("; reads not recorded (no retained transcripts)").ToString();
        text.Append("; reads ").Append(Reads.ToString(CultureInfo.InvariantCulture)).Append(" (")
            .Append(HeldReads.ToString(CultureInfo.InvariantCulture)).Append(" of files the pack held, ")
            .Append(MissedReads.ToString(CultureInfo.InvariantCulture)).Append(" outside it)");
        if (PlanMode != "off" || PrefetchMode is not null)
            text.Append(", ").Append(ReadsAvoided.ToString(CultureInfo.InvariantCulture)).Append(" avoided");
        if (OpenedSkipped > 0)
            text.Append(", ").Append(OpenedSkipped.ToString(CultureInfo.InvariantCulture)).Append(OpenedSkipped == 1 ? " file" : " files")
                .Append(" opened that the plan skipped");
        return text.ToString();
    }

    /// <summary>The metrics on a run's collate outputs, by iteration (the latest collate of each); empty when none recorded them.</summary>
    public static IReadOnlyList<ReviewContextMetrics> Of(ReviewRun run) =>
        run.Nodes.Where(n => n.OutputJson is { } json && json.Contains("\"contextMetrics\"", StringComparison.Ordinal))
            .GroupBy(n => n.Iteration).OrderBy(g => g.Key)
            .Select(g => g.OrderByDescending(n => n.Sequence).Select(n => Read<StoredMetrics>(n.OutputJson)?.ContextMetrics)
                .FirstOrDefault(m => m is not null))
            .OfType<ReviewContextMetrics>().ToList();

    private string GroupCount() => Groups == 1 ? "1 group" : $"{Groups.ToString(CultureInfo.InvariantCulture)} groups";

    private static string Kilo(long tokens) => ReviewContextPlanOutput.Tokens(tokens);

    private static ReviewPrefixCacheUse? PrefixCacheOf(ReviewNodeExecution execution) =>
        execution.OutputJson is { } json && json.Contains("\"prefixCache\"", StringComparison.Ordinal)
            ? Read<StoredPrefixCache>(json)?.PrefixCache
            : null;

    private static T? Read<T>(string? json) where T : class
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<T>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StoredPrefixCache(ReviewPrefixCacheUse? PrefixCache);

    private sealed record StoredMetrics(ReviewContextMetrics? ContextMetrics);
}
