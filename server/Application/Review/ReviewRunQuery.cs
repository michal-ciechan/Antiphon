using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #280: what a review-list query is evaluated against besides the run: who is asking (<see cref="ViewerLogin"/>, their
/// <see cref="ViewerTeams"/>), each team's members (for <c>author:@team</c>), the login globs that are service accounts (<c>bot:</c>) and
/// the time (<c>age:</c>).
/// </summary>
public sealed record ReviewQueryContext(
    string? ViewerLogin,
    IReadOnlyCollection<string> ViewerTeams,
    IReadOnlyDictionary<string, IReadOnlySet<string>> TeamMembers,
    IReadOnlyList<string> ServiceAccounts,
    DateTime Now)
{
    public static ReviewQueryContext Empty(DateTime now) =>
        new(null, [], new Dictionary<string, IReadOnlySet<string>>(), ReviewRunQuery.DefaultServiceAccounts, now);
}

/// <summary>GitHub #280: a query that cannot be read: what is wrong and where (a 0-based character position).</summary>
public sealed class ReviewQueryException(string message, int position) : Exception(message)
{
    public int Position { get; } = position;
}

/// <summary>
/// GitHub #280: the review queue's and runs list's query syntax, GitHub-search style. Terms are ANDed; <c>OR</c> (upper case) and
/// parentheses group; a leading <c>-</c> negates a term or a group. A term is <c>qualifier:value</c> (a comma-separated value is any
/// of them; <c>*</c> is a wildcard in logins, repos and labels; <c>"quoted values"</c> keep spaces) or free text, which matches the
/// title, head branch, repo, author or PR number. An unknown qualifier or value is an error, so a typo never silently matches all.
/// </summary>
public sealed class ReviewRunQuery
{
    /// <summary>The <c>bot:</c> service accounts when none are configured: GitHub apps.</summary>
    public static readonly IReadOnlyList<string> DefaultServiceAccounts = ["*[bot]"];

    /// <summary>GitHub #280: one qualifier as the query help and the docs show it: its values, an example and what it matches.</summary>
    public sealed record QualifierHelp(string Qualifier, string Values, string Example, string Meaning);

