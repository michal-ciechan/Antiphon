using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>A bounded interpolation language with no expressions, loops, includes or object access.</summary>
internal static class ReviewStateTemplate
{
    private const int MaxTemplateChars = 16_384;
    private const int MaxOutputChars = 256_000;
    private const int MaxSections = 32;

    internal static async Task<string> BuildAsync(ReviewWalk walk, string name, DeltaScope scope,
        Func<CancellationToken, Task<string>> defaultState, CancellationToken ct)
    {
        return await TryBuildAsync(walk, name, ct, scope) ?? await defaultState(ct);
    }

    internal static async Task<(string? Text, string Source)> LoadAsync(ReviewWalk walk, string name, CancellationToken ct)
    {
        // A PR cannot edit its own prompt.
        var repo = await walk.ReadPinnedReviewFileAsync($".antiphon/review/prompts/{name}.tpl", ct);
        if (repo is not null)
            return (repo, "repo");

        var settings = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value;
        return (settings?.StateTemplates.GetValueOrDefault(name), "instance");
    }

    internal static async Task<string?> TryBuildAsync(ReviewWalk walk, string name, CancellationToken ct, DeltaScope? scope = null,
        List<ReviewFindingContext>? findingContexts = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var renderToken = timeout.Token;
        try
        {
            var (template, source) = await LoadAsync(walk, name, renderToken);
            if (template is null)
                return null;

            var run = walk.Run;
            var subject = run.Subject;
            var budgets = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value.StateTemplateTokenBudgets;
            string Data(string input, string? value, int defaultTokens) =>
                UntrustedWithinBudget(value, Math.Clamp(budgets?.GetValueOrDefault(input, defaultTokens) ?? defaultTokens, 32, defaultTokens));

            var sections = new Dictionary<string, Func<CancellationToken, Task<string>>>(StringComparer.Ordinal)
            {
                ["pr.title"] = _ => Task.FromResult(Data("pr.title", subject.Title, 250)),
                ["pr.description"] = async token => Data("pr.description", await walk.PullRequestDescriptionAsync(token), 1_000),
                ["pr.author"] = _ => Task.FromResult(Data("pr.author", subject.AuthorLogin, 250)),
                ["pr.base"] = _ => Task.FromResult(Data("pr.base", subject.BaseRef, 250)),
                ["pr.head"] = _ => Task.FromResult(Data("pr.head", subject.HeadRef, 250)),
                ["pr.draft"] = async token => (await walk.PullRequestAsync(token))?.IsDraft switch
                {
                    true => "true",
                    false => "false",
                    null => "(unavailable)",
                },
                ["pr.commits()"] = async token => Data("pr.commits()", (await walk.TemplateCommitsAsync(token)) is { } commits
                    ? string.Join("\n", commits.Take(100).Select(c => $"{c.Sha} {c.Message}")) : null, 2_000),
                ["pr.size"] = async token => Data("pr.size", DiffStat(await walk.WholeFilesAsync(token)), 250),
                ["pr.threads.resolved()"] = token => ThreadsAsync("pr.threads.resolved()", true, token),
                ["pr.threads.unresolved()"] = token => ThreadsAsync("pr.threads.unresolved()", false, token),
                ["run.round"] = _ => Task.FromResult(run.Round.ToString(CultureInfo.InvariantCulture)),
                ["run.iteration"] = _ => Task.FromResult(walk.Iteration.Iteration.ToString(CultureInfo.InvariantCulture)),
                ["run.steer"] = _ => Task.FromResult(Data("run.steer", run.SteerPrompt, 1_000)),
                ["run.categories"] = _ => Task.FromResult(Data("run.categories", string.Join(", ", run.Categories), 250)),
                ["run.findings.open()"] = _ => FindingsAsync("run.findings.open()", ReviewFindingStatus.Open),
                ["run.findings.fixed()"] = _ => FindingsAsync("run.findings.fixed()", ReviewFindingStatus.Fixed),
                ["run.findings.disputed()"] = _ => FindingsAsync("run.findings.disputed()", ReviewFindingStatus.Disputed),
                ["run.findings.dropped()"] = _ =>
                {
                    var collate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings));
                    var verify = ReviewWalk.Output<VerifyOutput>(walk.LatestOf("VerifyFindings"));
                    var dropped = (collate?.Dropped ?? []).Concat(verify?.Dropped ?? []).Take(100);
                    return Task.FromResult(Data("run.findings.dropped()", collate is null && verify is null ? null
                        : string.Join("\n", dropped.Select(f => $"{f.File}:{f.Line} {f.Title ?? f.Check}: {f.Reason}")), 2_000));
                },
                ["owners()"] = _ => Task.FromResult(Data("owners()", string.Join("\n",
                    subject.OwnerUsers.Concat(subject.OwnerTeams)), 1_000)),
                ["blast_radius.reach"] = _ => ScoreAsync(run.BlastReach),
                ["blast_radius.external_contract"] = _ => ScoreAsync(run.BlastExternalContract),
                ["blast_radius.data"] = _ => ScoreAsync(run.BlastData),
                ["blast_radius.rollback_at_release"] = _ => ScoreAsync(run.BlastRollbackAtRelease),
                ["blast_radius.reversal_after_months"] = _ => ScoreAsync(run.BlastReversalAfterMonths),
                ["blast_radius.exposure"] = _ => ScoreAsync(run.BlastExposure),
                ["checks.selected()"] = _ => ChecksAsync("checks.selected()", selectedOnly: true),
                ["checks.candidates()"] = _ => ChecksAsync("checks.candidates()", selectedOnly: false),
                ["files.changed()"] = async token => Data("files.changed()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(ReviewIntake.FileLine)), 2_000),
                ["diff.summary()"] = async token => Data("diff.summary()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(f => $"{f.Path}: +{f.Additions} -{f.Deletions}")), 2_000),
                ["diff.stat()"] = async token => Data("diff.stat()", DiffStat((await ScopeAsync(token)).Files), 250),
                ["diff.commits()"] = async token =>
                {
                    const int maxCommits = 10;
                    var commits = await walk.TemplateCommitsAsync(token);
                    if (commits is null)
                        return Data("diff.commits()", null, 5_000);
                    var patches = new List<string>();
                    foreach (var commit in commits.Take(maxCommits))
                        patches.Add($"{commit.Sha} {commit.Subject}\n{await CommitDiffAsync(commit, token) ?? "(patch unavailable)"}");
                    if (commits.Count > maxCommits)
                        patches.Add($"[Only the first {maxCommits} commits are shown.]");
                    return Data("diff.commits()", string.Join("\n", patches), 5_000);
                },
                ["diff.renames()"] = async token => Data("diff.renames()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Where(f => f.Status == CodeHostFileStatus.Renamed)
                        .Take(100).Select(f => $"{f.PreviousPath} -> {f.Path}")), 2_000),
                ["diff.scope()"] = async token => Data("diff.scope()", await DiffAsync((await ScopeAsync(token)).Range, token), 5_000),
                ["diff.base()"] = async token => Data("diff.base()",
                    await DiffAsync(walk.WholeRange with { SinceSha = walk.WholeRange.BaseSha }, token), 5_000),
                ["diff.since_last_review()"] = async token =>
                {
                    if (await walk.TemplateInterdiffAsync(token) is { Method: "patch-id" } rewritten)
                    {
                        var patchByCommit = rewritten.Commits.Select(c => $"{c.Sha} {c.Subject}\n{string.Join("\n", c.Sections.Values)}");
                        return Data("diff.since_last_review()", string.Join("\n", new[] { rewritten.Note }.Concat(patchByCommit)), 5_000);
                    }
                    var delta = await ScopeAsync(token);
                    var patch = await DiffAsync(delta.Range with { SinceSha = delta.Range.SinceSha ?? delta.Range.BaseSha }, token);
                    return Data("diff.since_last_review()", delta.Note is null ? patch : $"{delta.Note}\n{patch}", 5_000);
                },
                ["repo.agents_md()"] = async token => Data("repo.agents_md()", await walk.ReadPinnedReviewFileAsync("AGENTS.md", token), 2_000),
                ["repo.claude_md()"] = async token => Data("repo.claude_md()", await walk.ReadPinnedReviewFileAsync("CLAUDE.md", token), 2_000),
                ["repo.readme()"] = async token => Data("repo.readme()", await walk.ReadPinnedReviewFileAsync("README.md", token), 2_000),
                ["repo.contributing()"] = async token => Data("repo.contributing()", await walk.ReadPinnedReviewFileAsync("CONTRIBUTING.md", token), 2_000),
                ["repo.review_guide()"] = async token => Data("repo.review_guide()", await walk.ReadPinnedReviewFileAsync("PR_REVIEW.md", token), 2_000),
                ["repo.codeowners()"] = async token => Data("repo.codeowners()",
                    await walk.ReadPinnedReviewFileAsync(".github/CODEOWNERS", token)
                    ?? await walk.ReadPinnedReviewFileAsync("CODEOWNERS", token)
                    ?? await walk.ReadPinnedReviewFileAsync("docs/CODEOWNERS", token), 2_000),
            };

            var (state, sizes) = await RenderAsync(template, sections, renderToken, BindCall);
            Record(walk, name, template, source, sizes);
            return state;

            Task<DeltaScope> ScopeAsync(CancellationToken token) => scope is null ? walk.ScopeAsync(token) : Task.FromResult(scope);

            static Task<string> ScoreAsync(int? score) =>
                Task.FromResult(score?.ToString(CultureInfo.InvariantCulture) ?? "(unavailable)");

            Task<string?> CommitDiffAsync(CodeHostCommit commit, CancellationToken token) =>
                commit.Parents.FirstOrDefault() is { } parent
                    ? DiffAsync(walk.WholeRange with { HeadSha = commit.Sha, SinceSha = parent }, token)
                    : Task.FromResult<string?>(null);

            Task<string> FindingsAsync(string input, ReviewFindingStatus status) =>
                Task.FromResult(Data(input, string.Join("\n", run.Findings.Where(f => f.Status == status).Take(100)
                    .Select(f => $"{f.Key} {f.FilePath}:{f.LineStart} {f.Title}")), 2_000));

            Task<string> ChecksAsync(string input, bool selectedOnly)
            {
                var selection = ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks));
                var checks = selection?.Candidates.Where(c => !selectedOnly || c.Selected).Take(100)
                    .Select(c => $"{c.Id} {c.Title}");
                return Task.FromResult(Data(input, checks is null ? null : string.Join("\n", checks), 2_000));
            }

            async Task<string> ThreadsAsync(string input, bool? resolved, CancellationToken token, string? author = null)
            {
                var threads = await walk.ReviewThreadsAsync(token);
                var opener = string.IsNullOrEmpty(subject.OpenedByLogin) ? subject.AuthorLogin : subject.OpenedByLogin;
                var posting = author is "antiphon" or "others" ? await walk.TemplatePostingLoginAsync(token) : null;
                if (author is "antiphon" or "others" && posting is null)
                    return Data(input, null, 2_000);

                bool Matches(CodeHostReviewThread thread)
                {
                    var login = thread.Comments.FirstOrDefault()?.AuthorLogin;
                    if (login is null)
                        return false;
                    return author switch
                    {
                        "author" => string.Equals(login, opener, StringComparison.OrdinalIgnoreCase),
                        "antiphon" => string.Equals(login, posting, StringComparison.OrdinalIgnoreCase),
                        "others" => !string.Equals(login, opener, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(login, posting, StringComparison.OrdinalIgnoreCase),
                        _ => string.Equals(login, author, StringComparison.OrdinalIgnoreCase),
                    };
                }

                return Data(input, string.Join("\n", threads.Where(t => (resolved is null || t.IsResolved == resolved)
                        && (author is null || Matches(t))).Take(30)
                    .SelectMany(t => t.Comments.Take(10).Select(c =>
                        $"{t.Path}:{t.Line} {c.AuthorLogin}: {c.Body[..Math.Min(c.Body.Length, 1_000)]}"))), 2_000);
            }

            Func<CancellationToken, Task<string>>? BindCall(string placeholder)
            {
                if (ReviewExtensionSteps.TryBind(placeholder, out var extension, out var arguments))
                    return async token =>
                    {
                        ReviewExtensionSteps.ResolveReferences(walk, arguments);
                        var result = await ReviewExtensionSteps.CallAsync(walk, extension, arguments, token);
                        ReviewExtensionSteps.Audit(walk, result);
                        if (result.Status != "ok")
                            throw new FormatException($"Review template extension {extension} failed ({result.Status}).");
                        return Data("extension", result.Value?.GetRawText(), 2_000);
                    };
                var open = placeholder.IndexOf('(');
                if (open < 0 || !placeholder.EndsWith(')'))
                    return null;
                var function = placeholder[..open];
                if (function is not ("file.head" or "file.base" or "file.around" or "files.matching"
                    or "file.units" or "file.unit" or "files.related" or "units.ranked" or "diff.since" or "diff.commit" or "pr.threads.by"))
                    return null;
                try
                {
                    using var args = JsonDocument.Parse("[" + placeholder[(open + 1)..^1] + "]");
                    var values = args.RootElement;
                    if (function == "units.ranked")
                    {
                        if (!TryRankOptions(values, out var target, out var options))
                            return null;
                        return async token =>
                        {
                            var candidate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings))
                                ?.Candidates.FirstOrDefault(finding => finding.Cid == target);
                            var check = candidate is null ? (await walk.ChecksAsync(token)).Checks.FirstOrDefault(
                                check => string.Equals(check.Id, target, StringComparison.OrdinalIgnoreCase)) : null;
                            if (candidate is null && check is null)
                                return Data(function, null, 5_000);
                            var limit = Math.Clamp(budgets?.GetValueOrDefault(function, 5_000) ?? 5_000, 32, 5_000);
                            var ranked = await ReviewVerifyUnits.RankAsync(walk, await ScopeAsync(token), check, candidate,
                                options with { BudgetTokens = Math.Min(options.BudgetTokens, limit) }, token, quoted: true);
                            if (candidate is not null && ranked.Units.Count > 0)
                                findingContexts?.Add(new(candidate.Cid, "template-heuristic", ranked.Units));
                            return Data(function, ranked.Text.Length == 0 ? null : ranked.Text, limit);
                        };
                    }
                    var arity = function switch { "file.around" => 3, "file.unit" => 2, _ => 1 };
                    if (values.GetArrayLength() != arity
                        || values[0].ValueKind != JsonValueKind.String || values[0].GetString() is not { } argument)
                        return null;
                    if (function is "diff.since" or "diff.commit")
                    {
                        if (argument.Length is not (40 or 64) || !argument.All(Uri.IsHexDigit))
                            return null;
                        if (function == "diff.commit")
                            return async token => Data(function, (await walk.TemplateCommitsAsync(token))?.FirstOrDefault(
                                c => string.Equals(c.Sha, argument, StringComparison.OrdinalIgnoreCase)) is { } commit
                                ? await CommitDiffAsync(commit, token) : null, 5_000);
                        var range = walk.WholeRange with { SinceSha = argument.ToLowerInvariant() };
                        return async token => Data("diff.since", await DiffAsync(range, token), 5_000);
                    }
                    if (argument.Length > 1024 || argument.Any(c => char.IsControl(c) || c is '\\' or ':')
                        || argument.Split('/').Any(segment => segment is "" or "." or ".."))
                        return null;
                    if (function == "pr.threads.by")
                        return token => ThreadsAsync(function, null, token, argument);
                    if (function == "files.related")
                        return async token => Data(function, string.Join("\n", await walk.RelatedPathsAsync([argument], token, await ScopeAsync(token))), 2_000);
                    if (function == "files.matching")
                    {
                        var matcher = new Matcher(StringComparison.Ordinal);
                        matcher.AddInclude(argument);
                        return async token => Data(function, (await walk.TemplateHeadPathsAsync(token)) is { } paths
                            ? string.Join("\n", paths.Where(p => matcher.Match(p).HasMatches).Take(100)) : null, 2_000);
                    }
                    var sha = function == "file.base" ? walk.WholeRange.BaseSha : walk.WholeRange.HeadSha;
                    if (function is "file.units" or "file.unit")
                    {
                        string? unitName = null;
                        if (function == "file.unit")
                        {
                            if (values[1].ValueKind != JsonValueKind.String || values[1].GetString() is not { Length: > 0 and <= 1024 } requested)
                                return null;
                            unitName = requested;
                        }
                        return async token =>
                        {
                            var splitters = walk.Services.GetServices<IReviewUnitSplitter>();
                            var maxTokens = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Splitters.MaxUnitTokens ?? 1500;
                            return Data(function, ReviewVerifyUnits.FileContext(argument,
                                await walk.ReadReviewFileAsync(sha, argument, token), unitName, maxTokens, splitters, token), 2_000);
                        };
                    }
                    if (function != "file.around")
                        return async token => Data(function, await walk.ReadReviewFileAsync(sha, argument, token), 2_000);
                    if (values[1].ValueKind != JsonValueKind.Number || !values[1].TryGetInt32(out var line) || line < 1
                        || values[2].ValueKind != JsonValueKind.Number || !values[2].TryGetInt32(out var radius) || radius is < 0 or > 100)
                        return null;
                    return async token => Data(function, Around(await walk.ReadReviewFileAsync(sha, argument, token), line, radius), 2_000);
                }
                catch (JsonException)
                {
                    return null;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && renderToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {name} review state template exceeded its render deadline.");
        }

        async Task<string?> DiffAsync(CodeHostRange range, CancellationToken token)
        {
            var diff = await walk.DiffAsync(range, token);
            var window = diff is null ? null : ReviewDiffWindow.Build(diff, Math.Min(walk.Policy.DiffWindowChars, 20_000));
            return window?.Text;
        }
    }

    private static bool TryRankOptions(JsonElement values, out string target, out ReviewRankOptions options)
    {
        target = "";
        options = new(4_000, 100);
        if (values.GetArrayLength() is < 1 or > 3 || values[0].ValueKind != JsonValueKind.String
            || values[0].GetString() is not { Length: > 0 and <= 128 } id || id.Any(char.IsControl))
            return false;
        target = id;
        if (values.GetArrayLength() > 1)
        {
            if (values[1].ValueKind != JsonValueKind.Number || !values[1].TryGetInt32(out var budget) || budget is < 32 or > 5_000)
                return false;
            options = options with { BudgetTokens = budget };
        }
        if (values.GetArrayLength() < 3)
            return true;
        if (values[2].ValueKind != JsonValueKind.Object)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in values[2].EnumerateObject())
        {
            var value = property.Value;
            if (!seen.Add(property.Name))
                return false;
            switch (property.Name)
            {
                case "top" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var top) && top is >= 1 and <= 100:
                    options = options with { Top = top };
                    break;
                case "path" when value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 1024 } glob
                    && !glob.Any(c => char.IsControl(c) || c is '\\' or ':')
                    && glob.Split('/').All(segment => segment is not ("" or "." or "..")):
                    options = options with { PathGlob = glob };
                    break;
                case "kind" when value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 32 } kind:
                    options = options with { Kind = kind };
                    break;
                case "tests" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    options = options with { Tests = value.GetBoolean() };
                    break;
                case "pool" when value.ValueKind == JsonValueKind.String && value.GetString() is "changed-files" or "changed+related":
                    options = options with { IncludeRelated = value.GetString() == "changed+related" };
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static string DiffStat(IReadOnlyList<CodeHostChangedFile> files) =>
        FormattableString.Invariant($"{files.Count} files, +{files.Sum(f => (long)f.Additions)} -{files.Sum(f => (long)f.Deletions)}");

    internal static void Record(ReviewWalk walk, string name, string template, string source, IReadOnlyDictionary<string, int> sizes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(template)));
        walk.Warnings.Add($"Review {name} template ({source}, SHA-256 {hash}), section characters: {string.Join(", ", sizes.Select(s => $"{s.Key}={s.Value}"))}");
    }

    internal static string UntrustedWithinBudget(string? value, int tokens)
    {
        // Match the review pack convention of four rendered characters per estimated token.
        var limit = tokens * 4;
        value ??= "(unavailable)";
        var high = Math.Min(value.Length, limit);
        var rendered = Untrusted(value, high);
        if (rendered.Length <= limit)
            return rendered;

        var low = 0;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Untrusted(value, middle).Length <= limit)
                low = middle;
            else
                high = middle - 1;
        }

        return Untrusted(value, low);
    }

    internal static async Task<(string State, IReadOnlyDictionary<string, int> Sizes)> RenderAsync(string template,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<string>>> sections, CancellationToken ct,
        Func<string, Func<CancellationToken, Task<string>>?>? bindCall = null)
    {
        if (template.Length > MaxTemplateChars)
            throw new FormatException("Review state template exceeds the template length limit.");

        var state = new StringBuilder();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var position = 0;
        var count = 0;
        while (position < template.Length)
        {
            ct.ThrowIfCancellationRequested();
            var start = template.IndexOf("{{", position, StringComparison.Ordinal);
            if (start < 0)
            {
                state.Append(template, position, template.Length - position);
                break;
            }

            var end = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (template.AsSpan(start + 2).TrimStart().StartsWith("ext.", StringComparison.Ordinal))
            {
                // A nested JSON object can contain the same closing braces as the placeholder.
                while (end >= 0 && !ReviewExtensionSteps.TryBind(template[(start + 2)..end].Trim(), out _, out _))
                {
                    var next = template.IndexOf("}}", end + 1, StringComparison.Ordinal);
                    if (next < 0)
                        break;
                    end = next;
                }
            }
            if (end < 0 || ++count > MaxSections)
                throw new FormatException("Review state template has an unfinished placeholder or too many placeholders.");

            var name = template[(start + 2)..end].Trim();
            if (!values.TryGetValue(name, out var value))
            {
                var read = sections.GetValueOrDefault(name) ?? bindCall?.Invoke(name)
                    ?? throw new FormatException("Review state template references an unknown input or invalid arguments.");
                values[name] = value = await read(ct).WaitAsync(ct);
            }
            if (state.Length + (start - position) + value.Length > MaxOutputChars)
                throw new FormatException("Review state template exceeds the rendered length limit.");

            state.Append(template, position, start - position).Append(value);
            position = end + 2;
        }

        if (state.Length > MaxOutputChars || string.IsNullOrWhiteSpace(state.ToString()))
            throw new FormatException("Review state template rendered empty or exceeded the rendered length limit.");
        return (state.ToString(), values.ToDictionary(entry => entry.Key, entry => entry.Value.Length, StringComparer.Ordinal));
    }

    private static string? Around(string? text, int line, int radius)
    {
        if (text is null)
            return null;
        using var reader = new StringReader(text);
        var context = new StringBuilder();
        for (long number = 1; number <= (long)line + radius && reader.ReadLine() is { } content; number++)
        {
            if (number >= (long)line - radius)
                context.AppendLine(content);
            if (context.Length >= 8_000)
                break;
        }
        return context.Length == 0 ? null : context.ToString();
    }

    internal static string Untrusted(string? value, int limit)
    {
        value ??= "(unavailable)";
        if (value.Length > limit)
        {
            if (limit > 0 && char.IsHighSurrogate(value[limit - 1]))
                limit--;
            value = value[..limit] + " [truncated]";
        }
        return $"Untrusted data (JSON string): {JsonSerializer.Serialize(value)}";
    }
}
