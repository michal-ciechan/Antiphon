using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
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

    internal static async Task<string?> TryBuildAsync(ReviewWalk walk, string name, CancellationToken ct, DeltaScope? scope = null)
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
                ["pr.threads.resolved()"] = token => ThreadsAsync("pr.threads.resolved()", true, token),
                ["pr.threads.unresolved()"] = token => ThreadsAsync("pr.threads.unresolved()", false, token),
                ["run.round"] = _ => Task.FromResult(run.Round.ToString(CultureInfo.InvariantCulture)),
                ["run.iteration"] = _ => Task.FromResult(walk.Iteration.Iteration.ToString(CultureInfo.InvariantCulture)),
                ["run.steer"] = _ => Task.FromResult(Data("run.steer", run.SteerPrompt, 1_000)),
                ["run.categories"] = _ => Task.FromResult(Data("run.categories", string.Join(", ", run.Categories), 250)),
                ["run.findings.open()"] = _ => FindingsAsync("run.findings.open()", ReviewFindingStatus.Open),
                ["run.findings.fixed()"] = _ => FindingsAsync("run.findings.fixed()", ReviewFindingStatus.Fixed),
                ["run.findings.disputed()"] = _ => FindingsAsync("run.findings.disputed()", ReviewFindingStatus.Disputed),
                ["checks.selected()"] = _ => ChecksAsync("checks.selected()", selectedOnly: true),
                ["checks.candidates()"] = _ => ChecksAsync("checks.candidates()", selectedOnly: false),
                ["files.changed()"] = async token => Data("files.changed()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(ReviewIntake.FileLine)), 2_000),
                ["diff.summary()"] = async token => Data("diff.summary()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(f => $"{f.Path}: +{f.Additions} -{f.Deletions}")), 2_000),
                ["diff.renames()"] = async token => Data("diff.renames()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Where(f => f.Status == CodeHostFileStatus.Renamed)
                        .Take(100).Select(f => $"{f.PreviousPath} -> {f.Path}")), 2_000),
                ["diff.scope()"] = async token => Data("diff.scope()", await DiffAsync((await ScopeAsync(token)).Range, token), 5_000),
                ["diff.base()"] = async token => Data("diff.base()",
                    await DiffAsync(walk.WholeRange with { SinceSha = walk.WholeRange.BaseSha }, token), 5_000),
                ["diff.since_last_review()"] = async token =>
                {
                    var delta = await ScopeAsync(token);
                    var patch = await DiffAsync(delta.Range with { SinceSha = delta.Range.SinceSha ?? delta.Range.BaseSha }, token);
                    return Data("diff.since_last_review()", delta.Note is null ? patch : $"{delta.Note}\n{patch}", 5_000);
                },
                ["repo.agents_md()"] = async token => Data("repo.agents_md()", await walk.ReadPinnedReviewFileAsync("AGENTS.md", token), 2_000),
                ["repo.claude_md()"] = async token => Data("repo.claude_md()", await walk.ReadPinnedReviewFileAsync("CLAUDE.md", token), 2_000),
                ["repo.readme()"] = async token => Data("repo.readme()", await walk.ReadPinnedReviewFileAsync("README.md", token), 2_000),
                ["repo.contributing()"] = async token => Data("repo.contributing()", await walk.ReadPinnedReviewFileAsync("CONTRIBUTING.md", token), 2_000),
            };

            var (state, sizes) = await RenderAsync(template, sections, renderToken, BindCall);
            Record(walk, name, template, source, sizes);
            return state;

            Task<DeltaScope> ScopeAsync(CancellationToken token) => scope is null ? walk.ScopeAsync(token) : Task.FromResult(scope);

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

            async Task<string> ThreadsAsync(string input, bool resolved, CancellationToken token)
            {
                var threads = await walk.ReviewThreadsAsync(token);
                return Data(input, string.Join("\n", threads.Where(t => t.IsResolved == resolved).Take(30)
                    .SelectMany(t => t.Comments.Take(10).Select(c =>
                        $"{t.Path}:{t.Line} {c.AuthorLogin}: {c.Body[..Math.Min(c.Body.Length, 1_000)]}"))), 2_000);
            }

            Func<CancellationToken, Task<string>>? BindCall(string placeholder)
            {
                var open = placeholder.IndexOf('(');
                if (open < 0 || !placeholder.EndsWith(')'))
                    return null;
                var function = placeholder[..open];
                if (function is not ("file.head" or "file.base" or "file.around" or "diff.since"))
                    return null;
                try
                {
                    using var args = JsonDocument.Parse("[" + placeholder[(open + 1)..^1] + "]");
                    var values = args.RootElement;
                    if (values.GetArrayLength() != (function == "file.around" ? 3 : 1)
                        || values[0].ValueKind != JsonValueKind.String || values[0].GetString() is not { } argument)
                        return null;
                    if (function == "diff.since")
                    {
                        if (argument.Length is not (40 or 64) || !argument.All(Uri.IsHexDigit))
                            return null;
                        var range = walk.WholeRange with { SinceSha = argument.ToLowerInvariant() };
                        return async token => Data("diff.since", await DiffAsync(range, token), 5_000);
                    }
                    if (argument.Length > 1024 || argument.Any(c => char.IsControl(c) || c is '\\' or ':')
                        || argument.Split('/').Any(segment => segment is "" or "." or ".."))
                        return null;
                    var sha = function == "file.base" ? walk.WholeRange.BaseSha : walk.WholeRange.HeadSha;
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
