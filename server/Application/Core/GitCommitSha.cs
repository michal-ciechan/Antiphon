namespace Antiphon.Server.Application.Core;

/// <summary>
/// CARD-2418 (D-4): a full commit SHA as a gitlink names it: exactly 40 lowercase hex characters. A Core value helper so
/// both the review step (<c>ReviewShippedChanges</c>) and the code host (<c>GitHubCodeHost</c>) use one rule without a layering edge.
/// </summary>
public static class GitCommitSha
{
    /// <summary>True when <paramref name="text"/> is exactly 40 lowercase hex characters.</summary>
    public static bool IsCommitSha(ReadOnlySpan<char> text)
    {
        if (text.Length != 40)
            return false;
        foreach (var c in text)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }
}
