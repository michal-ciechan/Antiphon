using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #382: the pull request's own commits, read from the code host at most once per sync and only when a reply needs them. A
/// host that cannot list them, or fails, backs nothing (<see cref="CommitsAsync"/> is null). GitHub #388: the second judge also reads
/// commits and pull requests a reply names outside this one.
/// </summary>
/// <param name="iterations">Reads the run's iterations, once and only for <see cref="CommitsAfterAsync"/>: they say which head a finding was raised on.</param>
public sealed class ReviewPullRequestCommits(ICodeHost host, CodeHostTarget target, Func<CancellationToken, Task<List<ReviewIteration>>>? iterations = null)
{
    private List<ReviewIteration>? _iterations;
    private CodeHostPullRequest? _pr;
    private IReadOnlyList<CodeHostCommit>? _commits;
    private bool _read;
    private readonly Dictionary<string, AuthorCommitChange?> _changes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The commits between the live base and head; null when they could not be read.</summary>
    public async Task<IReadOnlyList<CodeHostCommit>?> CommitsAsync(CancellationToken ct)
    {
        if (_read)
            return _commits;
        _read = true;
        try
        {
            // The live head: a reply that names a commit is often written before the next push reaches the run.
            using (CodeHostCallContext.LiveReads())
                _pr = await host.GetPullRequestAsync(target, ct);
            _commits = await host.ListCommitsAsync(target, _pr.BaseSha, _pr.HeadSha, ct);
        }
        catch (CodeHostException)
        {
            _commits = null;
        }

        return _commits;
    }

    /// <summary>What <paramref name="commit"/> changed (a merge keeps only what the base side did not bring); null when it could not be read.</summary>
    public async Task<AuthorCommitChange?> ChangeAsync(CodeHostCommit commit, CancellationToken ct)
    {
        if (_changes.TryGetValue(commit.Sha, out var known))
            return known;
        try
        {
            return _changes[commit.Sha] = (await ReviewAuthorChange.ReadAsync(host, target, _pr!.BaseSha, [commit], ct)).FirstOrDefault();
        }
        catch (CodeHostException)
        {
            return _changes[commit.Sha] = null;
        }
    }

    /// <summary>GitHub #388: the pull request's commits made after <paramref name="finding"/> was raised; every one when that is not known.</summary>
    public async Task<IReadOnlyList<CodeHostCommit>?> CommitsAfterAsync(ReviewFinding finding, CancellationToken ct)
    {
        if (await CommitsAsync(ct) is not { } listed || iterations is null)
            return _commits;
        _iterations ??= await iterations(ct);
        if (ReviewFixVerifySteps.RaisedAt(_iterations, finding, int.MaxValue)?.Head is not { } sha)
            return listed;
        // The reviewed head and its ancestors are what the finding was raised on; a rewritten head is in no list and leaves every commit.
        var parents = listed.GroupBy(c => c.Sha, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Parents, StringComparer.OrdinalIgnoreCase);
        var before = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>([sha]);
        while (stack.TryPop(out var at))
        {
            if (before.Add(at) && parents.TryGetValue(at, out var up))
                foreach (var parent in up)
                    stack.Push(parent);
        }

        return listed.Where(c => !before.Contains(c.Sha)).ToList();
    }

    /// <summary>GitHub #388: a commit of the repository that is not in this pull request, and its change; null when the host does not have it.</summary>
    public async Task<AuthorCommitChange?> OutsideChangeAsync(string sha, CancellationToken ct)
    {
        if (_changes.TryGetValue(sha, out var known))
            return known;
        try
        {
            var repository = target with { PrNumber = null, BaseRef = null, HeadRef = null };
            var commit = (await host.ListCommitsAsync(repository, $"{sha}^", sha, ct))?.LastOrDefault(c => c.Sha.StartsWith(sha, StringComparison.OrdinalIgnoreCase));
            return _changes[sha] = commit is null ? null
                : (await ReviewAuthorChange.ReadAsync(host, repository, commit.Parents.FirstOrDefault() ?? commit.Sha, [commit], ct)).FirstOrDefault();
        }
        catch (CodeHostException)
        {
            return _changes[sha] = null;
        }
    }

