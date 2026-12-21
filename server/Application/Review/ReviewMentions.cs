namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #351: a PR comment that addresses the bot by name (<c>@review-bot can you approve this pr</c>) is a review request. A handle
/// matches case-insensitively with a word boundary on both sides (<c>@review-bot</c> never matches <c>@review-bot-staging</c>), and a
/// mention in a quoted line, a code span or a fenced block does not count. The comment's text without the mention is the steer.
/// </summary>
public static class ReviewMentions
{
    /// <summary><c>Review:Triggers:Mentions</c>: a mention starts or re-runs a review (the default).</summary>
    public const string Review = "review";

    /// <summary>Mentions are ignored.</summary>
    public const string Off = "off";

    /// <summary>A mention is answered but never starts a round (GitHub #352); until replies exist it acts like <see cref="Off"/>.</summary>
    public const string Reply = "reply";

    /// <summary>Whether the mode lets a mention start a review.</summary>
    public static bool StartsReview(string? mode) =>
        string.IsNullOrWhiteSpace(mode) || string.Equals(mode.Trim(), Review, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The handles a login is addressed by: <c>@login</c>, and for a GitHub App's <c>slug[bot]</c> also <c>@slug</c>. Blank entries and
    /// a leading <c>@</c> are dropped; the result is lower case and distinct.
    /// </summary>
    public static IReadOnlyList<string> Handles(IEnumerable<string?> logins)
    {
        var handles = new List<string>();
        foreach (var raw in logins)
        {
            var login = raw?.Trim().TrimStart('@');
            if (string.IsNullOrEmpty(login))
                continue;
            Add(login);
            if (login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) && login.Length > 5)
                Add(login[..^5]);
        }
        return handles;

        void Add(string handle)
        {
            var lower = handle.ToLowerInvariant();
            if (!handles.Contains(lower))
                handles.Add(lower);
        }
    }

    /// <summary>
    /// The comment's text without the first mention of a handle (empty when nothing else is said), or null when no handle is mentioned
    /// outside quotes and code.
    /// </summary>
    public static string? Steer(string body, IReadOnlyCollection<string> handles)
    {
        if (handles.Count == 0 || string.IsNullOrEmpty(body) || !body.Contains('@'))
            return null;
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var fence = (string?)null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (fence is not null)
            {
                if (trimmed.StartsWith(fence, StringComparison.Ordinal))
                    fence = null;
                continue;
            }
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = trimmed[..3];
                continue;
            }
            if (trimmed.StartsWith('>'))
                continue;
            if (Find(lines[i], handles) is not { } match)
                continue;
            lines[i] = (lines[i][..match.Start] + lines[i][(match.Start + match.Length)..]).Trim();
            var steer = string.Join('\n', lines).Trim();
            // A leading comma or colon after the handle ("@bot, please ...") is part of the address.
            steer = steer.TrimStart(',', ':', ';').Trim();
            return steer.Length > ReviewService.MaxSteerPromptLength ? steer[..ReviewService.MaxSteerPromptLength] : steer;
        }
        return null;
    }

    private static (int Start, int Length)? Find(string line, IReadOnlyCollection<string> handles)
    {
        var inCode = false;
        for (var at = 0; at < line.Length; at++)
        {
            var c = line[at];
            if (c == '`')
            {
                inCode = !inCode;
                continue;
            }
            if (inCode || c != '@' || at > 0 && IsHandleChar(line[at - 1]))
                continue;
            foreach (var handle in handles)
            {
                var end = at + 1 + handle.Length;
                if (end > line.Length || string.Compare(line, at + 1, handle, 0, handle.Length, StringComparison.OrdinalIgnoreCase) != 0)
                    continue;
                // GitHub logins are letters, digits and hyphens; an App handle may also end in "[bot]".
                if (end < line.Length && (IsHandleChar(line[end]) || line[end] == '['))
                    continue;
                return (at, end - at);
            }
        }
        return null;
    }

    private static bool IsHandleChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '/';
}
