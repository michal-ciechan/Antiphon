namespace Antiphon.Agents.Pty;

/// <summary>
/// Merges an adapter's startup-failure outcome into a session's failure reason, for every agent kind
/// (formerly <c>CodexAccountBootstrap.MergeFailureReason</c>, which now forwards here). Keeps an existing
/// process-exit sentence and appends <c>outcome</c> once; a blank head is synthesized so the exit code is
/// not dropped, and the code is appended when neither side mentions it.
/// </summary>
public static class StartupFailureReason
{
    public static string Merge(string? existing, string outcome, int? exitCode)
    {
        var clause = outcome.Trim();
        var head = string.IsNullOrWhiteSpace(existing)
            ? $"Process exited (ProcessExited, code {(exitCode is int known ? known.ToString() : "unknown")})."
            : existing.Trim();
        if (head.Contains(clause, StringComparison.Ordinal))
            return head;
        if (exitCode is int code && !MentionsCode(head, code) && !MentionsCode(clause, code))
            head += $" exit code {code}.";
        return head + " " + clause;
    }

    private static bool MentionsCode(string text, int code) =>
        text.Contains($"code {code}", StringComparison.Ordinal)
        || text.Contains($"exitCode={code}", StringComparison.Ordinal);
}
