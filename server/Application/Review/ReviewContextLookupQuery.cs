using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #274: <c>GET /api/review-runs/{id}/context-reads</c>. Every lookup the run's reviewers made (Reads with their line ranges, Greps
/// with their patterns, Globs), per iteration and group in call order, with whether the pack held the file, and the lookups more than one
/// group of an iteration made. <see cref="Summary"/> carries the run's numbers for live and dry runs as the eval carries them for cases.
/// </summary>
public sealed record ReviewContextLookupsDto(Guid RunId, ReviewContextLookupSummaryDto Summary, IReadOnlyList<ReviewContextIterationDto> Iterations);

/// <summary>
/// A run's lookup numbers: all calls; Reads, those of files the pack held, of changed files whose diff it did not hold, and of unchanged
/// files; greps and globs; and the calls that repeated a lookup another group of the same iteration made.
/// </summary>
public sealed record ReviewContextLookupSummaryDto(int Lookups, int Reads, int HeldReads, int ChangedReads, int UnchangedReads, int Greps,
    int Globs, int Repeated);

/// <summary>One iteration: its groups' lookups, and the lookups more than one group made (most groups first).</summary>
public sealed record ReviewContextIterationDto(int Iteration, IReadOnlyList<ReviewContextGroupDto> Groups, IReadOnlyList<ReviewContextRepeatDto> Repeats);

/// <summary>One group's lookups in call order; <see cref="OutsidePack"/> counts those not of a held file (searches count).</summary>
public sealed record ReviewContextGroupDto(string Group, int Lookups, int OutsidePack, int Turns, IReadOnlyList<ReviewContextLookupDto> Items);

/// <summary>
/// One call. <see cref="Kind"/> is <c>held</c>, <c>changed</c> or <c>unchanged</c> for a call naming a file (null for a search of a
/// directory or the repo); <see cref="OutsidePack"/> is false only for a held file. <see cref="AlsoBy"/> are the other groups of the
/// iteration that made the same lookup (same tool, file or directory, pattern and filter; a Read's line range is ignored).
/// </summary>
public sealed record ReviewContextLookupDto(int Part, int Turn, int Sequence, string Tool, string? Path, string? SearchPath, string? Pattern,
    string? Glob, int? LineStart, int? LineEnd, IReadOnlyList<string> Files, string? Kind, bool OutsidePack, IReadOnlyList<string> AlsoBy);

/// <summary>A lookup more than one group of an iteration made: the groups, and the calls in all.</summary>
public sealed record ReviewContextRepeatDto(string Tool, string? Path, string? SearchPath, string? Pattern, string? Glob, string? Kind,
    IReadOnlyList<string> Groups, int Calls);

/// <summary>Reads a run's lookups for the API (GitHub #274), after the viewer's repository grants allow the run.</summary>
public sealed class ReviewContextLookupQuery(ReviewReadScope reads, ReviewViewer viewer, IReviewContextReadStore store)
{
    public async Task<ReviewContextLookupsDto> ForRunAsync(Guid runId, CancellationToken ct)
    {
        await reads.RequireRunAsync(runId, viewer, ct);
        return Build(runId, await store.LookupsAsync(runId, ct));
    }

    internal static ReviewContextLookupsDto Build(Guid runId, IReadOnlyList<ReviewContextLookup> rows)
    {
        var iterations = new List<ReviewContextIterationDto>();
        var repeated = 0;
        foreach (var iteration in rows.GroupBy(r => r.Iteration).OrderBy(g => g.Key))
        {
            var byKey = iteration.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
            var groupsOf = byKey.ToDictionary(k => k.Key,
                k => k.Value.Select(r => r.GroupKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
            var groups = iteration.GroupBy(r => r.GroupKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
            {
                var items = g.OrderBy(r => r.Sequence).Select(r => new ReviewContextLookupDto(r.Part, r.Turn, r.Sequence, r.Tool, r.Path, r.SearchPath,
                    r.Pattern, r.Glob, r.LineStart, r.LineEnd, r.Files, r.Kind, r.Kind != ReviewContextLookup.Held,
                    groupsOf[Key(r)].Where(other => other != g.Key).ToList())).ToList();
                return new ReviewContextGroupDto(g.Key, items.Count, items.Count(i => i.OutsidePack), g.Select(r => (r.Part, r.Turn)).Distinct().Count(), items);
            }).ToList();
            var repeats = byKey.Where(k => groupsOf[k.Key].Count > 1)
                .Select(k => new ReviewContextRepeatDto(k.Key.Tool, k.Key.Path, k.Key.SearchPath, k.Key.Pattern, k.Key.Glob, k.Value[0].Kind,
                    groupsOf[k.Key], k.Value.Count))
                .OrderByDescending(r => r.Groups.Count).ThenByDescending(r => r.Calls).ThenBy(r => r.Path ?? r.Pattern, StringComparer.Ordinal)
                .ToList();
            // A lookup's calls by groups past its first repeat another group's lookup.
            repeated += byKey.Where(k => groupsOf[k.Key].Count > 1).Sum(k => k.Value.Count(c => c.GroupKey != groupsOf[k.Key][0]));
            iterations.Add(new ReviewContextIterationDto(iteration.Key, groups, repeats));
        }

        var all = rows.Where(r => r.Tool == ReviewTranscriptLookup.Read).ToList();
        var summary = new ReviewContextLookupSummaryDto(rows.Count, all.Count,
            all.Count(r => r.Kind == ReviewContextLookup.Held), all.Count(r => r.Kind == ReviewContextLookup.Changed),
            all.Count(r => r.Kind == ReviewContextLookup.Unchanged), rows.Count(r => r.Tool == ReviewTranscriptLookup.Grep),
            rows.Count(r => r.Tool == ReviewTranscriptLookup.GlobTool), repeated);
        return new ReviewContextLookupsDto(runId, summary, iterations);
    }

    private static LookupKey Key(ReviewContextLookup r) => new(r.Tool, r.Path, r.SearchPath, r.Pattern, r.Glob);

    private sealed record LookupKey(string Tool, string? Path, string? SearchPath, string? Pattern, string? Glob);
}
