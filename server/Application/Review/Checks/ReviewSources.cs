using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Checks;

/// <summary>A source resolved for a run: the binding to read it through, the commit read, and whether that commit was pinned.</summary>
public sealed record ResolvedReviewSource(ReviewSourceSettings Source, CodeHostBinding Binding, string Sha, bool Pinned)
{
    public string Label => $"{Source.Name}@{(Sha.Length > 12 ? Sha[..12] : Sha)}{(Pinned ? "" : " (floating " + Source.Ref + ")")}";
}

/// <summary>
/// GitHub #67: pinned external sources of checks and reviewer instructions (<c>Review:Sources</c>): a repo, a path, and a
/// commit. A <c>Sha</c> pins the source, so a run is reproducible and moving it is an explicit config change; a <c>Ref</c>
/// alone floats and is resolved to a commit for each run, which the select summary shows. Mode <c>checks</c> reads every
/// <c>*.md</c> under the path as a check file (a layer between the seeds and the instance checks); mode <c>instructions</c>
/// reads one Markdown file into the reviewer instructions layer (#72), before the instance file. Mode <c>watch</c> (#119)
/// is read by neither: the watcher tracks its pin, and the instance keeps the checks and instructions converted from it.
/// </summary>
public static class ReviewSources
{
    public const string ChecksMode = ReviewSourceSettings.ChecksMode;
    public const string InstructionsMode = ReviewSourceSettings.InstructionsMode;

    /// <summary>GitHub #119: a watched source that feeds nothing into reviews: neither loader reads it.</summary>
    public const string WatchMode = ReviewSourceSettings.WatchMode;
    public const string SourcePrefix = "source:";

