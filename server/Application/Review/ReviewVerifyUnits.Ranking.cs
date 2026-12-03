using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review;

internal sealed record ReviewRankOptions(int BudgetTokens, int Top, string? PathGlob = null,
    string? Kind = null, bool? Tests = null, bool IncludeRelated = true);

internal sealed record ReviewRankedContext(string Text, IReadOnlyList<ReviewSelectedUnit> Units);

internal static partial class ReviewVerifyUnits
{
    internal static async Task<ReviewRankedContext> RankAsync(ReviewWalk walk, DeltaScope scope,
        ReviewCheck? check, FindingCandidate? finding, ReviewRankOptions options, CancellationToken ct, bool quoted = false)
    {
        var sections = ReviewDiffAnchors.Sections(await walk.DiffAsync(scope.Range, ct));
        var related = options.IncludeRelated
            ? (await walk.RelatedPathsAsync(finding is null ? [check!.Id] : (finding.AlsoChecks ?? []).Prepend(finding.Check),
                ct, scope, finding?.File)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var paths = scope.Files.Where(file => file.Status != CodeHostFileStatus.Deleted)
            .GroupBy(file => file.Path, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var matcher = MatcherFor(options.PathGlob is null ? [] : [options.PathGlob]);
        var triggerPaths = MatcherFor(check?.Triggers.Globs ?? []);
        var exactTerms = (check?.Triggers.Symbols ?? []).SelectMany(Words).ToHashSet(StringComparer.Ordinal);
        var terms = Words(finding is null
            ? $"{check!.Id} {check.Title} {check.Selector}"
            : $"{finding.Title} {finding.Body} {finding.Anchor}");
        terms.RemoveWhere(term => term.Length < 4);

        var candidates = new List<(Unit Unit, int Score, bool Anchor, bool Relevant)>();
        foreach (var path in paths.Keys.Concat(related).Concat(finding is null ? [] : [finding.File])
                     .Distinct(StringComparer.Ordinal)
                     .OrderByDescending(path => path == finding?.File)
                     .ThenByDescending(path => triggerPaths?.Match(path).HasMatches == true)
                     .ThenByDescending(path => related.Contains(path))
                     .ThenByDescending(path => ChangeSize(paths.GetValueOrDefault(path)))
                     .ThenBy(path => path, StringComparer.Ordinal)
                     .Where(path => (matcher is null || matcher.Match(path).HasMatches)
                         && (options.Tests is null || options.Tests == ReviewRelatedFiles.IsTest(path)))
                     .Take(ReviewWalk.MaxContextFiles))
        {
            var isTest = ReviewRelatedFiles.IsTest(path);
            var changed = paths.GetValueOrDefault(path);
            var edits = ReviewDiffAnchors.ChangedHeadLines(sections.GetValueOrDefault(path));
            var risk = (isTest ? 0 : 6) + (ReviewRelatedFiles.IsSource(path) ? 4 : 0) - 6 * ReviewDiffWindow.Rank(path)
                + ChangeSize(changed) + (changed is null ? 0 : Math.Min(15, Math.Min(changed.Additions, changed.Deletions)));
            var fileMatch = triggerPaths?.Match(path).HasMatches == true
                || (check is not null && ReviewSelectionSteps.MatchesLanguage(check, path));
            foreach (var unit in await walk.ContextUnitsAsync(path, ct))
            {
                if (options.Kind is not null && unit.Kind != options.Kind)
                    continue;
                var anchor = finding?.File == path && unit.StartLine <= finding.Line && finding.Line <= unit.EndLine;
                var matches = unit.Identifiers.Count(terms.Contains);
                var explicitMatches = unit.Identifiers.Count(exactTerms.Contains);
                var changedLines = edits.Count(line => line >= unit.StartLine && line <= unit.EndLine);
                var linked = related.Contains(path);
                var relevant = anchor || linked || fileMatch || matches > 0 || explicitMatches > 0;
                var score = 8 * Math.Min(10, matches) + 24 * Math.Min(10, explicitMatches)
                    + (fileMatch ? 25 : 0) + (linked ? 16 : 0) + 4 * Math.Min(20, changedLines) + risk;
                candidates.Add((unit, score, anchor, relevant));
            }
        }

        var hasRelevant = candidates.Any(entry => entry.Relevant);
        var hasPathTriggers = check is not null
            && check.Triggers.Globs.Count + check.Triggers.Languages.Count + check.Triggers.Symbols.Count > 0;
        var ranked = candidates.Where(entry => check is null || entry.Relevant || (!hasPathTriggers && !hasRelevant))
            .OrderByDescending(entry => entry.Anchor).ThenByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Unit.Path, StringComparer.Ordinal).ThenBy(entry => entry.Unit.Start);
        var selected = new List<ReviewSelectedUnit>();
        var blocks = new List<string>();
        var remaining = options.BudgetTokens * 4 - (quoted ? ReviewStateTemplate.Untrusted("", 0).Length : 0);
        if (finding?.Hunk is { Length: > 0 } hunk)
            AddBlock("Finding hunk:\n" + hunk);

        foreach (var (unit, score, anchor, _) in ranked)
        {
            if (selected.Count >= options.Top)
                break;

            var shown = unit;
            if (!AddBlock(Block(shown, score)))
            {
                if (!anchor)
                    continue;
                var lo = 1;
                var hi = Math.Min(remaining, unit.End - unit.Start);
                var fit = 0;
                while (lo <= hi)
                {
                    var length = lo + (hi - lo) / 2;
                    var window = WindowAround(unit, finding!.Line, length);
                    if (BlockSize(Block(window, score)) <= remaining)
                    {
                        fit = length;
                        lo = length + 1;
                    }
                    else
                        hi = length - 1;
                }
                if (fit == 0)
                    continue;
                shown = WindowAround(unit, finding!.Line, fit);
                AddBlock(Block(shown, score));
            }
            selected.Add(new(shown.Id, shown.Kind, shown.Name, shown.Path, shown.StartLine, shown.EndLine, shown.Tokens, score, anchor));
        }

        return new(string.Join("\n\n", blocks), selected);

        static string Block(Unit unit, int score) =>
            unit.Header.TrimEnd() + FormattableString.Invariant($" score={score}\n") + unit.Source[unit.Start..unit.End];

        int BlockSize(string block)
        {
            var length = quoted ? JsonSerializer.Serialize(block).Length - 2 : block.Length;
            return length + (blocks.Count == 0 ? 0 : quoted ? 4 : 2);
        }

        bool AddBlock(string block)
        {
            var length = BlockSize(block);
            if (length > remaining)
                return false;
            remaining -= length;
            blocks.Add(block);
            return true;
        }
    }

    private static int ChangeSize(CodeHostChangedFile? file) =>
        file is null ? 0 : (int)Math.Min(30, (long)file.Additions + file.Deletions);

    private static Matcher? MatcherFor(IReadOnlyList<string> globs)
    {
        if (globs.Count == 0)
            return null;
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(globs);
        return matcher;
    }
}
