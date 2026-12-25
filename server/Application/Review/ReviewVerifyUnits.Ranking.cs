using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review;

internal sealed record ReviewRankOptions(int BudgetTokens, int Top, string? PathGlob = null,
    string? Kind = null, bool? Tests = null, bool IncludeRelated = true);

/// <summary>Verify scorer settings for one template ranking. Null keeps today's heuristic and makes no decision call.</summary>
internal sealed record ReviewRankScoring(
    ReviewContextScorerSettings[] Scorers,
    DecisionChain? Decisions,
    CancellationToken CallerCancellationToken)
{
    /// <summary>Linked to <see cref="CallerCancellationToken"/> and cancelled when the section's render wait ends.</summary>
    internal CancellationTokenSource? SectionStop { get; init; }

    /// <summary>Marks the decision in flight so the render wait can cancel <see cref="SectionStop"/>.</summary>
    internal Action? ArmSectionStop { get; init; }

    /// <summary>The abandoned decision task disposes <see cref="SectionStop"/> when that task completes.</summary>
    internal bool AbandonOwnsSectionStop { get; set; }

    /// <summary>Disposes <see cref="SectionStop"/> under its owner gate. Null disposes the source directly.</summary>
    internal Action? DisposeSection { get; init; }
}

internal sealed record ReviewRankedContext(string Text, IReadOnlyList<ReviewSelectedUnit> Units)
{
    public string Scorer { get; init; } = "template-heuristic";
    public string? Fallback { get; init; }
    public int? UnscoredUnits { get; init; }
    public NodeUsage? Usage { get; init; }
}

