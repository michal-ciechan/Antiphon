using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #190: a new reply on Antiphon's own finding thread, waiting to be classified.</summary>
public sealed record ReviewPendingReply(ReviewFinding Finding, CodeHostThreadComment Comment)
{
    /// <summary>GitHub #385: who wrote it, for this pull request; null when the caller does not know, which holds no claim against it.</summary>
    public ReviewReplyRole? Role { get; init; }

    /// <summary>GitHub #388: the whole thread the reply is on, for the second judge; null shows it the finding's own events.</summary>
    public IReadOnlyList<CodeHostThreadComment>? Thread { get; init; }
}

/// <summary>GitHub #385: who a reply's author is to the pull request. Only the author's side can say a finding is fixed.</summary>
public enum ReviewReplyRole
{
    /// <summary>The pull request's author: who opened it, or the person it was opened for.</summary>
    Author,

    /// <summary>A coding agent acting for the author (<c>ReplyIntent:AgentAccounts</c>).</summary>
    Agent,

    /// <summary>Another review bot: a GitHub app that is not one of the agents, or an account in <c>ReplyIntent:IgnoreAccounts</c>.</summary>
    ReviewBot,

    /// <summary>Anybody else: a reviewer, a teammate, a passer-by.</summary>
    Reviewer,
}

/// <summary>
/// GitHub #190: what a reply means. <see cref="Action"/> is the finding event's action, which keeps the status effects of
/// GitHub #64 (fixed: WillFix; false positive or by design: Disputed) and GitHub #254 (deferred: Deferred, for a trusted person on a
/// non-blocker). GitHub #382: a promised fix is a WillFix event, and a fix nothing backs yet is a plain reply that leaves the finding
/// WillFix. Accepted changes no status by default; <see cref="ReviewReplyEffects"/> applies what each reading does.
/// </summary>
public sealed record ReviewReplyClassification(
    ReviewReplyIntent Outcome,
    bool StandingInstruction,
    double? Confidence,
    string? Instruction,
    ReviewInstructionScope? Scope,
    string? ScopePath,
    string Classifier)
{
    public string? Chain { get; init; }
    public string? Provider { get; init; }
    public string? Model { get; init; }

    /// <summary>GitHub #382: what the classifier answered, when a rule recorded something else as <see cref="Outcome"/>.</summary>
    public ReviewReplyIntent? Pick { get; init; }

    /// <summary>GitHub #382: why the rule changed the reading, or what backs it.</summary>
    public string? Note { get; init; }

    /// <summary>GitHub #383: who the reply asks to make the change; null when it names nobody.</summary>
    public string? RequestedFrom { get; init; }

    /// <summary>GitHub #388: the hash of the outcomes offered; null for the built-in list.</summary>
    public string? OptionSet { get; init; }

    /// <summary>GitHub #388: the outcome's name in <see cref="OptionSet"/>; null for the built-in list.</summary>
    public string? Option { get; init; }

    /// <summary>GitHub #388: the first reading against the bar, and the judge's; null when no bar applied.</summary>
    public ReviewReplyJudgement? Judgement { get; init; }

    /// <summary>This reading recorded as <paramref name="outcome"/> for <paramref name="note"/>, with the classifier's answer kept.</summary>
    internal ReviewReplyClassification As(ReviewReplyIntent outcome, string note) =>
        this with { Outcome = outcome, Note = note, Pick = outcome == Outcome ? Pick : Pick ?? Outcome };

    public ReviewFindingAction Action => Classifier == ReviewReplyIntents.ScopeClassifier
        ? ReviewFindingAction.Dispute : ReviewReplyIntents.ActionOf(Outcome);
}

/// <summary>GitHub #387: the model calls one classification made, and which replies got no answer because the chain failed.</summary>
public sealed class ReviewReplyIntentTrace
{
    public List<DecisionCall> Calls { get; } = [];

    /// <summary>Why the chain gave no answer; null when it always did.</summary>
    public string? Failure { get; private set; }

    /// <summary>The comment ids the failed calls asked about; production reads them with the regexes.</summary>
    public HashSet<string> Unanswered { get; } = new(StringComparer.Ordinal);

