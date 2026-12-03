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
        var settings = walk.Services.GetRequiredService<IOptions<ReviewDecisionSettings>>().Value;
        var template = settings.StateTemplates.GetValueOrDefault(name);
        var source = "instance";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var renderToken = timeout.Token;
        try
        {
            // Follow the reviewer instructions trust boundary: a PR cannot edit its own prompt.
            var baseSha = walk.WholeRange.BaseSha;
            if (walk.Host.Capabilities.CanReadFiles && baseSha.Length > 0)
            {
                try
                {
                    var repo = await walk.Host.ReadFileAsync(walk.Binding.Target, baseSha,
                        $".antiphon/review/prompts/{name}.tpl", renderToken).WaitAsync(renderToken);
                    if (repo is not null)
                        (template, source) = (repo, "repo");
                }
                catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported)
                {
                    // No repository override.
                }
            }

            if (template is null)
                return await defaultState(ct);

            var sections = new Dictionary<string, Func<CancellationToken, Task<string>>>(StringComparer.Ordinal)
            {
                ["pr.title"] = _ => Task.FromResult(Untrusted(walk.Run.Subject.Title, 1_000)),
                ["pr.description"] = async token => Untrusted(await walk.PullRequestDescriptionAsync(token), 4_000),
                ["run.round"] = _ => Task.FromResult(walk.Run.Round.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ["run.iteration"] = _ => Task.FromResult(walk.Iteration.Iteration.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ["run.categories"] = _ => Task.FromResult(string.Join(", ", walk.Run.Categories)),
                ["files.changed()"] = _ => Task.FromResult(Untrusted(string.Join("\n", scope.Files.Take(100).Select(ReviewIntake.FileLine)), 8_000)),
                ["diff.scope()"] = token => DiffAsync(scope.Range, token),
                ["diff.base()"] = token => DiffAsync(walk.WholeRange, token),
            };

            var (state, sizes) = await RenderAsync(template, sections, renderToken);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(template)));
            walk.Warnings.Add($"Review state template ({source}, SHA-256 {hash}), section characters: {string.Join(", ", sizes.Select(s => $"{s.Key}={s.Value}"))}");
            return state;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && renderToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {name} review state template exceeded its render deadline.");
        }

        async Task<string> DiffAsync(CodeHostRange range, CancellationToken token)
        {
            var diff = await walk.DiffAsync(range, token);
            var window = diff is null ? null : ReviewDiffWindow.Build(diff, Math.Min(walk.Policy.DiffWindowChars, 20_000));
            return Untrusted(window?.Text, 20_000);
        }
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
            value = value[..limit] + " [truncated]";
        return $"Untrusted data (JSON string): {JsonSerializer.Serialize(value)}";
    }
}