    /// <summary>GitHub #388: the state of another pull request, of this repository or (<paramref name="repo"/>) another; null when it could not be read.</summary>
    public async Task<CodeHostPullRequestState?> StateOfAsync(string? repo, int number, CancellationToken ct)
    {
        try
        {
            var other = target with { PrNumber = number, BaseRef = null, HeadRef = null };
            if (repo is not null && !string.Equals(repo, target.Repo, StringComparison.OrdinalIgnoreCase))
                other = other with { Repo = repo, Repository = null, LocalPath = null };
            return (await host.GetPullRequestAsync(other, ct)).State;
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    public string Repo => target.Repo;
    public int? PrNumber => target.PrNumber;

    /// <summary>The pull request's web address, once <see cref="CommitsAsync"/> has read it.</summary>
    public string? Url => _pr?.Url;
}

/// <summary>
/// GitHub #382: what a classified reply is recorded as once it is held against the pull request. The classifier reads text only, so its
/// "fixed" is the reply's word. It is recorded as <see cref="ReviewReplyIntent.Fixed"/> only when the reply names a commit of this pull
/// request that changes the finding's file. Any other is <see cref="ReviewReplyIntent.FixClaimed"/>, whatever its confidence: the finding
/// is WillFix and the next fix check decides. The classifier's own answer stays on the event and the learn signal. GitHub #383: a reply
/// that asks another account for the change, or an agent's note that it has not made it, is <see cref="ReviewReplyIntent.Requested"/>.
/// GitHub #385: only the author's side claims a fix; the same words from a reviewer or another review bot are not one. GitHub #386: a
/// commit that only changes the rule's configuration is a by-design answer (<see cref="ReviewRuleExemptions"/>).
/// </summary>
public static partial class ReviewReplyClaims
{
    /// <summary>The most commits of one reply looked up.</summary>
    private const int MaxCited = 5;

    [GeneratedRegex(@"(?<![0-9A-Za-z_-])[0-9a-f]{7,40}(?![0-9A-Za-z_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShaLike();

    [GeneratedRegex(@"^(?:@(?<who>[A-Za-z0-9][A-Za-z0-9-]*(?:/[A-Za-z0-9][A-Za-z0-9-]*)?(?:\[bot\])?)[\s,:]*)+", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingMentions();

    // "fix pushed in ..." is news about a fix, not a request for one.
    [GeneratedRegex(@"^(?:(?:please|pls|kindly|can you|could you|would you|will you)[\s,]+)*(?:please\s+)?(?:fix|make|update|add|change|remove|address|apply|implement|handle|rename|move|"
        + @"replace|delete|revert|correct|resolve|do|take care of)\b(?!\s+(?:is|was|has|pushed|landed|merged|in|at|by|via|coming|incoming|for)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksForChange();

    [GeneratedRegex(@"\b(?:always|never|from now on|in future|every (?:pr|pull request))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandingWords();

    [GeneratedRegex(@"\b(?:working on (?:this|your|the|that|it)\b|looking into (?:this|your|the|that|it)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkingOnIt();

    [GeneratedRegex(@"\b(?:(?:have|has|did) not|haven['\u2019]?t|hasn['\u2019]?t|didn['\u2019]?t)\s+(?:yet\s+)?(?:chang|modif|touch|edit|updat|ma[dk]e any)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NothingChanged();

    private const int MaxRequestChars = 300;

    [GeneratedRegex(@"^\s*\|?(?=[^\n]*\|)[^\n]*\b(?:resolved|fixed|addressed|open|outstanding|unresolved|pending|outdated)\b[^\n]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex StatusRow();

    [GeneratedRegex(@"\?|\b(?:please|pls|could (?:we|you)|can (?:we|you)|should be|needs? to)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksFor();

    [GeneratedRegex(@"\b(?:agreed?|good catch|valid|confirmed|makes sense|same here)\b|\+1", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Agrees();

    /// <summary>
    /// GitHub #385: who <paramref name="login"/> is to the pull request. The two account lists are the team's word and come first, but a
    /// GitHub app that opened the pull request is its author.
    /// </summary>
    public static ReviewReplyRole RoleOf(string login, ReviewReplyIntentSettings settings, Func<string, bool> isAuthor) =>
        Listed(login, settings.IgnoreAccounts) ? ReviewReplyRole.ReviewBot
        : Listed(login, settings.AgentAccounts) ? ReviewReplyRole.Agent
        : isAuthor(login) ? ReviewReplyRole.Author
        : login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) ? ReviewReplyRole.ReviewBot
        : ReviewReplyRole.Reviewer;

    /// <summary>
    /// GitHub #385: another review bot's status table, or anything from an ignored account, points at findings and claims nothing. It is
    /// recorded as other with no model call. The next fix check looks at every open finding anyway.
    /// </summary>
    internal static ReviewReplyClassification? PointerPath(ReviewPendingReply reply, ReviewReplyIntentSettings settings) =>
        Listed(reply.Comment.AuthorLogin, settings.IgnoreAccounts)
            ? Pointer($"@{reply.Comment.AuthorLogin} is in ReplyIntent:IgnoreAccounts; its replies are not read.")
        : reply.Role == ReviewReplyRole.ReviewBot && StatusRow().Count(reply.Comment.Body) > 1
            ? Pointer($"A status table from @{reply.Comment.AuthorLogin}, not the author's word; the next fix check decides.") : null;

    private static ReviewReplyClassification Pointer(string note) =>
        new(ReviewReplyIntent.Other, false, null, null, null, null, ReviewReplyIntents.RegexClassifier) { Note = note };

    // The author, their agent, or a person of the team (or an app) whose commits are in the pull request.
    private static async Task<bool> MayClaimAsync(ReviewPendingReply reply, ReviewPullRequestCommits? commits, CancellationToken ct)
    {
        if (reply.Role is null or ReviewReplyRole.Author or ReviewReplyRole.Agent)
            return true;
        if (reply.Comment.AuthorAssociation is { } association && reply.Role == ReviewReplyRole.Reviewer && !ReviewPoller.TrustedAssociations.Contains(association))
            return false;
        return commits is not null && await commits.CommitsAsync(ct) is { } listed
            && listed.Any(c => new[] { c.Author?.Login, c.Committer?.Login }.Any(l => l is not null && SameAccount(l, reply.Comment.AuthorLogin)));
    }

    /// <summary>GitHub #385: a fix read from somebody who cannot claim one: what they said, when it is plain, else other.</summary>
    private static ReviewReplyClassification NotTheirs(ReviewPendingReply reply, ReviewReplyClassification reading)
    {
        var answer = ReviewReplyIntents.AnswerText(reply.Comment.Body);
        var who = $"@{reply.Comment.AuthorLogin} is not the author and has no commit in this pull request, so this is not a fix claim";
        return reply.Role == ReviewReplyRole.Reviewer && AsksFor().IsMatch(answer) ? reading.As(ReviewReplyIntent.Requested, $"{who}; it asks for the change.")
            : reply.Role == ReviewReplyRole.Reviewer && Agrees().IsMatch(answer) ? reading.As(ReviewReplyIntent.Accepted, $"{who}; it agrees with the finding.")
            : reading.As(ReviewReplyIntent.Other, $"{who}.");
    }

    /// <summary>
    /// GitHub #383: a reply that is plainly a request, or an agent's note that it has started, is read without a model: it opens with a
    /// mention of another account and then asks for a change, or an agent account says it is working on it. Null for any other reply.
    /// </summary>
    internal static ReviewReplyClassification? RequestPath(CodeHostThreadComment comment, ReviewReplyIntentSettings settings)
    {
        var answer = ReviewReplyIntents.AnswerText(comment.Body);
        if (IsAgent(comment.AuthorLogin, settings) && WorkingOnIt().IsMatch(answer) && !ReviewReplyIntents.SaysDone(answer))
            return Request(comment.AuthorLogin, $"@{comment.AuthorLogin} says it is working on the change.");
        return Mentioned(comment) is { } to && to.Asked.Length <= MaxRequestChars && AsksForChange().IsMatch(to.Asked) && !StandingWords().IsMatch(to.Asked)
            ? Request(to.Who, $"Asks @{to.Who} to make the change.") : null;

        static ReviewReplyClassification Request(string who, string note) =>
            new(ReviewReplyIntent.Requested, false, null, null, null, null, ReviewReplyIntents.RegexClassifier) { RequestedFrom = who, Note = note };
    }

    /// <summary>
    /// GitHub #383: why a reading of fixed is a request instead: the reply speaks to another account and does not say the change is done,
    /// or an agent account says it changed nothing. Null when it may be a claim.
    /// </summary>
    private static (string? From, string Note)? NotAClaim(CodeHostThreadComment comment, ReviewReplyIntentSettings settings)
    {
        if (Mentioned(comment) is { } to && !ReviewReplyIntents.SaysDone(to.Asked))
            return (to.Who, $"The reply speaks to @{to.Who} and does not say the change is made.");
        var answer = ReviewReplyIntents.AnswerText(comment.Body);
        return IsAgent(comment.AuthorLogin, settings) && (NothingChanged().IsMatch(answer) || WorkingOnIt().IsMatch(answer) && !ReviewReplyIntents.SaysDone(answer))
            ? (comment.AuthorLogin, $"@{comment.AuthorLogin} says it has not made the change.") : null;
    }

    /// <summary>The last account a reply opens by naming, other than its own author, and what follows the names.</summary>
    internal static (string Who, string Asked)? Mentioned(CodeHostThreadComment comment)
    {
        var answer = ReviewReplyIntents.AnswerText(comment.Body);
        var lead = LeadingMentions().Match(answer);
        if (!lead.Success)
            return null;
        var who = lead.Groups["who"].Captures.Select(c => c.Value).LastOrDefault(w => !SameAccount(w, comment.AuthorLogin));
        return who is null ? null : (who, answer[lead.Length..].Trim());
    }

    /// <summary>GitHub #383: a coding agent's account: one of <c>ReplyIntent:AgentAccounts</c>, or a GitHub app (<c>[bot]</c>).</summary>
    internal static bool IsAgent(string login, ReviewReplyIntentSettings settings) =>
        login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) || Listed(login, settings.AgentAccounts);

    /// <summary>Whether <paramref name="login"/> matches one of <paramref name="accounts"/> (globs), with or without <c>[bot]</c>.</summary>
    internal static bool Listed(string login, IReadOnlyList<string>? accounts) =>
        (accounts ?? []).Any(a => !string.IsNullOrWhiteSpace(a) && Regex.IsMatch(ReviewThreadSync.Bare(login),
            "^" + Regex.Escape(ReviewThreadSync.Bare(a).TrimStart('@')).Replace("\\*", ".*", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    private static bool SameAccount(string a, string b) =>
        string.Equals(ReviewThreadSync.Bare(a), ReviewThreadSync.Bare(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GitHub #383: the request for a fix a finding is still waiting on: the latest reply read as one, unless a later reply says the fix is
    /// made, disputed or put off, or the finding is no longer open.
    /// </summary>
    public static ReviewFindingEvent? PendingRequest(ReviewFinding finding)
    {
        if (!ReviewRoundsPolicy.OpenStatuses.Contains(finding.Status))
            return null;
        var asked = finding.Events.Where(e => e.Intent is not null and not (ReviewReplyIntent.Question or ReviewReplyIntent.Other
                or ReviewReplyIntent.Accepted or ReviewReplyIntent.StandingInstruction))
            .OrderByDescending(e => e.CreatedAt).TakeWhile(e => e.Intent == ReviewReplyIntent.Requested).ToList();
        // The person who asked, not the agent's "I am working on it" that followed.
        return asked.FirstOrDefault(e => e.RequestedFrom is null || !SameAccount(e.RequestedFrom, e.ActorLogin)) ?? asked.FirstOrDefault();
    }

    /// <summary>Settles each of <paramref name="classified"/> that says fixed; the others are returned as they are.</summary>
    /// <param name="commits">The pull request's commits; null when there is no code host to ask, which backs nothing.</param>
    public static async Task<IReadOnlyDictionary<string, ReviewReplyClassification>> SettleAsync(IReadOnlyList<ReviewPendingReply> replies,
        IReadOnlyDictionary<string, ReviewReplyClassification> classified, ReviewReplyIntentSettings settings, ReviewPullRequestCommits? commits,
        CancellationToken ct)
    {
        var settled = new Dictionary<string, ReviewReplyClassification>(classified, StringComparer.Ordinal);
        foreach (var reply in replies)
        {
            if (!settled.TryGetValue(reply.Comment.CommentId, out var reading))
                continue;
            // GitHub #388: an option recorded as FixClaim is held to the same rules, and stays a claim whatever backs it.
            if (reading.Outcome is ReviewReplyIntent.Fixed or ReviewReplyIntent.FixClaimed)
                settled[reply.Comment.CommentId] = await FixedAsync(reply, reading, settings, commits, ct);
            else if (reading.Outcome is ReviewReplyIntent.WillFix or ReviewReplyIntent.PartlyFixed && reply.Role == ReviewReplyRole.ReviewBot)
                settled[reply.Comment.CommentId] = NotTheirs(reply, reading);
            else if (reading.Outcome == ReviewReplyIntent.PartlyFixed)
                settled[reply.Comment.CommentId] = Partly(reply, reading);
            else if (reading is { Outcome: ReviewReplyIntent.Requested, RequestedFrom: null })
                settled[reply.Comment.CommentId] = reading with
                {
                    RequestedFrom = Mentioned(reply.Comment)?.Who ?? (IsAgent(reply.Comment.AuthorLogin, settings) ? reply.Comment.AuthorLogin : null),
                };
        }

        return settled;
    }

    private static async Task<ReviewReplyClassification> FixedAsync(ReviewPendingReply reply, ReviewReplyClassification reading,
        ReviewReplyIntentSettings settings, ReviewPullRequestCommits? commits, CancellationToken ct)
    {
        if (NotAClaim(reply.Comment, settings) is { } request)
            return reading.As(ReviewReplyIntent.Requested, request.Note) with { RequestedFrom = request.From };
        if (!await MayClaimAsync(reply, commits, ct))
            return NotTheirs(reply, reading);
        // GitHub #384: a commit backs the part that is fixed, not the part the reply says is left.
        if (ReviewReplyIntents.SaysPartly(reply.Comment.Body))
            return Partly(reply, reading);
        var (backed, note, exemption) = await EvidenceAsync(reply, commits, ct);
        if (exemption is not null)
            return reading.As(ReviewReplyIntent.ByDesign, note) with
            {
                // Offered as a standing instruction (GitHub #190): a person approves it before any check changes.
                StandingInstruction = true,
                Scope = ReviewInstructionScope.Path,
                ScopePath = exemption.Glob ?? ReviewReplyIntents.PathGlob(reply.Finding.FilePath),
                Instruction = $"Do not raise \"{reply.Finding.Title}\" on these files: they are {exemption.Describe()}.",
            };
        if (backed)
            return reading with { Note = note };
        if (reading.Classifier == ReviewReplyIntents.ModelClassifier && settings.FixedMinConfidence is { } bar && (reading.Confidence ?? 0) < bar)
            return reading.As(ReviewReplyIntent.Other, string.Create(CultureInfo.InvariantCulture,
                $"Read as fixed at p={reading.Confidence ?? 0:0.00}, below ReplyIntent:FixedMinConfidence ({bar:0.00}). {note}"));
        return reading.As(ReviewReplyIntent.FixClaimed, note);
    }

    private static ReviewReplyClassification Partly(ReviewPendingReply reply, ReviewReplyClassification reading) =>
        reading.As(ReviewReplyIntent.PartlyFixed, ReviewReplyIntents.RemainingOf(reply.Comment.Body) is { } left
            ? $"Left open: {left}" : "The reply does not say what is left; the finding stays open.");

    private static async Task<(bool Backed, string Note, ReviewRuleExemption? Exemption)> EvidenceAsync(ReviewPendingReply reply, ReviewPullRequestCommits? commits, CancellationToken ct)
    {
        var cited = CitedCommits(reply.Comment.Body);
        if (cited.Count == 0)
            return (false, "The reply names no commit; the next fix check decides.", null);
        if (commits is null || await commits.CommitsAsync(ct) is not { } listed)
            return (false, "The commit it names could not be checked; the next fix check decides.", null);
        var own = cited.Select(sha => listed.FirstOrDefault(c => c.Sha.StartsWith(sha, StringComparison.OrdinalIgnoreCase)))
            .OfType<CodeHostCommit>().DistinctBy(c => c.Sha).ToList();
        if (own.Count == 0)
            return (false, $"`{ReviewIntake.Short(cited[0])}` is not a commit of this pull request; the next fix check decides.", null);
        var file = reply.Finding.FilePath;
        ReviewRuleExemption? exemption = null;
        foreach (var commit in file.Length > 0 ? own : [])
        {
            if (await commits.ChangeAsync(commit, ct) is not { } change)
                continue;
            if (change.Sections.ContainsKey(file))
                return (true, $"`{ReviewIntake.Short(commit.Sha)}` is in this pull request and changes `{file}`.", null);
            exemption ??= ReviewRuleExemptions.Of(change, file);
        }

        if (exemption is not null)
            return (false, $"`{ReviewIntake.Short(exemption.Sha)}` changes only rule configuration (`{exemption.Config}`), not `{file}`: an exemption, not a fix.", exemption);
        return (false, file.Length == 0 ? "The finding names no file to check the commit against; the next fix check decides."
            : $"`{ReviewIntake.Short(own[0].Sha)}` does not change `{file}`; the next fix check decides.", null);
    }

    /// <summary>What the reply's own text (quoted lines left out) names that could be a commit. Only a commit of the pull request counts.</summary>
    internal static IReadOnlyList<string> CitedCommits(string? text) =>
        ShaLike().Matches(ReviewReplyIntents.AnswerText(text)).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxCited).ToList();
}