    /// <summary>Every qualifier, in the order the docs and the UI's "?" list them.</summary>
    public static readonly IReadOnlyList<QualifierHelp> Reference =
    [
        new("author", "a login (* and ? are wildcards), @org/team, @my-teams or @me", "-author:*[bot]",
            "The pull request's author: for one a service account opened, the person resolved behind it (GitHub #346). @org/team is the team's members (the GitHub org sync, with manual overrides); @name with no org is a known team's slug, else the login."),
        new("openedby", "a login (wildcards allowed), @org/team, @my-teams or @me", "-openedby:renovate*",
            "The account that opened the pull request (GitHub #346): the author, or the service account when the author was resolved."),
        new("repo", "owner/name or a name, wildcards allowed", "repo:acme/*", "The repository; a value without / matches the name under any owner."),
        new("org", "an owner, wildcards allowed", "org:acme", "The repository's owner (organization or user)."),
        new("owner", "a login, @org/team, @my-teams or none", "owner:@acme/payments", "A code owner of the changed paths; none: no owner team resolved (GitHub #361)."),
        new("authored", "resolved or unknown", "authored:unknown",
            "GitHub #361: whether a person is known behind the pull request: resolved (a person opened it, or author resolution named one) or unknown (a service account opened it and resolution named nobody)."),
        new("label", "a label, wildcards allowed", "label:needs-*", "A label on the pull request, as intake last read it."),
        new("status", "open, queued, running, awaiting-fixes, at-gate, approved, awaiting-merge, awaiting-checks, merged, closed, failed, skipped-budget",
            "status:at-gate", "The run's status; open is any status that is not finished."),
        new("gate", "approval, human-review, merge, disputed, learn or any", "gate:merge", "The kind of the run's open gate."),
        new("waiting", "me, me-personal, my-team, anyone, author, bot or @org/team", "waiting:me",
            "Who the run waits for: me (its gate is assigned to you, asks you, or you are the author it waits for), me-personal (GitHub #361: the queue's \"Mine: waiting for me\": assigned to you or asking you as a named code owner, or your own PR that needs you), my-team (a person, on an owner team you are in), anyone (a person), author, bot, or @org/team (a person, on that owner team)."),
        new("kind", "live, eval or dry-run", "-kind:eval,dry-run",
            "What the run is: live (a review of a pull request that posts), eval (an eval case run) or dry-run (a dry run that is not an eval)."),
        new("severity", "blocker, major, minor or nit", "severity:blocker,major", "The run has an open finding of this severity."),
        new("open", "a number: N, >N, >=N, <N, <=N or N..M", "open:>0", "The number of open findings."),
        new("blocker", "a number, as open:", "blocker:>0", "The number of open blockers."),
        new("round", "a number, as open:", "round:>3", "The review round."),
        new("cost", "dollars, as open: ($ optional)", "cost:>5", "What the run has spent, in USD."),
        new("age", "a duration (m, h, d or w), as open:", "age:<7d", "The time since the run started."),
        new("draft", "true or false", "draft:false", "The pull request is a draft (as intake last read it)."),
        new("bot", "true or false", "bot:true", "The author is a service account (Review:RunsList:ServiceAccounts; GitHub apps, *[bot], by default)."),
        new("size", "XS, S, M, L or XL", "size:L,XL", "The size bucket of the counted changed lines."),
        new("checks", "passed, pending, failed, none, off or unknown", "checks:failed",
            "The required checks on the head, as the run last read them (GitHub #282): none is nothing required, off is WaitForChecks off, unknown is not read yet or could not be read (CI unknown). For a run behind the PR head whose reviewed head could not be read, the latest head's checks (GitHub #333)."),
        new("clean", "true or false", "clean:true", "No open finding above the bar and every required check passed on the head."),
        new("behind", "true or false", "behind:true", "The pull request moved on past the reviewed head, and the review has not caught up (a push or a recheck is due)."),
        new("paused", "true or false", "paused:true",
            "Automatic re-review is paused on the pull request (Pause on the run page, or /antiphon pause): pushes start no round until it resumes (GitHub #297)."),
        new("pending", "true or false", "pending:true",
            "A push is waiting for its debounced round (updateDebounceSeconds): the run shows when it starts (GitHub #308)."),
        new("hostapproved", "true or false", "hostapproved:true",
            "A person who may decide the open gate approved the pull request on the code host, and the gate shows it (not dismissed; Review:Policy:AcceptHostApproval, GitHub #333)."),
        new("ignored", "me or a login (wildcards allowed)", "-ignored:me",
            "The person ignores the pull request in their review queue (GitHub #344); your sections leave out what you ignore unless set to show it."),
        new("ignores", "a number, as open:", "ignores:>2", "How many people ignore the pull request (GitHub #344)."),
    ];

    /// <summary>Every qualifier, in <see cref="Reference"/> order.</summary>
    public static readonly IReadOnlyList<string> Qualifiers = Reference.Select(q => q.Qualifier).ToList();

    private static readonly IReadOnlyDictionary<string, ReviewRunStatus[]> Statuses = new Dictionary<string, ReviewRunStatus[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["open"] = [ReviewRunStatus.Queued, ReviewRunStatus.Running, ReviewRunStatus.AwaitingFixes, ReviewRunStatus.AtGate, ReviewRunStatus.Approved,
            ReviewRunStatus.AwaitingMerge, ReviewRunStatus.AwaitingChecks],
        ["queued"] = [ReviewRunStatus.Queued],
        ["running"] = [ReviewRunStatus.Running],
        ["awaiting-fixes"] = [ReviewRunStatus.AwaitingFixes],
        ["at-gate"] = [ReviewRunStatus.AtGate],
        ["approved"] = [ReviewRunStatus.Approved],
        ["awaiting-merge"] = [ReviewRunStatus.AwaitingMerge],
        ["awaiting-checks"] = [ReviewRunStatus.AwaitingChecks],
        ["merged"] = [ReviewRunStatus.Merged],
        ["closed"] = [ReviewRunStatus.Closed],
        ["failed"] = [ReviewRunStatus.Failed],
        ["skipped-budget"] = [ReviewRunStatus.SkippedBudget],
    };

