using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2412: a PR conversation comment or a submitted review body that names a summary-only finding, recorded as a reply.
/// </summary>
public static class ReviewConversationReplies
{
    private const int MapBatch = 10;
    private static readonly Regex KeyLine = new(@"^F\d+:", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SubmittedStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "COMMENTED", "CHANGES_REQUESTED", "APPROVED",
    };

    /// <summary>
    /// Splits a comment on blank lines and on a line that starts a finding key (<c>F8:</c>). GitHub #254: a quote block (a GitHub quote
    /// reply, <c>&gt; **F4** ...</c>) starts a statement that keeps the paragraphs after it, blank lines and all, until the next quote
    /// block or key line, so the answer stays with the finding it quotes.
    /// </summary>
    public static IReadOnlyList<string> Statements(string body)
    {
        var statements = new List<string>();
        var current = new StringBuilder();
        bool quoted = false, answered = false, blank = false;
        foreach (var line in body.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                if (quoted)
                    blank = current.Length > 0;
                else
                    Flush();
                continue;
            }

            var quote = IsQuote(line);
            if (current.Length > 0 && (KeyLine.IsMatch(line) || quote && (!quoted || answered)))
                Flush();
            if (current.Length == 0)
                quoted = quote;
            else
            {
                answered |= !quote;
                current.Append(blank ? "\n\n" : "\n");
            }

            current.Append(line);
            blank = false;
        }

        Flush();
        return statements;

