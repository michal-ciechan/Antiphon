using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Review;

/// <summary>Admission for extra context from the repository, including replay of previously stored plans.</summary>
internal static partial class ReviewContextSource
{
    internal static bool Relative(string path) => path is { Length: > 0 and <= 1024 }
        && !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl)
        && path.Split('/').All(s => s is not ("" or "." or "..") && s.Trim() == s
            && !s.Equals(".git", StringComparison.OrdinalIgnoreCase) && !s.Equals(".ssh", StringComparison.OrdinalIgnoreCase));

    internal static bool AllowsPath(string path) => Relative(path) && !path.Contains('*') && !path.Contains('?')
        && !IgnoredSecretFloor.Matches(path) && AllowsText(path);

    // Inspect the entire source before clipping, splitting or numbering it. A window can omit the key name or PEM header.
    internal static bool AllowsText(string text) =>
        !text.Contains('\0') && !Credential().IsMatch(text) && ReviewPromptArtifacts.Redact(text) == text;

    [GeneratedRegex("""-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|(?:api[_-]?key|(?:access|auth|refresh|bearer)[_-]?token|\btoken|_token|secret|password|passwd|authorization|private[_-]?key)["']?\s*[:=]\s*\S""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Credential();

    internal static async Task<string?> ReadAsync(ReviewWalk walk, string head, string path, CancellationToken ct)
    {
        if (!AllowsPath(path))
            return null;
        try
        {
            var text = await walk.ReadReviewFileAsync(head, path, ct);
            return text is not null && AllowsText(text) ? text : null;
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    internal static async Task<ReviewContextDocument?> DocumentAsync(ReviewWalk walk, string path, CancellationToken ct)
    {
        if (!AllowsPath(path))
            return null;
        var document = await walk.ContextDocumentAsync(path, ct);
        return document is not null && AllowsText(document.Text) ? document : null;
    }
}