    private static readonly IReadOnlyDictionary<string, ReviewGateKind?> Gates = new Dictionary<string, ReviewGateKind?>(StringComparer.OrdinalIgnoreCase)
    {
        ["approval"] = ReviewGateKind.ApprovalGate,
        ["human-review"] = ReviewGateKind.ReviewGate,
        ["merge"] = ReviewGateKind.MergeGate,
        ["disputed"] = ReviewGateKind.DisputedFindings,
        ["learn"] = ReviewGateKind.LearnProposal,
        ["any"] = null,
    };

    private static readonly string[] Waiting = ["me", "me-personal", "my-team", "anyone", "author", "bot", "@org/team"];
    private static readonly string[] Authored = ["resolved", "unknown"];
    private static readonly string[] Kinds = ["live", "eval", "dry-run"];
    private static readonly string[] Severities = ["blocker", "major", "minor", "nit"];
    private static readonly string[] Sizes = ["XS", "S", "M", "L", "XL"];
    private static readonly string[] ChecksStates = ["passed", "pending", "failed", "none", "off", "unknown"];

    private readonly Node? _root;

    private ReviewRunQuery(string text, Node? root, bool needsTeamMembers = false)
    {
        Text = text;
        _root = root;
        NeedsTeamMembers = needsTeamMembers;
    }

    /// <summary>The query names a team's members (<c>author:@org/team</c> or <c>author:@my-teams</c>), which the caller then reads.</summary>
    public bool NeedsTeamMembers { get; }

    /// <summary>The query as written.</summary>
    public string Text { get; }

    /// <summary>No terms: every run matches.</summary>
    public bool IsEmpty => _root is null;

    /// <summary>Reads <paramref name="text"/>; null or blank is the empty query. Throws <see cref="ReviewQueryException"/>.</summary>
    public static ReviewRunQuery Parse(string? text)
    {
        var tokens = Tokenize(text ?? "");
        if (tokens.Count == 0)
            return new(text ?? "", null);
        var parser = new Parser(tokens, text!.Length);
        var root = parser.Or();
        if (parser.Peek is { } extra)
            throw new ReviewQueryException(extra.Kind == TokenKind.Close ? "A ')' has no '(' before it." : $"Unexpected '{extra.Text}'.", extra.Position);
        var members = tokens.Any(t => t.Kind == TokenKind.Word && t.Text.StartsWith("author:", StringComparison.OrdinalIgnoreCase)
            && t.Text[7..].Split(',').Any(v => v.Trim().StartsWith('@') && !v.Trim().Equals("@me", StringComparison.OrdinalIgnoreCase)));
        return new(text, root, members);
    }

    /// <summary>The problem with <paramref name="text"/>, or null when it reads.</summary>
    public static string? Problem(string? text)
    {
        try
        {
            Parse(text);
            return null;
        }
        catch (ReviewQueryException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>The queries ANDed, each in parentheses; blank ones are left out.</summary>
    public static string Combine(IEnumerable<string?> queries) =>
        string.Join(' ', queries.Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => $"({q!.Trim()})"));

    public bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context) => _root?.Matches(run, context) ?? true;