        void Flush()
        {
            var text = current.ToString().Trim();
            current.Clear();
            (quoted, answered, blank) = (false, false, false);
            if (text.Length > 0)
                statements.Add(text);
        }
    }

    private static bool IsQuote(string line) => line.TrimStart().StartsWith('>');

    /// <summary>GitHub #254: a statement without its quoted lines (the answer to the quote); the statement itself when it is all quote.</summary>
    public static string AnswerOf(string statement)
    {
        var answer = string.Join('\n', statement.ReplaceLineEndings("\n").Split('\n').Where(l => !IsQuote(l))).Trim();
        return answer.Length == 0 ? statement.Trim() : answer;
    }

    /// <summary>
    /// Binds one statement to the findings it names. Keys win, then one title of at least 16 characters, then one
    /// <c>path:line</c>. Several keys are one binding. A title or place that matches two findings and no key is ambiguous.
    /// GitHub #254: a statement that opens with a quote binds to what the quote names, so a key the answer mentions in passing
    /// ("together with F3") does not move the answer to that finding; a statement that is only a quote says nothing and binds to none.
    /// </summary>
    public static ReviewStatementBinding? Bind(string statement, IReadOnlyList<ReviewFinding> findings)
    {
        var text = statement.Trim();
        if (text.Length == 0 || findings.Count == 0)
            return null;
        var lines = text.Split('\n');
        if (IsQuote(lines[0]))
        {
            if (lines.All(l => IsQuote(l) || l.Trim().Length == 0))
                return null;
            var quote = string.Join('\n', lines.TakeWhile(l => IsQuote(l) || l.Trim().Length == 0));
            if (BindText(quote, findings) is { } byQuote)
                return byQuote with { Text = text };
        }

        return BindText(text, findings);
    }

    /// <summary>
    /// GitHub #336: the bindings of one statement of a PR comment or a submitted review body. A statement that opens with a quote of a
    /// finding (the first quoted line names one, as a GitHub quote reply of a summary line does) binds as <see cref="Bind"/> does. One
    /// that opens with a quote of anything else, such as the whole review body, takes no binding from the quote: the quote is context,
    /// and the answer binds by what it names itself. A statement whose items (lines, sentences, <c>;</c>-separated clauses) name
    /// different findings is split by item, so in "cache race fixed in abc; F4 removed the duplicate block" only the second item goes
    /// to F4. An item that opens with a label (<c>F4:</c>, <c>- F7 —</c>) is that finding's; an item that names none stays with the
    /// item before it, and leading ones bind to nothing. A statement that names nothing is a general reply and binds to no finding.
    /// </summary>
    public static IReadOnlyList<ReviewStatementBinding> BindItems(string statement, IReadOnlyList<ReviewFinding> findings)
    {
        var text = statement.Trim();
        if (text.Length == 0 || findings.Count == 0)
            return [];
        var lines = text.Split('\n');
        if (!IsQuote(lines[0]))
            return Items(text, findings);
        var opening = lines.Select(l => l.TrimStart().TrimStart('>').Trim()).FirstOrDefault(l => l.Length > 0);
        if (opening is not null && BindText(opening, findings) is not null)
            return Bind(text, findings) is { } quoted ? [quoted] : [];
        var answer = string.Join('\n', lines.Where(l => !IsQuote(l))).Trim();
        return answer.Length == 0 ? [] : Statements(answer).SelectMany(s => Items(s, findings)).ToList();
    }

    private static readonly Regex BacktickSpanOrItemBreak = new(@"`[^`]*`|(?<=[;.!?])\s+", RegexOptions.CultureInvariant);
    // A colon or dash marks a label. Emphasis alone can also start a joint answer ("**F2** and **F3** ...").
    private static readonly Regex KeyLabel = new(@"^(?:[-*+]\s+|\d+[.)]\s+)?(?:\*\*|`)?(?<key>F\d+)(?:\*\*|`)?(?:\s*:|\s+[-–—]\s+)",
        RegexOptions.CultureInvariant);

    private static IReadOnlyList<ReviewStatementBinding> Items(string text, IReadOnlyList<ReviewFinding> findings)
    {
        var groups = new List<(StringBuilder Text, ReviewStatementBinding Binding)>();
        foreach (var (item, newLine) in SplitItems(text))
        {
            var binding = KeyLabel.Match(item) is { Success: true } lead
                && findings.FirstOrDefault(f => f.Key == lead.Groups["key"].Value) is { } keyed
                    ? new ReviewStatementBinding(item, [keyed], false)
                    : BindText(item, findings) ?? BindFile(item, findings);
            if (binding is not null && (groups.Count == 0 || groups[^1].Binding.Ambiguous != binding.Ambiguous
                || !groups[^1].Binding.Findings.SequenceEqual(binding.Findings)))
                groups.Add((new StringBuilder(item), binding));
            else if (groups.Count > 0)
                groups[^1].Text.Append(newLine ? "\n" : " ").Append(item);
        }

        return groups.Select(g => g.Binding with { Text = g.Text.ToString() }).ToList();
    }

    // Only an answer item can name a finding by file alone. Quotes and fix claims still need a key, title or location.
    private static ReviewStatementBinding? BindFile(string text, IReadOnlyList<ReviewFinding> findings)
    {
        // Inside backticks the entire span is the filename, including spaces and punctuation.
        var parts = text.Split('`');
        bool Matches(string path)
        {
            for (var i = 0; i < parts.Length; i++)
                if (i % 2 == 0 ? FileMatches(parts[i], path) : parts[i] == path)
                    return true;
            return false;
        }

        var matches = findings.Where(f => !string.IsNullOrEmpty(f.FilePath) && Matches(f.FilePath)).Take(2).ToList();
        return matches.Count == 1 ? new ReviewStatementBinding(text, matches, false) : null;
    }

    private static bool FileMatches(string text, string path)
    {
        var from = 0;
        while (text.IndexOf(path, from, StringComparison.Ordinal) is var at && at >= 0)
        {
            var end = at + path.Length;
            var startsToken = at == 0 || char.IsWhiteSpace(text[at - 1]) || text[at - 1] is '(' or '[' or '"' or '\'';
            var punctuation = end < text.Length && text[end] is '.' or ',' or ':' or ';' or '!' or '?'
                && (end + 1 == text.Length || char.IsWhiteSpace(text[end + 1]));
            var endsToken = end == text.Length || char.IsWhiteSpace(text[end]) || text[end] is ')' or ']' or '"' or '\'' || punctuation;
            if (startsToken && endsToken)
                return true;
            from = at + 1;
        }
        return false;
    }

    private static IEnumerable<(string Item, bool NewLine)> SplitItems(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var start = 0;
            foreach (Match match in BacktickSpanOrItemBreak.Matches(line))
            {
                // Consume the whole span so punctuation inside a filename cannot start another item.
                if (line[match.Index] == '`')
                    continue;
                yield return (line[start..match.Index].Trim(), start == 0);
                start = match.Index + match.Length;
            }
            if (line[start..].Trim() is { Length: > 0 } last)
                yield return (last, start == 0);
        }
    }

    private static ReviewStatementBinding? BindText(string text, IReadOnlyList<ReviewFinding> findings)
    {
        var byKey = MatchKeys(text, findings);
        if (byKey.Count > 0)
            return new ReviewStatementBinding(text, byKey, false);

        var byTitle = findings.Where(f => f.Title.Length >= 16 && text.Contains(f.Title, StringComparison.Ordinal)).ToList();
        if (byTitle.Count == 1)
            return new ReviewStatementBinding(text, byTitle, false);
        if (byTitle.Count > 1)
            return new ReviewStatementBinding(text, byTitle, true);

        var byPlace = findings.Where(f => PlaceMatches(text, f)).ToList();
        if (byPlace.Count == 1)
            return new ReviewStatementBinding(text, byPlace, false);
        if (byPlace.Count > 1)
            return new ReviewStatementBinding(text, byPlace, true);
        return null;
    }

    /// <summary>
    /// One batched choice per ambiguous statement (<c>map_1</c>, <c>map_2</c>, …). <c>none</c>, a refusal, a missing answer,
    /// or a chain failure leaves that statement unmapped.
    /// </summary>
    public static async Task<IReadOnlyDictionary<int, string>> MapAsync(IReadOnlyList<ReviewStatementBinding> ambiguous,
        ReviewReplyIntentSettings settings, DecisionChain? decisions, CancellationToken ct)
    {
        var chosen = new Dictionary<int, string>();
        if (!settings.Enabled || decisions is null || ambiguous.Count == 0)
            return chosen;

        for (var start = 0; start < ambiguous.Count; start += MapBatch)
        {
            var count = Math.Min(MapBatch, ambiguous.Count - start);
            var questions = new DecisionQuestion[count];
            var state = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var binding = ambiguous[start + i];
                var name = "map_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                var options = binding.Findings.Select(f => new DecisionOption(f.Key)).Append(new DecisionOption("none")).ToList();
                questions[i] = new DecisionQuestion(name, DecisionQuestionKind.Choice,
                    "Which finding does this statement answer? Choose none when it answers none of them.\n" + binding.Text, options);
                if (state.Length > 0)
                    state.Append("\n\n");
                state.Append(name).Append(": ").Append(binding.Text);
            }

            DecisionChainResult? decided = null;
            try
            {
                decided = await decisions.DecideAsync(settings.Chain, new DecisionRequest(state.ToString(), questions), ct);
            }
            catch (DecisionChainException)
            {
                // The chain is down or not configured: this batch names no finding.
            }

            if (decided is null)
                continue;
            for (var i = 0; i < count; i++)
            {
                var name = "map_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                if (!decided.Answers.TryGetValue(name, out var answer) || answer.Refused || string.IsNullOrWhiteSpace(answer.Value)
                    || string.Equals(answer.Value, "none", StringComparison.OrdinalIgnoreCase))
                    continue;
                var key = ambiguous[start + i].Findings.FirstOrDefault(f => string.Equals(f.Key, answer.Value, StringComparison.Ordinal))?.Key;
                if (key is not null)
                    chosen[start + i] = key;
            }
        }

        return chosen;
    }

    internal static bool CanReceiveReply(ReviewFinding finding) =>
        !finding.Flags.Contains(ReviewThreadSync.ExternalFlag, StringComparer.OrdinalIgnoreCase);

    // Association can admit a reply, but only the live PR author can settle a dispute under accept or hold.
    internal static bool NeedsPullRequestAuthor(IReadOnlyList<CodeHostConversationComment> comments,
        IReadOnlyList<CodeHostSubmittedReview> reviews, string? postingLogin, ReviewDisputeSettings disputes)
    {
        var authorCanSettle = disputes.AuthorMode() is ReviewDisputeSettings.Accept or ReviewDisputeSettings.Hold;
        bool NeedsAuthor(string login, string association) =>
            !ReviewThreadSync.IsPostingIdentity(login, postingLogin)
            && (authorCanSettle || !ReviewPoller.TrustedAssociations.Contains(association));

        return comments.Any(c => NeedsAuthor(c.AuthorLogin, c.AuthorAssociation))
            || reviews.Any(r => IsSubmitted(r) && NeedsAuthor(r.AuthorLogin, r.AuthorAssociation));
    }

    private static bool IsSubmitted(CodeHostSubmittedReview review) =>
        SubmittedStates.Contains(review.State) && !string.IsNullOrWhiteSpace(review.Body);

    /// <summary>Records each trusted statement that names a non-external finding. The same host id is not recorded twice.</summary>
    /// <param name="disputes">
    /// GitHub #254: <c>Review:Policy:Disputes</c>, for the PR author's accepted-risk reply (<c>AuthorAcceptsRisk</c>, as on a thread) and
    /// a trusted accepted reply (<c>AcceptedReply</c>); null applies neither.
    /// </param>
    /// <param name="commits">GitHub #382: the pull request's commits, what backs a reply that says fixed; null backs none.</param>
    public static async Task ApplyAsync(ReviewRun run, IReadOnlyList<ReviewFinding> findings, IReadOnlyList<CodeHostConversationComment> comments,
        IReadOnlyList<CodeHostSubmittedReview> reviews, string? postingLogin, string? pullRequestAuthor, bool pullRequestKnown,
        ReviewReplyIntentSettings settings, DecisionChain? decisions, CompletionChain? completions, DateTime now,
        Action<ReviewFindingEvent> addEvent, Action<ReviewLearnSignal>? addSignal, CancellationToken ct, ReviewDisputeSettings? disputes = null,
        ReviewPullRequestCommits? commits = null)
    {
        var own = findings.Where(CanReceiveReply).ToList();
        var direct = new List<ReplySource>();
        var ambiguous = new List<ReplySource>();
        foreach (var comment in comments)
            Take(direct, ambiguous, own, "comment", comment.Id, comment.AuthorLogin, comment.AuthorAssociation, comment.CreatedAt, comment.Body, postingLogin, pullRequestAuthor, pullRequestKnown);
        foreach (var review in reviews)
        {
            if (!IsSubmitted(review))
                continue;
            Take(direct, ambiguous, own, "review", review.Id, review.AuthorLogin, review.AuthorAssociation, review.SubmittedAt, review.Body, postingLogin, pullRequestAuthor, pullRequestKnown);
        }

        if (ambiguous.Count > 0)
        {
            var mapped = await MapAsync(ambiguous.Select(a => new ReviewStatementBinding(a.Statement, a.Findings, true)).ToList(), settings, decisions, ct);
            for (var i = 0; i < ambiguous.Count; i++)
            {
                if (!mapped.TryGetValue(i, out var key))
                    continue;
                var finding = ambiguous[i].Findings.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));
                if (finding is not null)
                    direct.Add(ambiguous[i] with { Findings = new[] { finding } });
            }
        }

        var pending = new List<PendingReply>();
        // Merge comments, submitted reviews and mapped statements before applying any of their effects.
        foreach (var source in direct.OrderBy(s => s.At == DateTime.MinValue ? now : s.At))
        {
            foreach (var finding in source.Findings)
            {
                if (source.At < finding.CreatedAt)
                    continue;
                var marker = Marker(source.Kind, source.HostId, finding.Key);
                if (finding.Events.Any(e => e.Text?.EndsWith(marker, StringComparison.Ordinal) == true))
                    continue;
                var syntheticId = Synthetic(source.Kind, source.HostId, finding.Key);
                if (pending.Any(p => p.SyntheticId == syntheticId))
                    continue;
                pending.Add(new PendingReply(source, finding, marker, syntheticId));
            }
        }

        if (pending.Count == 0)
            return;

        // GitHub #254: the classifier reads the answer; a quoted finding header is the finding, which it is shown anyway.
        var replies = pending.Select(p => new ReviewPendingReply(p.Finding,
            new CodeHostThreadComment(p.SyntheticId, p.Source.Author, AnswerOf(p.Source.Statement), p.Source.At, null))
            {
                Role = ReviewReplyClaims.RoleOf(p.Source.Author, settings, login => p.Source.IsLiveAuthor || ReviewDisputes.IsAuthor(run, login)),
            }).ToList();
        var classified = await ReviewReplyClaims.SettleAsync(replies,
            await ReviewReplyIntents.ClassifyAsync(replies, settings, decisions, completions, ct, commits: commits), settings, commits, ct);
        var recorded = new List<(ReviewFinding Finding, ReviewFindingEvent Reply, bool IsLiveAuthor)>(pending.Count);
        for (var i = 0; i < pending.Count; i++)
        {
            var item = pending[i];
            if (item.Finding.Events.Any(e => e.Text?.EndsWith(item.Marker, StringComparison.Ordinal) == true))
                continue;
            var classification = classified.GetValueOrDefault(item.SyntheticId)
                ?? ReviewReplyIntents.FastPath(replies[i].Comment.Body)
                ?? ReviewReplyIntents.FromRegex(replies[i].Comment.Body, ReviewReplyIntents.FallbackClassifier);
            // Every statement taken here is a trusted person's (Take): the PR author, or an OWNER, MEMBER or COLLABORATOR.
            var action = ReviewReplyEffects.ActionFor(item.Finding, classification, trusted: true);
            var evt = new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = item.Finding.Id,
                Action = action,
                ReasonCategory = ReviewReplyEffects.ReasonFor(action),
                ImportedCommentId = item.SyntheticId,
                ActorLogin = item.Source.Author,
                Text = $"{item.Source.Statement.Trim()}\n\n{item.Marker}",
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = item.Source.At == DateTime.MinValue ? now : item.Source.At,
            };
            ReviewReplyIntents.Stamp(evt, classification);
            addEvent(evt);
            if (!item.Finding.Events.Contains(evt))
                item.Finding.Events.Add(evt);
            addSignal?.Invoke(ReviewReplyIntents.Signal(run, item.Finding, evt, replies[i].Comment, classification, now));
            recorded.Add((item.Finding, evt, item.Source.IsLiveAuthor));
        }

        // A live author can settle a dispute opened earlier in this sync, at the author's own
        // reply. An intervening deferral closes the finding before that reply can settle it.
        var openedHere = new HashSet<ReviewFinding>();
        foreach (var (finding, reply, isLiveAuthor) in recorded)
        {
            if (ReviewReplyEffects.ApplyStatus(finding, reply, trusted: true, disputes, now, addEvent))
                openedHere.Add(finding);
            if (!isLiveAuthor || reply.Intent != ReviewReplyIntent.ByDesign || !openedHere.Remove(finding))
                continue;

            var decisionAt = ReviewDisputes.SettlementTime(finding, now);
            ReviewDisputes.ApplyAuthorPolicyIfVerified(finding, reply, disputes, decisionAt, addEvent);
        }
    }

    /// <summary>
    /// The publish-summary line that tells the author how to answer a finding that has no inline thread. GitHub #261: the example
    /// key is the first summary-only finding of this run, and with several the line names them (<c>(F2 or F4)</c>), never a key the
    /// run does not have; no line when no finding is summary-only (every out-of-diff finding on a proxy thread included).
    /// </summary>
    public static string? AnswerHint(IReadOnlyList<ReviewFinding> summaryOnly)
    {
        var keys = summaryOnly.Select(f => f.Key).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0)
            return null;
        var which = keys.Count switch
        {
            1 => "",
            <= MaxHintKeys => $" ({string.Join(", ", keys.Take(keys.Count - 1))} or {keys[^1]})",
            _ => $" ({string.Join(", ", keys.Take(MaxHintKeys - 1))} and {keys.Count - (MaxHintKeys - 1)} more)",
        };
        return $"Answer a finding with no inline thread{which} in a PR comment as `{keys[0]}: <answer>`.";
    }

    /// <summary>The most summary-only keys <see cref="AnswerHint"/> names.</summary>
    private const int MaxHintKeys = 6;

    private static void Take(List<ReplySource> direct, List<ReplySource> ambiguous, List<ReviewFinding> own, string kind, string hostId,
        string author, string association, DateTime at, string body, string? postingLogin, string? pullRequestAuthor, bool pullRequestKnown)
    {
        var isLiveAuthor = pullRequestKnown && !string.IsNullOrWhiteSpace(pullRequestAuthor)
            && string.Equals(author, pullRequestAuthor, StringComparison.OrdinalIgnoreCase);
        if (ReviewThreadSync.IsPostingIdentity(author, postingLogin)
            || (!isLiveAuthor && !ReviewPoller.TrustedAssociations.Contains(association)))
            return;
        foreach (var statement in Statements(body))
        {
            // GitHub #228: a PR comment command (`/antiphon wontfix F1 <reason>`) names a finding but is not a reply to it: the poller
            // acts on it. A statement that starts with a slash is a command by convention, whatever the configured prefix.
            if (IsCommand(statement))
                continue;
            // GitHub #336: item by item, so a summary of every fix gives each finding only what it says about that finding.
            foreach (var binding in BindItems(statement, own))
            {
                var source = new ReplySource(kind, hostId, author, isLiveAuthor, at, binding.Text, binding.Findings);
                (binding.Ambiguous ? ambiguous : direct).Add(source);
            }
        }
    }

    /// <summary>GitHub #228: true for a statement that is a command, not a reply.</summary>
    public static bool IsCommand(string body) =>
        body.TrimStart().StartsWith('/') || ReviewCommand.Parse(body, ReviewPollingSettings.DefaultCommandPrefix) is not null;

    private static List<ReviewFinding> MatchKeys(string text, IReadOnlyList<ReviewFinding> findings)
    {
        var consumed = new List<(int Start, int End)>();
        var matched = new HashSet<ReviewFinding>();
        foreach (var finding in findings.OrderByDescending(f => f.Key.Length))
        {
            var key = finding.Key;
            if (key.Length == 0)
                continue;
            var from = 0;
            while (text.IndexOf(key, from, StringComparison.Ordinal) is var at && at >= 0)
            {
                var end = at + key.Length;
                if (!consumed.Any(span => at < span.End && end > span.Start) && WholeToken(text, at, end))
                {
                    consumed.Add((at, end));
                    matched.Add(finding);
                    break;
                }

                from = at + 1;
            }
        }

        return findings.Where(matched.Contains).ToList();
    }

    private static bool WholeToken(string text, int start, int end) =>
        (start == 0 || !IsToken(text[start - 1])) && (end == text.Length || !IsToken(text[end]));

    private static bool IsToken(char c) => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static bool PlaceMatches(string text, ReviewFinding finding)
    {
        if (finding.LineStart is not int line || string.IsNullOrEmpty(finding.FilePath))
            return false;
        var token = string.Concat(finding.FilePath, ":", line.ToString(CultureInfo.InvariantCulture));
        var from = 0;
        while (text.IndexOf(token, from, StringComparison.Ordinal) is var at && at >= 0)
        {
            var end = at + token.Length;
            var preceded = at > 0 && IsPathChar(text[at - 1]);
            var followed = end < text.Length && text[end] is >= '0' and <= '9';
            if (!preceded && !followed)
                return true;
            from = at + 1;
        }

        return false;
    }

    private static bool IsPathChar(char c) => c is '/' or '\\' or '.' or '_' or '-' || IsToken(c);

    private static string Marker(string kind, string hostId, string key) =>
        kind == "review" ? $"(pr review {hostId} {key})" : $"(pr comment {hostId} {key})";

    private static string Synthetic(string kind, string hostId, string key) =>
        kind == "review" ? $"pr-review:{hostId}:{key}" : $"pr-comment:{hostId}:{key}";

    private sealed record ReplySource(string Kind, string HostId, string Author, bool IsLiveAuthor, DateTime At, string Statement,
        IReadOnlyList<ReviewFinding> Findings);

    private sealed record PendingReply(ReplySource Source, ReviewFinding Finding, string Marker, string SyntheticId);
}

/// <summary>CARD-2412: one statement bound to the findings it names, or to the candidates a decision must choose among.</summary>
public sealed record ReviewStatementBinding(string Text, IReadOnlyList<ReviewFinding> Findings, bool Ambiguous);
