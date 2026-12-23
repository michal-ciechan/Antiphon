using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>One sync's view of the reviewed PR. A hunk proves presence, but a miss needs the host's complete file list.</summary>
internal sealed class ReviewDisputeScope(CodeHostBinding binding, ReviewSubject subject)
{
    private sealed record Diff(string Text, Dictionary<string, int[]> Lines);

    private readonly CodeHostRange _range = new(subject.BaseSha, subject.HeadSha);
    private readonly CodeHostTarget _target = binding.Target with { PinnedRange = true };
    private Task<Diff?>? _diff;
    private Task<Dictionary<string, bool>?>? _inventory;

    internal static string Location(ReviewFinding f) => string.IsNullOrWhiteSpace(f.FilePath) ? "unknown"
        : f.LineStart is not { } start ? f.FilePath
        : f.LineEnd is { } end && end != start ? $"{f.FilePath}:{start}-{end}" : $"{f.FilePath}:{start}";

    /// <summary>True inside, false outside, null when the host cannot establish membership. Never use a proxy coordinate.</summary>
    internal async Task<bool?> InDiffAsync(ReviewFinding finding, CancellationToken ct)
    {
        var path = finding.FilePath;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(_range.BaseSha) || string.IsNullOrWhiteSpace(_range.HeadSha))
            return null;

        var diff = await (_diff ??= ReadDiffAsync(ct));
        var start = finding.LineStart;
        var end = finding.LineEnd ?? start;
        if (diff is null || start <= 0 || end < start || start is null && end is not null)
            return null;
        if (start is { } line && diff.Lines.TryGetValue(path, out var lines))
        {
            var at = Array.BinarySearch(lines, line);
            if (at >= 0 || ~at < lines.Length && lines[~at] <= end)
                return true;
        }

        var inventory = await (_inventory ??= ReadInventoryAsync(diff, ct));
        if (inventory is null)
            return null;
        if (!inventory.TryGetValue(path, out var complete))
            return false;
        return complete && start is not null ? false : null;
    }

    private async Task<Diff?> ReadDiffAsync(CancellationToken ct)
    {
        try
        {
            var text = await binding.Host.GetDiffAsync(_target, _range, ct);
            ct.ThrowIfCancellationRequested();
            var lines = ReviewProxyAnchor.RightSideLines(text).ToDictionary(pair => pair.Key,
                pair => pair.Value.Select(row => row.Line).Order().ToArray(), StringComparer.Ordinal);
            return new(text, lines);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is CodeHostException or OverflowException or FormatException)
        {
            return null;
        }
    }

    private async Task<Dictionary<string, bool>?> ReadInventoryAsync(Diff diff, CancellationToken ct)
    {
        CodeHostComparison comparison;
        try
        {
            comparison = await binding.Host.CompareAsync(_target, _range.BaseSha, _range.HeadSha, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (CodeHostException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        if (!comparison.FilesComplete || !string.Equals(comparison.FromSha, _range.BaseSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(comparison.ToSha, _range.HeadSha, StringComparison.OrdinalIgnoreCase))
            return null;

        var sections = ReviewDiffAnchors.Sections(diff.Text);
        var files = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var file in comparison.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || file.Status == CodeHostFileStatus.Renamed && string.IsNullOrWhiteSpace(file.PreviousPath))
                return null;
            if (file.PreviousPath is { } previous)
                files[previous] = false;
            files[file.Path] = !files.ContainsKey(file.Path) && file.Status is not (CodeHostFileStatus.Deleted or CodeHostFileStatus.Other)
                && sections.TryGetValue(file.Path, out var section) && CompletePatch(file, section);
        }
        return sections.Keys.All(files.ContainsKey) ? files : null;
    }

    // A well-formed prefix alone could omit the hunk containing the finding. Check both sides and the host totals.
    private static bool CompletePatch(CodeHostChangedFile file, string section)
    {
        var header = section.IndexOf("\n+++ ", StringComparison.Ordinal);
        var start = section.IndexOf("\n@@", StringComparison.Ordinal);
        if (header < 0 || start <= header + 5 || ReviewDiffAnchors.HeaderPath(section[(header + 5)..start], "b/") != file.Path)
            return false;

        var remaining = section.AsSpan(start + 1).TrimEnd('\n');
        int additions = 0, deletions = 0;
        int oldEnd = 0, newEnd = 0;
        foreach (var hunk in ReviewAuthorChange.Hunks(file.Path, section))
        {
            // Empty ranges start after the named line. Both sides must skip the same unchanged lines.
            var oldOffset = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
            var newOffset = hunk.NewCount == 0 ? hunk.NewStart : hunk.NewStart - 1;
            var gap = oldOffset - oldEnd;
            // The general hunk reader skips unrecognized rows. A negative scope decision needs the entire patch.
            if (gap < 0 || newOffset - newEnd != gap || !remaining.StartsWith(hunk.Text, StringComparison.Ordinal))
                return false;
            remaining = remaining[hunk.Text.Length..].TrimStart('\n');
            int left = 0, right = 0;
            foreach (var row in hunk.Text.Split('\n').Skip(1))
            {
                if (row.StartsWith('+')) { additions++; right++; }
                else if (row.StartsWith('-')) { deletions++; left++; }
                else if (!row.StartsWith('\\')) { left++; right++; }
            }
            if (left != hunk.OldCount || right != hunk.NewCount || oldOffset > int.MaxValue - left || newOffset > int.MaxValue - right)
                return false;
            oldEnd = oldOffset + left;
            newEnd = newOffset + right;
        }
        return remaining.IsEmpty && additions + deletions > 0 && additions == file.Additions && deletions == file.Deletions;
    }
}
