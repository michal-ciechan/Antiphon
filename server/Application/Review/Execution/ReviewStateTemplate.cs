using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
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
                ["run.round"] = _ => Task.FromResult(run.Round.ToString(CultureInfo.InvariantCulture)),
                ["run.iteration"] = _ => Task.FromResult(walk.Iteration.Iteration.ToString(CultureInfo.InvariantCulture)),
                ["run.steer"] = _ => Task.FromResult(Data("run.steer", run.SteerPrompt, 1_000)),
                ["run.categories"] = _ => Task.FromResult(Data("run.categories", string.Join(", ", run.Categories), 250)),
                ["files.changed()"] = async token => Data("files.changed()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(ReviewIntake.FileLine)), 2_000),
                ["diff.summary()"] = async token => Data("diff.summary()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(f => $"{f.Path}: +{f.Additions} -{f.Deletions}")), 2_000),
                ["diff.renames()"] = async token => Data("diff.renames()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Where(f => f.Status == CodeHostFileStatus.Renamed)
                        .Take(100).Select(f => $"{f.PreviousPath} -> {f.Path}")), 2_000),
                ["diff.scope()"] = async token => Data("diff.scope()", await DiffAsync((await ScopeAsync(token)).Range, token), 5_000),
                ["diff.base()"] = async token => Data("diff.base()", await DiffAsync(walk.WholeRange, token), 5_000),
                ["repo.agents_md()"] = async token => Data("repo.agents_md()", await walk.ReadPinnedReviewFileAsync("AGENTS.md", token), 2_000),
                ["repo.claude_md()"] = async token => Data("repo.claude_md()", await walk.ReadPinnedReviewFileAsync("CLAUDE.md", token), 2_000),
                ["repo.readme()"] = async token => Data("repo.readme()", await walk.ReadPinnedReviewFileAsync("README.md", token), 2_000),
                ["repo.contributing()"] = async token => Data("repo.contributing()", await walk.ReadPinnedReviewFileAsync("CONTRIBUTING.md", token), 2_000),
            };

            var (state, sizes) = await RenderAsync(template, sections, renderToken);
            Record(walk, name, template, source, sizes);
            return state;

            Task<DeltaScope> ScopeAsync(CancellationToken token) => scope is null ? walk.ScopeAsync(token) : Task.FromResult(scope);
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
        IReadOnlyDictionary<string, Func<CancellationToken, Task<string>>> sections, CancellationToken ct)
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
            if (!sections.TryGetValue(name, out var read))
                throw new FormatException("Review state template references an unknown input.");
            if (!values.TryGetValue(name, out var value))
                values[name] = value = await read(ct).WaitAsync(ct);
            if (state.Length + (start - position) + value.Length > MaxOutputChars)
                throw new FormatException("Review state template exceeds the rendered length limit.");

            state.Append(template, position, start - position).Append(value);
            position = end + 2;
        }

        if (state.Length > MaxOutputChars || string.IsNullOrWhiteSpace(state.ToString()))
            throw new FormatException("Review state template rendered empty or exceeded the rendered length limit.");
        return (state.ToString(), values.ToDictionary(entry => entry.Key, entry => entry.Value.Length, StringComparer.Ordinal));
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