internal static partial class ReviewVerifyUnits
{
    internal static async Task<ReviewRankedContext> RankAsync(ReviewWalk walk, DeltaScope scope,
        ReviewCheck? check, FindingCandidate? finding, ReviewRankOptions options, CancellationToken ct, bool quoted = false,
        ReviewRankScoring? scoring = null)
    {
        var sections = ReviewDiffAnchors.Sections(await walk.DiffAsync(scope, ct));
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

        var model = await ScoreCandidates(candidates, finding, scoring);
        var modelScores = model.Scores;
        var hasRelevant = candidates.Any(entry => entry.Relevant);
        var hasPathTriggers = check is not null
            && check.Triggers.Globs.Count + check.Triggers.Languages.Count + check.Triggers.Symbols.Count > 0;
        var ranked = candidates.Where(entry => check is null || entry.Relevant || (!hasPathTriggers && !hasRelevant))
            .OrderByDescending(entry => entry.Anchor)
            .ThenBy(entry => modelScores is not null && !modelScores.ContainsKey(entry.Unit))
            .ThenByDescending(entry => ShownScore(entry))
            .ThenBy(entry => entry.Unit.Path, StringComparer.Ordinal).ThenBy(entry => entry.Unit.Start);
        var selected = new List<ReviewSelectedUnit>();
        var blocks = new List<string>();
        var remaining = options.BudgetTokens * 4 - (quoted ? ReviewStateTemplate.Untrusted("", 0).Length : 0);
        if (finding?.Hunk is { Length: > 0 } hunk)
            AddBlock("Finding hunk:\n" + hunk);

        foreach (var (unit, heuristic, anchor, _) in ranked)
        {
            if (selected.Count >= options.Top)
                break;

            var score = ShownScore((unit, heuristic, anchor, false));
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
            selected.Add(new(shown.Id, shown.Kind, shown.Name, shown.Path, shown.StartLine, shown.EndLine, shown.Tokens, score, anchor)
            {
                Unscored = modelScores is not null && !modelScores.ContainsKey(unit) ? true : null,
            });
        }

        return new(string.Join("\n\n", blocks), selected)
        {
            Scorer = model.Scorer,
            Fallback = model.Fallback,
            UnscoredUnits = model.UnscoredUnits,
            Usage = model.Usage,
        };

        int ShownScore((Unit Unit, int Score, bool Anchor, bool Relevant) entry) =>
            modelScores is not null && modelScores.TryGetValue(entry.Unit, out var scored) ? scored : entry.Score;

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

    private readonly record struct TemplateRank(
        IReadOnlyDictionary<Unit, int>? Scores, string Scorer, string? Fallback, int? UnscoredUnits, NodeUsage? Usage);

    /// <summary>
    /// Asks <paramref name="scoring"/> in scorer order for a collated finding. An empty list, or a list with no decision-model
    /// entry, is the template heuristic and makes no decision call. A heuristic entry ends the chain. File filters have already
    /// dropped units that are not in <paramref name="candidates"/>.
    /// </summary>
    private static async Task<TemplateRank> ScoreCandidates(
        List<(Unit Unit, int Score, bool Anchor, bool Relevant)> candidates, FindingCandidate? finding, ReviewRankScoring? scoring)
    {
        var heuristic = new TemplateRank(null, "template-heuristic", null, null, null);
        if (scoring is null || finding is null)
            return heuristic;
        if (scoring.Scorers.Length == 0)
            return heuristic;
        if (!scoring.Scorers.Any(entry => entry.Kind == ReviewContextScorerKind.DecisionModel))
            return heuristic;

        var abandoned = new List<string>();
        var forgotten = new List<Task>();
        NodeUsage? usage = null;
        try
        {
            foreach (var scorer in scoring.Scorers)
            {
                if (scorer.Kind != ReviewContextScorerKind.DecisionModel)
                    break;

                var name = $"decision-model:{scorer.Chain}";
                if (scoring.Decisions is null)
                {
                    abandoned.Add($"{name} skipped: no decision chain is registered");
                    continue;
                }

                var decisionToken = scoring.SectionStop?.Token ?? scoring.CallerCancellationToken;
                scoring.ArmSectionStop?.Invoke();
                var pending = ScoreAsync(scoring.Decisions, scorer, finding,
                    candidates.Select(entry => entry.Unit).ToArray(), booked: null, ct: decisionToken);
                ScoreOutcome outcome;
                try
                {
                    outcome = scoring.SectionStop is null ? await pending : await pending.WaitAsync(decisionToken);
                }
                catch (OperationCanceledException) when (scoring.SectionStop is { IsCancellationRequested: true } section
                    && !scoring.CallerCancellationToken.IsCancellationRequested)
                {
                    // Cancel first. Dispose only after the decision task completes, so a provider that has not
                    // registered yet still sees a live cancelled token and a later caller cancel still reaches it.
                    section.Cancel();
                    forgotten.Add(pending);
                    abandoned.Add($"{name} abandoned: render deadline");
                    continue;
                }
                catch (OperationCanceledException)
                {
                    forgotten.Add(pending);
                    throw;
                }

                usage = NodeUsage.Add(usage, outcome.Usage);
                if (outcome.Scores is null)
                {
                    abandoned.Add($"{name} abandoned: {outcome.Reason}");
                    continue;
                }

                var partial = outcome.Reason is null ? null : $"{name} {outcome.Reason}";
                var text = string.Join("; ", partial is null ? abandoned : abandoned.Append(partial));
                return new(outcome.Scores, name, text.Length == 0 ? null : text,
                    outcome.Unscored == 0 ? null : outcome.Unscored, usage);
            }

            var fallback = string.Join("; ", abandoned);
            return new(null, "template-heuristic", fallback.Length == 0 ? null : fallback, null, usage);
        }
        finally
        {
            if (forgotten.Count > 0)
            {
                scoring.AbandonOwnsSectionStop = true;
                ForgetAbandoned(forgotten.Count == 1 ? forgotten[0] : Task.WhenAll(forgotten), scoring.SectionStop, scoring.DisposeSection);
            }
        }
    }

    private static void ForgetAbandoned(Task task, CancellationTokenSource? section, Action? dispose)
    {
        void Release()
        {
            if (dispose is not null)
                dispose();
            else
                section?.Dispose();
        }

        if (task.IsCompleted)
        {
            if (task.IsFaulted)
                _ = task.Exception;
            Release();
            return;
        }

        _ = task.ContinueWith(finished =>
        {
            if (finished.IsFaulted)
                _ = finished.Exception;
            Release();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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