    internal void Failed(DecisionChainException failure, IEnumerable<ReviewPendingReply> asked)
    {
        Calls.AddRange(failure.Calls);
        Failure ??= failure.Message;
        Unanswered.UnionWith(asked.Select(r => r.Comment.CommentId));
    }
}

/// <summary>
/// GitHub #190: classifies people's replies on Antiphon's finding threads with a decision model instead of three regexes. An
/// unambiguous reply (the regexes read "fixed" or "by design" in one short sentence) is the fast path: no model call. The rest
/// are asked in one batched decision request, three questions per reply: the outcome (a choice), whether it also gives a
/// standing instruction (yes/no), and where an instruction applies (a choice). A standing-instruction or wrong-direction reply
/// keeps its instruction text and scope. A refused answer, or a chain that fails, falls back to the regexes (today's
/// behaviour). Each classification becomes a <see cref="ReviewLearnSignal"/> (<see cref="Signal"/>).
/// </summary>
public static class ReviewReplyIntents
{
    public const string ModelClassifier = "model";
    public const string RegexClassifier = "regex";
    internal const string ScopeClassifier = "regex-scope";
    public const string FallbackClassifier = "regex-fallback";
    public const string UserClassifier = "user";

    public const string SignalKind = "reply-intent";
    public const string CorrectionKind = "reply-intent-correction";

    private const int MaxInstructionChars = 4000;
    private const int MaxStateChars = 1500;

    /// <summary>
    /// The outcomes the classifier chooses from, with what each is recorded as. GitHub #382: a fix that is done, a fix that is promised
    /// and a request for one are separate answers.
    /// </summary>
    internal static readonly IReadOnlyList<(DecisionOption Option, ReviewReplyIntent Intent)> OutcomeOptions =
    [
        (new("fixed", "The reply says the finding is already fixed in this pull request. A plan, a promise or a request is not this."), ReviewReplyIntent.Fixed),
        (new("partly_fixed", "The reply says part of the finding is fixed and part is not, or fixes it for some places only."), ReviewReplyIntent.PartlyFixed),
        (new("will_fix", "The reply promises or plans a fix that is not done yet, in this pull request or in another one."), ReviewReplyIntent.WillFix),
        (new("requested", "The reply asks someone (a person, or a bot by mention) to make the change, or a bot says it is working on it or has not "
            + "changed anything yet."), ReviewReplyIntent.Requested),
        (new("accepted", "The reply agrees the finding is right, but says nothing about a fix or a follow-up."), ReviewReplyIntent.Accepted),
        (new("deferred", "The reply agrees the finding is right and leaves the work for later: a ticket, an issue, or something to revisit."), ReviewReplyIntent.Deferred),
        (new("false_positive", "The finding is wrong: the problem it describes is not there."), ReviewReplyIntent.FalsePositive),
        (new("by_design", "The code is meant to be this way, is left as it is on purpose, or the risk is knowingly accepted."), ReviewReplyIntent.ByDesign),
        (new("wrong_direction", "The problem is real, but the finding's suggestion is the wrong fix; the reply says what to do instead."), ReviewReplyIntent.WrongDirection),
        (new("standing_instruction", "The reply is mainly a rule for future reviews, beyond this pull request."), ReviewReplyIntent.StandingInstruction),
        (new("question", "The reply asks a question about the finding."), ReviewReplyIntent.Question),
        (new("other", "None of these, or the reply is about another finding or comment."), ReviewReplyIntent.Other),
    ];

    /// <summary>The outcome choice values.</summary>
    public static readonly IReadOnlyList<DecisionOption> Outcomes = OutcomeOptions.Select(o => o.Option).ToList();

    private const string ReplyNumber = "{reply}";

    private const string OutcomeQuestion = "What does reply {reply} say about its finding? Pick the main point. A reply that says the problem is real but the suggested "
        + "fix is wrong is wrong_direction, even when it also sets a rule. Answer fixed only when the reply says the change is already "
        + "made for this finding. A reviewer who agrees with the finding is accepted, or requested when they ask for the change. When it answers another finding or comment (a key it names, or the text it quotes), answer other.";

    private const string StandingQuestion = "Does reply {reply} give an instruction that should apply to future reviews beyond this pull request (a rule to follow or "
        + "check from now on)?";