    private abstract record Node
    {
        public abstract bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context);
    }

    private sealed record And(IReadOnlyList<Node> Parts) : Node
    {
        public override bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context) => Parts.All(p => p.Matches(run, context));
    }

    private sealed record Or(IReadOnlyList<Node> Parts) : Node
    {
        public override bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context) => Parts.Any(p => p.Matches(run, context));
    }

    private sealed record Not(Node Part) : Node
    {
        public override bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context) => !Part.Matches(run, context);
    }

    private sealed record Test(Func<ReviewRunSummaryDto, ReviewQueryContext, bool> Predicate) : Node
    {
        public override bool Matches(ReviewRunSummaryDto run, ReviewQueryContext context) => Predicate(run, context);
    }

    private enum TokenKind { Word, Open, Close, Or, Negate }

    private sealed record Token(TokenKind Kind, string Text, int Position, bool Negated = false, bool Quoted = false);

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '(' || c == ')')
            {
                tokens.Add(new(c == '(' ? TokenKind.Open : TokenKind.Close, c.ToString(), i));
                i++;
                continue;
            }

            var start = i;
            var negated = false;
            if (c == '-' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                negated = true;
                i++;
                if (text[i] == '(')
                {
                    tokens.Add(new(TokenKind.Negate, "-", start));
                    continue;
                }
            }

            var word = new StringBuilder();
            var quoted = text[i] == '"';
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '(' && text[i] != ')')
            {
                if (text[i] == '"')
                {
                    var close = text.IndexOf('"', i + 1);
                    if (close < 0)
                        throw new ReviewQueryException("A quote is not closed.", i);
                    word.Append(text, i + 1, close - i - 1);
                    i = close + 1;
                    continue;
                }

                word.Append(text[i]);
                i++;
            }

            var value = word.ToString();
            tokens.Add(!negated && !quoted && value == "OR"
                ? new(TokenKind.Or, value, start)
                : new(TokenKind.Word, value, start, negated, quoted));
        }

        return tokens;
    }

    private sealed class Parser(List<Token> tokens, int length)
    {
        private int _next;

        public Token? Peek => _next < tokens.Count ? tokens[_next] : null;

        public Node Or()
        {
            var parts = new List<Node> { And() };
            while (Peek is { Kind: TokenKind.Or } or)
            {
                _next++;
                if (Peek is null or { Kind: TokenKind.Close or TokenKind.Or })
                    throw new ReviewQueryException("OR needs a term after it.", or.Position);
                parts.Add(And());
            }

            return parts.Count == 1 ? parts[0] : new Or(parts);
        }

        private Node And()
        {
            var parts = new List<Node>();
            while (Peek is { Kind: not (TokenKind.Close or TokenKind.Or) })
                parts.Add(Unary());
            if (parts.Count == 0)
                throw new ReviewQueryException(Peek is { Kind: TokenKind.Or } or ? "OR needs a term before it." : "A term is missing.",
                    Peek?.Position ?? length);
            return parts.Count == 1 ? parts[0] : new And(parts);
        }

        private Node Unary()
        {
            var token = tokens[_next++];
            switch (token.Kind)
            {
                case TokenKind.Negate:
                    _next++;
                    return new Not(Group(token));
                case TokenKind.Open:
                    return Group(token);
                default:
                    var term = Term(token);
                    return token.Negated ? new Not(term) : term;
            }
        }

        private Node Group(Token open)
        {
            if (Peek is { Kind: TokenKind.Close })
                throw new ReviewQueryException("The parentheses are empty.", open.Position);
            var inner = Or();
            if (Peek is not { Kind: TokenKind.Close })
                throw new ReviewQueryException("A '(' is not closed.", open.Position);
            _next++;
            return inner;
        }
    }

    private static Node Term(Token token)
    {
        var colon = token.Quoted ? -1 : token.Text.IndexOf(':');
        if (colon <= 0 || !token.Text[..colon].All(char.IsAsciiLetter))
            return FreeText(token.Text);
        var name = token.Text[..colon].ToLowerInvariant();
        var value = token.Text[(colon + 1)..].Trim();
        if (!Qualifiers.Contains(name))
            throw new ReviewQueryException($"Unknown qualifier '{name}:'. Use one of: {string.Join(", ", Qualifiers.Select(q => q + ":"))}.",
                token.Position);
        if (value.Length == 0)
            throw new ReviewQueryException($"'{name}:' needs a value.", token.Position);
        try
        {
            return Qualifier(name, value);
        }
        catch (FormatException ex)
        {
            throw new ReviewQueryException($"'{name}:{value}': {ex.Message}", token.Position);
        }
    }

    private static Node FreeText(string text)
    {
        var number = int.TryParse(text.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        return new Test((run, _) =>
            (number is not null && run.Subject.PrNumber == number)
            || Contains(run.Subject.Title, text) || Contains(run.Subject.HeadRef, text) || Contains(run.Subject.Repo, text)
            || Contains(run.Subject.AuthorLogin, text));
    }

    private static Node Qualifier(string name, string value)
    {
        var values = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length == 0)
            throw new FormatException("give a value.");
        return name switch
        {
            "author" => AnyOf(values, Author),
            "openedby" => AnyOf(values, OpenedBy),
            "repo" => AnyOf(values, Repo),
            "org" => AnyOf(values, v => Matching(v, run => [RepoOwner(run.Subject.Repo)])),
            "owner" => AnyOf(values, Owner),
            "authored" => AnyOf(values, AuthoredAs),
            "label" => AnyOf(values, v => Matching(v, run => run.Subject.Labels)),
            "status" => AnyOf(values, v => Statuses.TryGetValue(v, out var statuses)
                ? new Test((run, _) => statuses.Contains(run.Status))
                : throw new FormatException($"use {string.Join(", ", Statuses.Keys)}.")),
            "gate" => AnyOf(values, v => !Gates.TryGetValue(v, out var kind)
                ? throw new FormatException($"use {string.Join(", ", Gates.Keys)}.")
                : kind is { } k ? new Test((run, _) => run.OpenGate?.Kind == k) : new Test((run, _) => run.OpenGate is not null)),
            "waiting" => AnyOf(values, WaitingOn),
            // GitHub #285: eval case runs and dry runs apart from live reviews.
            "kind" => AnyOf(values, v => v.ToLowerInvariant() switch
            {
                "live" => new Test((run, _) => RunKind(run) == "live"),
                "eval" => new Test((run, _) => RunKind(run) == "eval"),
                "dry-run" => new Test((run, _) => RunKind(run) == "dry-run"),
                _ => throw new FormatException($"use {string.Join(", ", Kinds)}."),
            }),
            "severity" => AnyOf(values, v => v.ToLowerInvariant() switch
            {
                "blocker" => new Test((run, _) => run.OpenBlockers > 0),
                "major" => new Test((run, _) => run.OpenMajors > 0),
                "minor" => new Test((run, _) => run.OpenMinors > 0),
                "nit" => new Test((run, _) => run.OpenNits > 0),
                _ => throw new FormatException($"use {string.Join(", ", Severities)}."),
            }),
            "open" => Compare(value, Number, (run, _) => run.OpenFindings),
            "blocker" => Compare(value, Number, (run, _) => run.OpenBlockers),
            "round" => Compare(value, Number, (run, _) => run.Round),
            "cost" => Compare(value, v => Number(v.TrimStart('$')), (run, _) => run.CostUsd),
            "age" => Compare(value, Minutes, (run, context) => (decimal)Math.Max(0, (context.Now - run.StartedAt).TotalMinutes), " with a unit (m, h, d or w)"),
            "draft" => Flag(value, (run, _) => run.Subject.IsDraft),
            "bot" => Flag(value, (run, context) => IsServiceAccount(run.Subject.AuthorLogin, context)),
            // GitHub #283: the required checks' state and the clean mark.
            "checks" => AnyOf(values, v => ChecksStates.FirstOrDefault(s => s.Equals(v, StringComparison.OrdinalIgnoreCase)) is { } state
                ? new Test((run, _) => (run.CurrentChecks?.State ?? "unknown") == state
                                       // GitHub #333: checks that could not be read are unknown too.
                                       || (state == "unknown" && run.CurrentChecks is { Unknown: true }))
                : throw new FormatException($"use {string.Join(", ", ChecksStates)}.")),
            "clean" => Flag(value, (run, _) => run.Clean),
            // GitHub #284: the personal chaser's "push or recheck" lines.
            "behind" => Flag(value, (run, _) => run.BehindHeadSha is not null),
            // GitHub #297: automatic rounds on the PR are paused.
            "paused" => Flag(value, (run, _) => run.Paused is not null),
            // GitHub #308: a debounced round is pending.
            "pending" => Flag(value, (run, _) => run.PendingRound is not null),
            // GitHub #333: an approval on the code host the open gate shows.
            "hostapproved" => Flag(value, (run, _) => run.OpenGate?.HostApproval is { DismissedAt: null }),
            // GitHub #344: the pull request is ignored by the viewer (me) or by a login; ignores: counts the people who ignore it.
            "ignored" => AnyOf(values, Ignored),
            "ignores" => Compare(value, Number, (run, _) => run.IgnoreCount),
            "size" => AnyOf(values, v => Sizes.FirstOrDefault(s => s.Equals(v, StringComparison.OrdinalIgnoreCase)) is { } size
                ? new Test((run, _) => string.Equals(run.Subject.Size, size, StringComparison.OrdinalIgnoreCase))
                : throw new FormatException($"use {string.Join(", ", Sizes)}.")),
            _ => throw new FormatException("is not a qualifier."),
        };
    }

    private static Node AnyOf(string[] values, Func<string, Node> one)
    {
        var parts = values.Select(one).ToList();
        return parts.Count == 1 ? parts[0] : new Or(parts);
    }

    /// <summary>The value as a glob, matched against any of what <paramref name="read"/> gives.</summary>
    private static Node Matching(string value, Func<ReviewRunSummaryDto, IEnumerable<string>> read)
    {
        var glob = Glob(value);
        return new Test((run, _) => read(run).Any(glob.IsMatch));
    }

    private static Node Ignored(string value)
    {
        if (value.TrimStart('@').Equals("me", StringComparison.OrdinalIgnoreCase))
            return new Test((run, _) => run.IgnoredByMe);
        var glob = Glob(value.TrimStart('@'));
        return new Test((run, _) => run.IgnoredBy.Any(i => glob.IsMatch(i.Login)));
    }

    private static Node Repo(string value) => value.Contains('/')
        ? Matching(value, run => [run.Subject.Repo])
        : Matching(value, run => [RepoName(run.Subject.Repo)]);

    private static Node Author(string value) => Person(value, run => run.Subject.AuthorLogin);

    // GitHub #346: openedby: tests the account that opened the pull request, as author: tests the (resolved) author.
    private static Node OpenedBy(string value) => Person(value, run => run.Subject.OpenedByLogin);

    private static Node Person(string value, Func<ReviewRunSummaryDto, string> who)
    {
        if (!value.StartsWith('@'))
        {
            var glob = Glob(value);
            return new Test((run, _) => glob.IsMatch(who(run)));
        }

        var team = value[1..];
        if (team.Equals("me", StringComparison.OrdinalIgnoreCase))
            return new Test((run, context) => context.ViewerLogin is { } me && who(run).Equals(me, StringComparison.OrdinalIgnoreCase));
        if (team.Equals("my-teams", StringComparison.OrdinalIgnoreCase))
            return new Test((run, context) => context.ViewerTeams.Any(t => Members(context, t).Contains(who(run))));
        if (!team.Contains('/'))
        {
            // GitHub #280 follow-up: @name with no org is a team's slug when a known team has it, else a login with a stray @ (which
            // used to match nothing).
            var login = Glob(team);
            return new Test((run, context) => KnownTeam(context, team)
                ? Members(context, team).Contains(who(run))
                : login.IsMatch(who(run)));
        }

        return new Test((run, context) => Members(context, team).Contains(who(run)));
    }

    private static bool KnownTeam(ReviewQueryContext context, string team) =>
        context.TeamMembers.ContainsKey(TeamKey(team)) || context.TeamMembers.Keys.Any(key => SameTeam(key, team));

    private static Node AuthoredAs(string value) => value.ToLowerInvariant() switch
    {
        "unknown" => new Test((run, _) => string.Equals(run.Subject.AuthorResolvedBy, ReviewAuthorResolution.Unknown, StringComparison.OrdinalIgnoreCase)),
        "resolved" => new Test((run, _) => !string.Equals(run.Subject.AuthorResolvedBy, ReviewAuthorResolution.Unknown, StringComparison.OrdinalIgnoreCase)),
        _ => throw new FormatException($"use {string.Join(", ", Authored)}."),
    };

    private static Node Owner(string value)
    {
        // GitHub #361: no owner team resolved.
        if (value.Equals("none", StringComparison.OrdinalIgnoreCase))
            return new Test((run, _) => run.Subject.Owners.All(o => o.Kind != "Team"));
        if (!value.StartsWith('@'))
        {
            var glob = Glob(value);
            return new Test((run, _) => run.Subject.Owners.Any(o => o.Kind == "User" && glob.IsMatch(o.Name.TrimStart('@'))));
        }

        var team = value[1..];
        if (team.Equals("my-teams", StringComparison.OrdinalIgnoreCase))
            return new Test((run, context) => run.Subject.Owners.Any(o => o.Kind == "Team" && context.ViewerTeams.Any(t => SameTeam(o.Name, t))));
        return new Test((run, _) => run.Subject.Owners.Any(o => o.Kind == "Team" && SameTeam(o.Name, team)));
    }

    /// <summary>GitHub #285: <c>eval</c> (an eval case run), <c>dry-run</c> (a dry run that is not an eval) or <c>live</c>.</summary>
    public static string RunKind(ReviewRunSummaryDto run) => run.Eval is not null ? "eval" : run.DryRun ? "dry-run" : "live";

    private static Node WaitingOn(string value) => value.StartsWith('@') && value.Length > 1
        // GitHub #285: a person on that owner team (the queue's "Waiting for @org/team" sections).
        ? new Test((run, _) => (run.WaitingOn == ReviewWaitingOn.Humans || run.OpenGate is not null)
            && run.Subject.Owners.Any(o => o.Kind == "Team" && SameTeam(o.Name, value[1..])))
        : value.ToLowerInvariant() switch
    {
        "me" => new Test((run, context) => context.ViewerLogin is { } me
            && ((run.OpenGate is { } gate && (string.Equals(gate.AssigneeLogin, me, StringComparison.OrdinalIgnoreCase)
                    || gate.AddressedTo.Contains(me, StringComparer.OrdinalIgnoreCase)))
                || (run.WaitingOn == ReviewWaitingOn.Author && run.Subject.AuthorLogin.Equals(me, StringComparison.OrdinalIgnoreCase)))),
        "me-personal" => new Test((run, context) => context.ViewerLogin is { } me && ReviewRunSections.ForMe(run, me)),
        "my-team" => new Test((run, context) => (run.WaitingOn == ReviewWaitingOn.Humans || run.OpenGate is not null)
            && (run.ViewerTeams is { Count: > 0 }
                || run.Subject.Owners.Any(o => o.Kind == "Team" && context.ViewerTeams.Any(t => SameTeam(o.Name, t))))),
        "anyone" => new Test((run, _) => run.WaitingOn == ReviewWaitingOn.Humans),
        "author" => new Test((run, _) => run.WaitingOn == ReviewWaitingOn.Author),
        "bot" => new Test((run, _) => run.WaitingOn == ReviewWaitingOn.Bot),
        _ => throw new FormatException($"use {string.Join(", ", Waiting)}."),
    };

    private static Node Flag(string value, Func<ReviewRunSummaryDto, ReviewQueryContext, bool> read) => value.ToLowerInvariant() switch
    {
        "true" or "yes" => new Test(read),
        "false" or "no" => new Test((run, context) => !read(run, context)),
        _ => throw new FormatException("use true or false."),
    };

    /// <summary><c>&gt;N</c>, <c>&gt;=N</c>, <c>&lt;N</c>, <c>&lt;=N</c>, <c>N</c> or <c>N..M</c> (both ends included).</summary>
    private static Node Compare(string value, Func<string, decimal> parse, Func<ReviewRunSummaryDto, ReviewQueryContext, decimal> read, string unit = "")
    {
        decimal Read(string text)
        {
            try
            {
                return parse(text.Trim());
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new FormatException($"'{text}' is not a number{unit}.");
            }
        }

        var range = value.IndexOf("..", StringComparison.Ordinal);
        if (range > 0)
        {
            var (low, high) = (Read(value[..range]), Read(value[(range + 2)..]));
            return new Test((run, context) => read(run, context) is var x && x >= low && x <= high);
        }

        var (op, rest) = value.StartsWith(">=") ? (">=", value[2..]) : value.StartsWith("<=") ? ("<=", value[2..])
            : value.StartsWith('>') ? (">", value[1..]) : value.StartsWith('<') ? ("<", value[1..]) : value.StartsWith('=') ? ("=", value[1..]) : ("=", value);
        var limit = Read(rest);
        return op switch
        {
            ">" => new Test((run, context) => read(run, context) > limit),
            ">=" => new Test((run, context) => read(run, context) >= limit),
            "<" => new Test((run, context) => read(run, context) < limit),
            "<=" => new Test((run, context) => read(run, context) <= limit),
            _ => new Test((run, context) => read(run, context) == limit),
        };
    }

    private static decimal Number(string text) => decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture);

    /// <summary>A duration such as <c>90m</c>, <c>4h</c>, <c>7d</c> or <c>2w</c>, in minutes.</summary>
    private static decimal Minutes(string text)
    {
        if (text.Length < 2)
            throw new FormatException();
        var number = decimal.Parse(text[..^1], NumberStyles.Number, CultureInfo.InvariantCulture);
        return char.ToLowerInvariant(text[^1]) switch
        {
            'm' => number,
            'h' => number * 60,
            'd' => number * 60 * 24,
            'w' => number * 60 * 24 * 7,
            _ => throw new FormatException(),
        };
    }

    private static IReadOnlySet<string> Members(ReviewQueryContext context, string team) =>
        context.TeamMembers.TryGetValue(TeamKey(team), out var members) ? members
        : context.TeamMembers.FirstOrDefault(entry => SameTeam(entry.Key, team)).Value ?? new HashSet<string>();

    /// <summary>A team as <c>org/slug</c>, lower case, with no <c>@</c>.</summary>
    public static string TeamKey(string team) => team.Trim().TrimStart('@').ToLowerInvariant();

    /// <summary>The same team: <c>org/slug</c> both, or a bare slug matching the other's slug.</summary>
    private static bool SameTeam(string a, string b)
    {
        var (x, y) = (TeamKey(a), TeamKey(b));
        return x == y || (!x.Contains('/') && y.EndsWith("/" + x, StringComparison.Ordinal)) || (!y.Contains('/') && x.EndsWith("/" + y, StringComparison.Ordinal));
    }

    private static bool IsServiceAccount(string login, ReviewQueryContext context) =>
        (context.ServiceAccounts.Count > 0 ? context.ServiceAccounts : DefaultServiceAccounts).Any(glob => Glob(glob).IsMatch(login));

    private static string RepoOwner(string repo) => repo.Split('/')[0];

    private static string RepoName(string repo) => repo[(repo.IndexOf('/') + 1)..];

    private static bool Contains(string? text, string term) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>A case-insensitive whole-value glob: <c>*</c> is any run of characters, <c>?</c> one.</summary>
    public static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim().TrimStart('@')).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}
