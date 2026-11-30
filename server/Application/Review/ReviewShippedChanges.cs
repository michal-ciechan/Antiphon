using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;

namespace Antiphon.Server.Application.Review;

/// <summary>A version bump in a deployment file, and the refs it maps to in its source repo (GitHub #95).</summary>
public sealed record ShippedBump(string File, string Key, string From, string To, string SourceRepo, string FromRef, string ToRef);

/// <summary>What the shipped-changes step read for one bump: the comparison and diff, or why the range was not resolved.</summary>
public sealed record ShippedRange(ShippedBump Bump, CodeHostComparison? Comparison, string? Diff, string? Failure)
{
    public string Note => Failure is null
        ? $"reviewed bump {Bump.From} -> {Bump.To} = {Bump.SourceRepo} {Bump.FromRef}..{Bump.ToRef} ({Comparison!.AheadBy} commits, {Comparison.Files.Count} files)"
        : $"bump {Bump.From} -> {Bump.To} in {Bump.File}: source range not resolved ({Failure})";
}

/// <summary>
/// GitHub #95: a PR that only bumps an image tag or version is reviewed as the one changed line, while the risk is the
/// code the bump ships. With <c>ShippedSources</c> configured, a changed value under one of an entry's keys is a bump;
/// its old and new versions map to refs in the source repo, and that compare range (commit count, files with migrations
/// and schema first, and the diff within the budget) joins every reviewer's pack as "Shipped changes".
/// </summary>
public static class ReviewShippedChanges
{
    public static async Task<IReadOnlyList<ShippedBump>> DetectAsync(ICodeHost host, CodeHostTarget target, CodeHostRange range,
        IReadOnlyList<CodeHostChangedFile> files, IReadOnlyList<ReviewShippedSource> sources, CancellationToken ct)
    {
        var bumps = new List<ShippedBump>();
        foreach (var file in files.Where(f => f.Status == CodeHostFileStatus.Modified))
        {
            var matching = sources.Where(s => s.Files.Count > 0 && Matches(s.Files, file.Path) && !string.IsNullOrWhiteSpace(s.SourceRepo)).ToList();
            if (matching.Count == 0)
                continue;

            IReadOnlyList<(string Path, string? Before, string? After)> changed;
            try
            {
                var before = await host.ReadFileAsync(target, range.BaseSha, file.Path, ct);
                var after = await host.ReadFileAsync(target, range.HeadSha, file.Path, ct);
                if (before is null || after is null)
                    continue;
                changed = ReviewSimpleChange.ChangedValues(before, after);
            }
            catch (Exception ex) when (ex is CodeHostException or YamlException)
            {
                continue;
            }

            foreach (var (path, from, to) in changed)
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                    continue;
                foreach (var source in matching.Where(s => s.Keys.Any(k => ReviewSimpleChange.KeyMatches(k, path))))
                {
                    var template = string.IsNullOrWhiteSpace(source.RefTemplate) ? "{version}" : source.RefTemplate;
                    bumps.Add(new ShippedBump(file.Path, path, from, to, source.SourceRepo.Trim(),
                        template.Replace("{version}", from, StringComparison.Ordinal), template.Replace("{version}", to, StringComparison.Ordinal)));
                }
            }
        }

        return bumps.DistinctBy(b => (b.SourceRepo, b.FromRef, b.ToRef)).ToList();
    }

    /// <summary>The compare range and diff of each bump, through the code host the source repo is bound to.</summary>
    public static async Task<IReadOnlyList<ShippedRange>> ResolveAsync(CodeHostRouter router, ReviewHost hostKind,
        IReadOnlyList<ShippedBump> bumps, CancellationToken ct)
    {
        var ranges = new List<ShippedRange>();
        foreach (var bump in bumps)
        {
            try
            {
                var binding = router.Resolve(hostKind, bump.SourceRepo, null, null, null);
                var comparison = await binding.Host.CompareAsync(binding.Target, bump.FromRef, bump.ToRef, ct);
                string? diff = null;
                try
                {
                    diff = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(bump.FromRef, bump.ToRef), ct);
                }
                catch (CodeHostException)
                {
                    // A diff too large to render still leaves the file list.
                }

                ranges.Add(new ShippedRange(bump, comparison, diff, null));
            }
            catch (Exception ex) when (ex is CodeHostException or InvalidOperationException or ArgumentException)
            {
                ranges.Add(new ShippedRange(bump, null, null, ex.Message));
            }
        }

        return ranges;
    }

    /// <summary>The pack section: per bump, the range, its files (migrations and schema first) and the diff within the budget.</summary>
    public static string Section(IReadOnlyList<ShippedRange> ranges, int diffBudget)
    {
        if (ranges.Count == 0)
            return "";
        var text = new StringBuilder().AppendLine().AppendLine("## Shipped changes")
            .AppendLine("This PR changes versions that deploy other code. Review that code as the change this PR ships. Anchor a finding")
            .AppendLine("on the bumped line, and give the real repo, file and line in its body.");
        var share = Math.Max(2_000, diffBudget / ranges.Count);
        foreach (var range in ranges)
        {
            var bump = range.Bump;
            text.AppendLine().Append("### ").Append(bump.Key).Append(" in ").Append(bump.File).Append(": ").Append(bump.From)
                .Append(" -> ").AppendLine(bump.To);
            if (range.Failure is not null)
            {
                text.Append("Source range not resolved: ").AppendLine(range.Failure);
                continue;
            }

            var comparison = range.Comparison!;
            text.Append(bump.SourceRepo).Append(' ').Append(bump.FromRef).Append("..").Append(bump.ToRef).Append(": ")
                .Append(comparison.AheadBy).Append(" commits, ").Append(comparison.Files.Count).AppendLine(" files.");
            var risky = comparison.Files.Where(f => IsSchemaOrMigration(f.Path)).ToList();
            if (risky.Count > 0)
                text.AppendLine("Migrations and schema files: " + string.Join(", ", risky.Select(f => f.Path)));
            foreach (var file in comparison.Files.OrderBy(f => IsSchemaOrMigration(f.Path) ? 0 : 1).Take(100))
                text.AppendLine(ReviewIntake.FileLine(file));
            if (comparison.Files.Count > 100)
                text.Append("... and ").Append(comparison.Files.Count - 100).AppendLine(" more files");
            if (!string.IsNullOrEmpty(range.Diff))
            {
                var window = ReviewDiffWindow.Build(range.Diff, share);
                text.AppendLine(window.Complete ? "Diff:" : $"Diff ({window.Describe()}):").AppendLine(window.Text);
            }
        }

        return text.ToString();
    }

    internal static bool IsSchemaOrMigration(string path) =>
        ("/" + path).Contains("/migrations/", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)
        || path.Contains("schema", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(IReadOnlyList<string> globs, string path)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddIncludePatterns(globs);
        return matcher.Match(path).HasMatches;
    }
}