    /// <summary>GitHub #387: the outcomes offered, with the policy's own descriptions; one described as empty is left out.</summary>
    internal static IReadOnlyList<DecisionOption> OutcomesOf(ReviewReplyIntentSettings settings) =>
        ReviewReplyOptionSet.Of(settings).Options.Select(o => o.Option).ToList();

    /// <summary>GitHub #387: what is wrong with the policy's own options and questions, each starting with its key.</summary>
    internal static IEnumerable<string> TextProblems(ReviewReplyIntentSettings settings)
    {
        foreach (var key in settings.Options?.Keys.Where(k => ParseOutcome(k) is null) ?? [])
            yield return $"Options names '{key}', which is not one of {string.Join(", ", Outcomes.Select(o => o.Value))}.";
        if (settings.Outcomes is null && OutcomesOf(settings).Count < 2)
            yield return "Options must leave at least two outcomes to choose from.";
        foreach (var problem in ReviewReplyOptionSet.Problems(settings))
            yield return problem;
        foreach (var (name, text) in new[] { ("Question", settings.Question), ("StandingQuestion", settings.StandingQuestion) })
        {
            if (!string.IsNullOrWhiteSpace(text) && !text.Contains(ReplyNumber, StringComparison.Ordinal))
                yield return $"{name} must contain {ReplyNumber}, the number of the reply it asks about.";
        }
    }

    /// <summary>The scope choice values, in <see cref="ReviewInstructionScope"/> order.</summary>
    public static readonly IReadOnlyList<DecisionOption> Scopes =
    [
        new("pr", "Only this pull request."),
        new("path", "Files like this one: its folder or file pattern."),
        new("repo", "The whole repository."),
        new("team", "Every repository of the team."),
    ];