    public static async Task<ResolvedReviewSource?> ResolveAsync(CodeHostRouter router, ReviewSourceSettings source, List<string> problems,
        CancellationToken ct, IReadOnlyDictionary<string, string>? pins = null)
    {
        if (string.IsNullOrWhiteSpace(source.Repo) || string.IsNullOrWhiteSpace(source.Name))
        {
            problems.Add("A Review:Sources entry needs a name and a repo.");
            return null;
        }

        try
        {
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
            {
                problems.Add($"Source {source.Name}: the code host for {source.Repo} cannot read files.");
                return null;
            }

            // GitHub #68: an accepted upstream commit moves the effective pin.
            if (!string.IsNullOrWhiteSpace(source.Sha))
                return new ResolvedReviewSource(source, binding, pins?.GetValueOrDefault(source.Name) ?? source.Sha.Trim(), true);
            if (string.IsNullOrWhiteSpace(source.Ref))
            {
                problems.Add($"Source {source.Name}: set Sha (a pin) or Ref.");
                return null;
            }

            var reference = source.Ref.Trim();
            if (await CommitAtAsync(binding, reference, ct) is { } commit)
                return new ResolvedReviewSource(source, binding, commit, false);
            // GitHub #177 follow-up: never stamp a branch name as the commit without saying so; the files are still read at the ref.
            problems.Add($"Source {source.Name}: the code host did not resolve Ref {reference} to a commit; it is read and stamped at the ref.");
            return new ResolvedReviewSource(source, binding, reference, false);
        }
        catch (CodeHostException ex)
        {
            problems.Add($"Source {source.Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// GitHub #177 follow-up: the commit <paramref name="reference"/> is at now, from the code host's compare of the ref with itself (the
    /// lookup a floating source already ran); null when the host named no commit. A ref that already is a commit id is that commit.
    /// </summary>
    public static async Task<string?> CommitAtAsync(CodeHostBinding binding, string reference, CancellationToken ct) =>
        CommitOf(await binding.Host.CompareAsync(binding.Target, reference, reference, ct), reference);

    /// <summary>
    /// GitHub #177 follow-up: the commit a compare of <paramref name="reference"/> with itself names. For <c>ref...ref</c> the compared-to
    /// commit, the merge base and the base commit are all the ref's tip, but a host may echo the ref back for one of them (GitHub's compare
    /// lists no commits there, so its head was the branch name): the first that is not the ref itself is the commit. Null when every one
    /// is the ref (or empty) and the ref does not look like a commit id.
    /// </summary>
    public static string? CommitOf(CodeHostComparison comparison, string reference)
    {
        var commit = new[] { comparison.ToSha, comparison.MergeBaseSha, comparison.FromSha }
            .Select(s => s?.Trim()).FirstOrDefault(s => !string.IsNullOrEmpty(s) && !string.Equals(s, reference, StringComparison.Ordinal));
        return commit ?? (IsCommitId(reference) ? reference : null);
    }

    /// <summary>A full or abbreviated hex commit id (7 to 64 characters).</summary>
    public static bool IsCommitId(string? value) =>
        value is { Length: >= 7 and <= 64 } && value.All(char.IsAsciiHexDigit);

    public static async Task<List<ReviewCheck>> LoadChecksAsync(CodeHostRouter router, IEnumerable<ReviewSourceSettings> sources, List<string> problems,
        Func<ReviewCheckParseResult, List<string>, ReviewCheck?> add, CancellationToken ct, IReadOnlyDictionary<string, string>? pins = null)
    {
        var checks = new List<ReviewCheck>();
        foreach (var source in sources.Where(s => string.Equals(s.Mode, ChecksMode, StringComparison.OrdinalIgnoreCase)))
        {
            var required = pins is ReviewActivationPinMap map && map.Source == source.Name;
            if (await ResolveAsync(router, source, problems, ct, pins) is not { } resolved)
            {
                if (required)
                    throw new InvalidOperationException("The pinned source could not be read for the activation eval.");
                continue;
            }
            var root = (source.Path ?? "").Trim().Trim('/');
            try
            {
                var paths = await resolved.Binding.Host.ListFilesAsync(resolved.Binding.Target, resolved.Sha, root, ct);
                foreach (var path in paths.Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
                {
                    var text = await resolved.Binding.Host.ReadFileAsync(resolved.Binding.Target, resolved.Sha, path, ct);
                    if (text is null)
                    {
                        if (required)
                            throw new InvalidOperationException("A pinned check file could not be read for the activation eval.");
                        continue;
                    }
                    var relative = root.Length > 0 && path.StartsWith(root + "/", StringComparison.Ordinal) ? path[(root.Length + 1)..] : path;
                    var category = relative.Contains('/') ? relative[..relative.IndexOf('/')] : "general";
                    var previousProblems = problems.Count;
                    if (add(ReviewCheckParser.Parse(text, $"{SourcePrefix}{resolved.Label}:{relative}", category), problems) is { } check)
                        checks.Add(check);
                    if (required && previousProblems != problems.Count)
                        throw new InvalidOperationException("A pinned check file could not be parsed for the activation eval.");
                }
            }
            catch (CodeHostException ex) when (!required)
            {
                problems.Add($"Source {source.Name}: {ex.Message}");
            }
        }

        return checks;
    }

    /// <summary>
    /// GitHub #119: where each converted check came from, by check id (case-insensitive): the source declaring it in
    /// <c>Outputs:Checks</c> at its effective pin (<c>name@sha12</c>), with <c>; upstream moved to sha12</c> when
    /// <paramref name="moved"/> names the source's newer upstream commit. A check claimed by two sources keeps the first.
    /// </summary>
    public static Dictionary<string, string> DerivedChecks(IEnumerable<ReviewSourceSettings> sources, IReadOnlyDictionary<string, string>? pins,
        IReadOnlyDictionary<string, string>? moved = null)
    {
        var derived = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
        {
            var sha = pins?.GetValueOrDefault(source.Name) ?? source.Sha?.Trim();
            var label = string.IsNullOrWhiteSpace(sha) ? $"{source.Name} (floating {source.Ref})" : $"{source.Name}@{Short(sha)}";
            if (moved?.GetValueOrDefault(source.Name) is { Length: > 0 } upstream)
                label += $"; upstream moved to {Short(upstream)}";
            foreach (var id in source.Outputs.Checks.Where(c => !string.IsNullOrWhiteSpace(c)))
                derived.TryAdd(id.Trim(), label);
        }

        return derived;
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    /// <summary>The instructions-mode sources' texts, each named by its label, for the reviewer instructions layer.</summary>
    public static async Task<List<(string Name, string Text)>> LoadInstructionsAsync(CodeHostRouter router, IEnumerable<ReviewSourceSettings> sources,
        List<string> problems, CancellationToken ct, IReadOnlyDictionary<string, string>? pins = null)
    {
        var layers = new List<(string, string)>();
        foreach (var source in sources.Where(s => string.Equals(s.Mode, InstructionsMode, StringComparison.OrdinalIgnoreCase)))
        {
            var required = pins is ReviewActivationPinMap map && map.Source == source.Name;
            if (await ResolveAsync(router, source, problems, ct, pins) is not { } resolved)
            {
                if (required)
                    throw new InvalidOperationException("The pinned source could not be read for the activation eval.");
                continue;
            }
            try
            {
                if (await resolved.Binding.Host.ReadFileAsync(resolved.Binding.Target, resolved.Sha, (source.Path ?? "").Trim().Trim('/'), ct) is { } text
                    && !string.IsNullOrWhiteSpace(text))
                    layers.Add(($"source {resolved.Label}", text));
            }
            catch (CodeHostException ex) when (!required)
            {
                problems.Add($"Source {source.Name}: {ex.Message}");
            }
        }

        return layers;
    }
}