    private static readonly Regex FalsePositiveWords = new(@"\b(false positive|not a (bug|problem|defect|issue))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SentenceBreak = new(@"(?<=[.;!])\s+|\n", RegexOptions.CultureInvariant);

    // A soft wrap may separate "not" or "will be" from "fixed", or the assertion from its SHA.
    // Only punctuation or a blank line starts another candidate claim.
    private static readonly Regex ClaimBreak = new(@"(?<=[.;!])\s+|\n[^\S\n]*\n", RegexOptions.CultureInvariant);

    // The general reply classifier intentionally includes future work. Verification costs a call, so require a
    // completed assertion and a commit reference in that statement. An all-letter SHA needs commit context.
    private const RegexOptions ClaimOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex CompletedFix = new(
        @"^\s*(?:F\d+\s*:\s*)?(?:(?:I|we)(?:['’]ve|\s+have)?\s+|(?:this|it|that|the issue)\s+(?:is|was|has been)\s+)?"
        + @"(?:(?:now|already|just)\s+)?(?:fixed|addressed|resolved|done)\b", ClaimOptions);

    private static readonly Regex ClauseBreak = new(@"(?<=[.;!,:])\s+|\s[-\u2013\u2014]\s|\n", RegexOptions.CultureInvariant);

    /// <summary>GitHub #383: a clause of the text opens with a finished fix ("fixed", "good catch, addressed"), not a plan, a question or a request.</summary>
    internal static bool SaysDone(string text) => ClauseBreak.Split(text).Any(c => CompletedFix.IsMatch(c) && !UncertainFix.IsMatch(c));

    private static readonly Regex PartlyFixedWords = new(
        @"\b(?:partly|partially|half|mostly|only some(?: of (?:it|this|them))?)\s+(?:is\s+|are\s+|been\s+)?(?:now\s+)?(?:fixed|addressed|resolved|done)\b|\bpartial(?:ly)?\s+fix\b"
        + @"|\b(?:fixed|addressed|resolved|done)\s+(?:only\s+)?(?:in part|partly|partially)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LeftWords = new(
        @"\b(?:still|remain(?:s|ing)?|left|except|missing|open|yet|todo|not|cannot|without)\b|n['\u2019]t\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>GitHub #384: the reply itself calls the fix partial.</summary>
    internal static bool SaysPartly(string? text) => PartlyFixedWords.IsMatch(AnswerText(text));

    /// <summary>
    /// GitHub #384: what a reply says is left: its sentences that speak of something open, missing or not done; null when none does.
    /// </summary>
    internal static string? RemainingOf(string? text)
    {
        var left = SentenceBreak.Split(AnswerText(text)).Select(s => s.Trim().TrimEnd(';')).Where(s => s.Length > 0 && LeftWords.IsMatch(s)).ToList();
        if (left.Count == 0)
            return null;
        var said = string.Join(" ", left);
        return said.Length <= MaxRemainingChars ? said : said[..(MaxRemainingChars - 3)] + "...";
    }

    internal const int MaxRemainingChars = 500;

    private static readonly Regex CommitReference = new(
        @"\b(?:in|at|by|via|with|commit)\s+(?:commit\s+)?[`\[(]?[0-9a-f]{7,40}\b", ClaimOptions);
    private static readonly Regex BareCommit = new(@"^\s+[`\[(]?(?<sha>[0-9a-f]{7,40})\b", ClaimOptions);
    private static readonly Regex UncertainFix = new(
        @"\?|\b(?:not|never|no|if|unless|will|would|should|could|might|maybe|possibly|later|after|yet|isn['’]?t|wasn['’]?t)\b", ClaimOptions);
    private static readonly Regex ConversationMarker = new(@"\n\n\(pr (?:review|comment) [^\n]+ F\d+\)\z", RegexOptions.CultureInvariant);

    private static readonly Regex ScopeClaim = new(
        @"^(?:(?<key>F\d+)\s*:\s*)?not\s+(?:from|due\s+to|introduced\s+by)\s+this\s+(?:PR|pull\s+request)\s*[.!]*\z", ClaimOptions);

    internal static bool ClaimsOutside(string? text, string? key)
    {
        var answer = AnswerText(text);
        if (answer.Length is 0 or > 100)
            return false;
        var match = ScopeClaim.Match(answer);
        return match.Success && (!match.Groups["key"].Success || string.Equals(match.Groups["key"].Value, key, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Regex LeadingKey = new(@"^(?:(?:re|on|for|about)\s*:?\s+)?[`*]*(?<key>F\d+)[`*]*\s*(?::|,|-|\u2013|\u2014)", ClaimOptions);

    /// <summary>
    /// GitHub #382: the other finding a reply answers, when it opens with that finding's key (<c>F3: fixed in abc1234</c>) and never names
    /// <paramref name="key"/>; null otherwise.
    /// </summary>
    internal static string? AnswersOther(string? text, string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var answer = AnswerText(text);
        var lead = LeadingKey.Match(answer);
        return lead.Success && !Regex.IsMatch(answer, $@"\b{Regex.Escape(key)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? lead.Groups["key"].Value.ToUpperInvariant() : null;
    }

    internal static string AnswerText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var body = ReviewThreadSync.CommentIdOf(text) is { } id
            ? ReviewThreadSync.ReplyBody(text, id) : ConversationMarker.Replace(text, "");
        return string.Join('\n', body.ReplaceLineEndings("\n").Split('\n').Where(line => !line.TrimStart().StartsWith('>'))).Trim();
    }

    /// <summary>Read the person's own text. Quoted text and numeric host IDs in import markers are not evidence of a commit.</summary>
    internal static string? FixClaimWithSha(string? text, string? key = null)
    {
        if (AnswersOther(text, key) is not null)
            return null;
        var body = AnswerText(text);
        foreach (var sentence in ClaimBreak.Split(body))
        {
            var completed = CompletedFix.Match(sentence);
            if (!completed.Success || UncertainFix.IsMatch(sentence) || ReviewThreadSync.Classify(sentence) != ReviewFindingAction.Fixed)
                continue;
            var rest = sentence[completed.Length..];
            if (CommitReference.IsMatch(rest) || BareCommit.Match(rest).Groups["sha"].Value.Any(char.IsAsciiDigit))
                return body;
        }
        return null;
    }

    /// <summary>Existing replies can predate intent classification or have been classified as agreement or deferral.</summary>
    internal static string? SettledFixClaim(ReviewFinding finding, Func<string, bool>? isAuthor)
    {
        if (isAuthor is null || finding.Status is not (ReviewFindingStatus.Accepted or ReviewFindingStatus.Deferred))
            return null;
        return finding.Events.Where(e => e.Action is ReviewFindingAction.Fixed or ReviewFindingAction.WillFix or ReviewFindingAction.Reply or ReviewFindingAction.Defer
                && !e.ActorLogin.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) && isAuthor(e.ActorLogin))
            .OrderByDescending(e => e.CreatedAt).Select(e => FixClaimWithSha(e.Text, finding.Key)).FirstOrDefault(text => text is not null);
    }

    public static string IntentName(int index) => $"reply_{index + 1}_intent";
    public static string StandingName(int index) => $"reply_{index + 1}_standing";
    public static string ScopeName(int index) => $"reply_{index + 1}_scope";

    public static ReviewFindingAction ActionOf(ReviewReplyIntent outcome) => outcome switch
    {
        ReviewReplyIntent.Fixed or ReviewReplyIntent.FixedOrWillFix => ReviewFindingAction.Fixed,
        ReviewReplyIntent.WillFix => ReviewFindingAction.WillFix,
        ReviewReplyIntent.FalsePositive or ReviewReplyIntent.ByDesign => ReviewFindingAction.Dispute,
        ReviewReplyIntent.Deferred => ReviewFindingAction.Defer,
        ReviewReplyIntent.Question => ReviewFindingAction.Question,
        _ => ReviewFindingAction.Reply,
    };

    /// <summary>The regexes' reading of <paramref name="body"/> (GitHub #64), as a classification by <paramref name="classifier"/>.</summary>
    public static ReviewReplyClassification FromRegex(string body, string classifier)
    {
        var outcome = SaysPartly(body) ? ReviewReplyIntent.PartlyFixed : ReviewThreadSync.Classify(body) switch
        {
            ReviewFindingAction.Fixed => ReviewReplyIntent.Fixed,
            ReviewFindingAction.Dispute => FalsePositiveWords.IsMatch(body) ? ReviewReplyIntent.FalsePositive : ReviewReplyIntent.ByDesign,
            _ => ReviewReplyIntent.Other,
        };
        return new(outcome, false, null, null, null, null, classifier);
    }

    /// <summary>
    /// The fast path: the regexes read fixed or by design, and the reply is one short sentence with no question in it ("Fixed in
    /// the last push", "By design"). Null when the reply needs the model.
    /// </summary>
    public static ReviewReplyClassification? FastPath(string body, string? key = null)
    {
        if (ClaimsOutside(body, key))
            return new(ReviewReplyIntent.Other, false, null, null, null, null, ScopeClassifier);
        if (AnswersOther(body, key) is { } other)
            return new(ReviewReplyIntent.Other, false, null, null, null, null, RegexClassifier) { Note = $"The reply answers {other}, not {key}." };
        var text = body.Trim();
        if (text.Length is 0 or > 100 || text.Contains('?'))
            return null;
        if (SentenceBreak.Split(text).Count(s => s.Trim().Length > 0) > 1)
            return null;
        var regex = FromRegex(text, RegexClassifier);
        return regex.Outcome == ReviewReplyIntent.Other ? null : regex;
    }

    /// <summary>
    /// Classifies <paramref name="replies"/>, keyed by comment id. Each reply gets a classification: the fast path, the model's,
    /// or the regexes' when the model is off, unavailable or refused. GitHub #388: with a bar and a judge, a model's answer below the bar
    /// is then decided by the judge (<see cref="ReviewReplyJudge"/>).
    /// </summary>
    /// <param name="commits">The pull request, for the judge's evidence; null when there is no code host to ask.</param>
    public static async Task<IReadOnlyDictionary<string, ReviewReplyClassification>> ClassifyAsync(IReadOnlyList<ReviewPendingReply> replies,
        ReviewReplyIntentSettings settings, DecisionChain? decisions, CompletionChain? completions, CancellationToken ct,
        ReviewReplyIntentTrace? trace = null, ReviewPullRequestCommits? commits = null)
    {
        var result = new Dictionary<string, ReviewReplyClassification>(StringComparer.Ordinal);
        var ask = new List<ReviewPendingReply>();
        foreach (var reply in replies)
        {
            if ((ReviewReplyClaims.PointerPath(reply, settings) ?? ReviewReplyClaims.RequestPath(reply.Comment, settings) ?? FastPath(reply.Comment.Body, reply.Finding.Key)) is { } fast)
                result[reply.Comment.CommentId] = fast;
            else if (!settings.Enabled || decisions is null)
                result[reply.Comment.CommentId] = FromRegex(reply.Comment.Body, FallbackClassifier);
            else
                ask.Add(reply);
        }

        // A first sync on a busy PR can bring many replies: at most RepliesPerCall per decision request.
        for (var start = 0; start < ask.Count; start += RepliesPerCall)
            await ClassifyBatchAsync(ask.Skip(start).Take(RepliesPerCall).ToList(), settings, decisions!, completions, result, trace, ct);
        if (ask.Count > 0 && ReviewReplyJudge.Applies(settings))
            await ReviewReplyJudge.DecideAsync(ask, result, settings, decisions!, completions, commits, trace, ct);
        return result;
    }

    private const int RepliesPerCall = 10;

    private static async Task ClassifyBatchAsync(List<ReviewPendingReply> ask, ReviewReplyIntentSettings settings, DecisionChain decisions,
        CompletionChain? completions, Dictionary<string, ReviewReplyClassification> result, ReviewReplyIntentTrace? trace, CancellationToken ct)
    {
        DecisionChainResult? decided = null;
        try
        {
            var request = new DecisionRequest(State(ask), Questions(ask, settings));
            // GitHub #388: the bar is held against the first model's own score, so no provider threshold moves the outcome on.
            decided = ReviewReplyJudge.Applies(settings)
                ? await decisions.DecideAsync(settings.Chain, request, firstAnswerStands: Enumerable.Range(0, ask.Count).Select(IntentName).ToList(), ct)
                : await decisions.DecideAsync(settings.Chain, request, ct);
            trace?.Calls.AddRange(decided.Calls);
        }
        catch (DecisionChainException ex)
        {
            trace?.Failed(ex, ask);
            // The chain is down or not configured: today's regex behaviour.
        }

        for (var i = 0; i < ask.Count; i++)
            result[ask[i].Comment.CommentId] = (decided is null ? null : await ReadAsync(decided, i, ask[i], settings, settings.Chain, completions, ct))
                ?? FromRegex(ask[i].Comment.Body, FallbackClassifier);
    }

    /// <summary>The chain's answers about reply <paramref name="i"/> of a request; null when it gave no usable outcome.</summary>
    internal static async Task<ReviewReplyClassification?> ReadAsync(DecisionChainResult decided, int i, ReviewPendingReply reply, ReviewReplyIntentSettings settings,
        string chain, CompletionChain? completions, CancellationToken ct)
    {
        var set = ReviewReplyOptionSet.Of(settings);
        if (!decided.Answers.TryGetValue(IntentName(i), out var intent) || intent.Refused || set.Find(intent.Value) is not { } picked)
            return null;

        var outcome = picked.Intent;
        var standingYes = decided.Answers.TryGetValue(StandingName(i), out var standingAnswer) && !standingAnswer.Refused
            ? ReviewIntakeSteps.YesProbability(standingAnswer) : 0;
        var standing = outcome == ReviewReplyIntent.StandingInstruction || standingYes >= settings.StandingThreshold;
        ReviewInstructionScope? scope = null;
        string? path = null, instruction = null;
        if (standing || outcome == ReviewReplyIntent.WrongDirection)
        {
            scope = decided.Answers.TryGetValue(ScopeName(i), out var scopeAnswer) && !scopeAnswer.Refused
                && ParseScope(scopeAnswer.Value) is { } answered
                    ? answered
                    : standing ? ReviewInstructionScope.Repo : ReviewInstructionScope.PullRequest;
            path = scope == ReviewInstructionScope.Path ? PathGlob(reply.Finding.FilePath) : null;
            instruction = await InstructionAsync(reply, settings, completions, ct);
        }

        return new ReviewReplyClassification(outcome, standing, intent.Confidence, instruction, scope, path, ModelClassifier)
        {
            Chain = chain,
            Provider = intent.ServedBy?.Provider,
            Model = intent.ServedBy?.ResolvedModel,
            OptionSet = set.Hash,
            Option = set.Hash is null ? null : picked.Option.Value,
        };
    }

    /// <summary>The learn signal for a classified reply recorded as <paramref name="evt"/>.</summary>
    public static ReviewLearnSignal Signal(ReviewRun run, ReviewFinding finding, ReviewFindingEvent evt, CodeHostThreadComment comment,
        ReviewReplyClassification classification, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        Kind = SignalKind,
        RunId = run.Id,
        FindingId = finding.Id,
        FindingEventId = evt.Id,
        FindingKey = finding.Key,
        Repo = run.Subject?.Repo ?? "",
        PrNumber = run.Subject?.PrNumber,
        CheckId = finding.CheckId,
        Outcome = classification.Outcome,
        StandingInstruction = classification.StandingInstruction,
        Confidence = classification.Confidence,
        Instruction = classification.Instruction,
        Scope = classification.Scope,
        ScopePath = classification.ScopePath,
        SourceUrl = comment.Url ?? finding.ExternalThreadUrl,
        SourceCommentId = comment.CommentId,
        ActorLogin = comment.AuthorLogin,
        Classifier = classification.Classifier,
        Chain = classification.Chain,
        Provider = classification.Provider,
        Model = classification.Model,
        ModelOutcome = classification.Pick,
        OptionSet = classification.OptionSet,
        Option = classification.Option,
        JudgementJson = classification.Judgement?.ToJson(),
        CreatedAt = now,
    };

    /// <summary>Records <paramref name="classification"/> on the reply's finding event (GitHub #190 item 2).</summary>
    public static void Stamp(ReviewFindingEvent evt, ReviewReplyClassification classification)
    {
        evt.Intent = classification.Outcome;
        evt.IntentConfidence = classification.Confidence;
        evt.IntentSource = classification.Classifier;
        evt.StandingInstruction = classification.StandingInstruction;
        evt.Instruction = classification.Instruction;
        evt.InstructionScope = classification.Scope;
        evt.InstructionPath = classification.ScopePath;
        evt.IntentPick = classification.Pick;
        evt.IntentNote = classification.Note;
        evt.RequestedFrom = classification.RequestedFrom;
        evt.IntentOptionSet = classification.OptionSet;
        evt.IntentOption = classification.Option;
        evt.IntentJudgementJson = classification.Judgement?.ToJson();
    }

    /// <summary>The classification <see cref="Stamp"/> recorded on <paramref name="evt"/>; null when the reply was never classified.</summary>
    public static ReviewReplyClassification? FromEvent(ReviewFindingEvent evt) => evt.Intent is not { } outcome ? null
        : new(outcome, evt.StandingInstruction, evt.IntentConfidence, evt.Instruction, evt.InstructionScope, evt.InstructionPath, evt.IntentSource ?? RegexClassifier)
        {
            Pick = evt.IntentPick, Note = evt.IntentNote, OptionSet = evt.IntentOptionSet, Option = evt.IntentOption,
            Judgement = ReviewReplyJudgement.Parse(evt.IntentJudgementJson),
        };

    public static ReviewReplyIntent? ParseOutcome(string? value)
    {
        var found = OutcomeOptions.FirstOrDefault(o => string.Equals(o.Option.Value, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        return found.Option is null ? null : found.Intent;
    }

    /// <summary>The outcome's name as the classifier answers it (<c>false_positive</c>); one it never answers by its own name.</summary>
    public static string OutcomeName(ReviewReplyIntent outcome) =>
        OutcomeOptions.FirstOrDefault(o => o.Intent == outcome).Option?.Value ?? outcome.ToString();

    public static ReviewInstructionScope? ParseScope(string? value)
    {
        var index = Scopes.ToList().FindIndex(o => string.Equals(o.Value, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : (ReviewInstructionScope)index;
    }

    /// <summary>The folder of <paramref name="filePath"/> and everything under it (<c>src/Leasing/**</c>), or the file at the root.</summary>
    public static string? PathGlob(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;
        var path = filePath.Replace('\\', '/').Trim('/');
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[..slash] + "/**";
    }

    /// <summary>The reply as an instruction: quoted lines (<c>&gt; ...</c>) left out, whitespace kept, capped.</summary>
    public static string? InstructionText(string body)
    {
        var lines = body.ReplaceLineEndings("\n").Split('\n').Where(l => !l.TrimStart().StartsWith('>'));
        var text = string.Join("\n", lines).Trim();
        return text.Length == 0 ? null : Cap(text);
    }

    private static async Task<string?> InstructionAsync(ReviewPendingReply reply, ReviewReplyIntentSettings settings, CompletionChain? completions,
        CancellationToken ct)
    {
        var fromReply = InstructionText(reply.Comment.Body);
        if (completions is null || string.IsNullOrWhiteSpace(settings.InstructionChain) || !completions.IsConfigured(settings.InstructionChain))
            return fromReply;
        try
        {
            var rewritten = await completions.CompleteAsync(settings.InstructionChain, new CompletionRequest(
                "Rewrite the reviewer's reply below as the instruction it gives for code reviews, in the imperative, in at most three "
                + "sentences. Keep every condition it sets. Answer with the instruction text only.",
                [new CompletionInput("finding", Clip($"{reply.Finding.Title}\n\n{reply.Finding.Body}"), "The finding replied to"),
                 new CompletionInput("reply", reply.Comment.Body.Trim(), "The reply")], "text"), ct);
            return string.IsNullOrWhiteSpace(rewritten.Text) ? fromReply : Cap(rewritten.Text.Trim());
        }
        catch (DecisionChainException)
        {
            return fromReply;
        }
    }

    internal static List<DecisionQuestion> Questions(IReadOnlyList<ReviewPendingReply> replies, ReviewReplyIntentSettings settings)
    {
        static string About(string? own, string builtIn, int reply) => (string.IsNullOrWhiteSpace(own) ? builtIn : own.Trim())
            .Replace(ReplyNumber, reply.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var outcomes = OutcomesOf(settings);
        var questions = new List<DecisionQuestion>();
        for (var i = 0; i < replies.Count; i++)
        {
            var n = i + 1;
            questions.Add(new DecisionQuestion(IntentName(i), DecisionQuestionKind.Choice, About(settings.Question, OutcomeQuestion, n), outcomes));
            questions.Add(DecisionQuestion.Noul(StandingName(i), About(settings.StandingQuestion, StandingQuestion, n)));
            questions.Add(new DecisionQuestion(ScopeName(i), DecisionQuestionKind.Choice,
                $"If reply {n} gives an instruction, where should it apply?", Scopes));
        }

        return questions;
    }

    private static string State(IReadOnlyList<ReviewPendingReply> replies)
    {
        var state = new StringBuilder("People replied on code review findings Antiphon posted. Read what each reply means for its finding.\n");
        for (var i = 0; i < replies.Count; i++)
        {
            var (finding, comment) = (replies[i].Finding, replies[i].Comment);
            state.AppendLine().Append("### Reply ").Append(i + 1).Append(" by ").Append(comment.AuthorLogin)
                .Append(RoleText(replies[i].Role))
                .Append(" on finding ").Append(finding.Key).Append(" (").Append(finding.CheckId ?? "no check").Append(") at ")
                .Append(finding.FilePath).Append(finding.LineStart is { } line ? $":{line}" : "").AppendLine()
                .Append("Finding: ").AppendLine(finding.Title)
                .AppendLine(Clip(finding.Body.Trim()));
            if (!string.IsNullOrWhiteSpace(finding.Suggestion))
                state.AppendLine("Suggested change:").AppendLine(Clip(finding.Suggestion.Trim()));
            state.AppendLine("Reply:").AppendLine(Clip(comment.Body.Trim()));
        }

        return state.ToString();
    }

    internal static string RoleText(ReviewReplyRole? role) => role switch
    {
        ReviewReplyRole.Author => " (the pull request's author)",
        ReviewReplyRole.Agent => " (a coding agent working for the author)",
        ReviewReplyRole.ReviewBot => " (another review bot, not the author)",
        ReviewReplyRole.Reviewer => " (a reviewer, not the author)",
        _ => "",
    };

    private static string Clip(string text) => text.Length <= MaxStateChars ? text : text[..MaxStateChars] + " ...";

    private static string Cap(string text) => text.Length <= MaxInstructionChars ? text : text[..MaxInstructionChars];
}
