using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>GitHub #135: a finding this round's fix check closed, and the commit that fixed it when the check named one.</summary>
public sealed record GateFixedFinding(string Key, string? Commit);

/// <summary>
/// GitHub #135: what the round summary posted at a gate says: the round, the open and fixed findings, why a person is needed,
/// who it waits on and where the gate is (<see cref="Url"/>, the run page, null without a public base URL).
/// </summary>
public sealed record GateSummaryFacts(int Round, int Iteration, ReviewGateKind Kind, IReadOnlyList<string> Reasons, string? Team, string? Url,
    IReadOnlyList<string> OpenKeys, IReadOnlyList<GateFixedFinding> Fixed, string Title = "", string Subject = "")
{
    /// <summary>GitHub #200: every still-open finding from earlier rounds, with its fix verdict; those that block are in <see cref="OpenKeys"/> too.</summary>
    public IReadOnlyList<ReviewCarriedFinding> Carried { get; init; } = [];

    /// <summary>GitHub #202: links the check ids the reasons name to their detail pages; null (plain text) without a public base URL.</summary>
    public ReviewCheckLinks? Checks { get; init; }

    /// <summary>GitHub #278: the effective policy's <c>SummaryShape</c> is <c>compact</c>, so the default round summary is one folded block.</summary>
    public bool Compact { get; init; }

    /// <summary>GitHub #278: the severities of <see cref="OpenKeys"/>, for the compact line's counts.</summary>
    public IReadOnlyList<ReviewSeverity> OpenSeverities { get; init; } = [];

    /// <summary>GitHub #278: the run's cost for the compact line, a layout title and the <c>cost.total</c> slot; null while ShowCost is off.</summary>
    public string? Cost { get; init; }

    /// <summary>GitHub #278 follow-up: the effective policy's <c>SummaryShape</c> is <c>layout</c>; this is its <c>SummaryLayout</c> (may be null).</summary>
    public bool Layout { get; init; }

    public ReviewSummaryLayoutSettings? LayoutSettings { get; init; }

    /// <summary>GitHub #278: the PR's repo and number, for the <c>repo</c> and <c>pr.number</c> slots.</summary>
    public string Repo { get; init; } = "";

    public int? PrNumber { get; init; }
}

/// <summary>
/// GitHub #278: what the bot approval's template slots and layout title read: the run, the advice it approved over (as open counts), the
/// findings the fix check closed, the run's cost (null while ShowCost is off) and the layout's emoji.
/// </summary>
internal sealed record ApprovalSummaryFacts(int Round, int Iteration, string Title, string Subject, string Repo, int? PrNumber, string? Url,
    ReviewCompactSummary.Counts Counts, int Fixed, string? Cost, ReviewSummaryLayoutEmoji? Emoji);

/// <summary>
/// GitHub #135: the PR side of a gate that waits for a person. When the gate opens, a round summary is posted as a PR
/// conversation comment (the code host cannot edit a posted review), and <c>antiphon/approval</c> pending carries the short
/// reasons. When the gate is decided, the decision is posted too. A gate node's <c>summaryTemplate</c> (gate slots) and the
/// bot-approve node's <c>summaryTemplate</c> (<c>approval.rationale</c>) use the Publish template grammar.
/// </summary>
internal static partial class ReviewGateSummary
{
    public const string TemplateField = "summaryTemplate";

    /// <summary>GitHub's limit on a commit status description.</summary>
    public const int StatusDescriptionLimit = 140;

    private const string Heading = "**Antiphon review**";

    /// <summary>
    /// The round's outcome: <c>no open findings (F1 fixed in `abc1234`)</c> or <c>2 open findings above the bar (F3, F4)</c>. GitHub #200:
    /// every still-open finding from earlier rounds follows with its fix verdict (<c>; carried from round 1: F5 major, fix not
    /// verified (p=0.60)</c>), and with any carried finding "no open findings" says "above the bar".
    /// </summary>
    public static string Outcome(GateSummaryFacts facts)
    {
        var fixedList = string.Join(", ", facts.Fixed.Select(f => Sha(f.Commit) is { } sha ? $"{Key(f.Key)} fixed in \x60{sha}\x60" : $"{Key(f.Key)} fixed"));
        // Server-written text only: Antiphon's own keys (external findings are never carried), severities, verdicts and numbers
        // (GitHub #66: not the summary-only verdict detail, which names titles and paths; the round's review summary carries it).
        var carried = ReviewCarriedFindings.Describe(facts.Carried?.Select(c => c with { Detail = null }).ToList()) is { } text ? $"; {text}" : "";
        if (facts.OpenKeys.Count == 0)
        {
            var none = carried.Length == 0 ? "no open findings" : "no open findings above the bar";
            return (facts.Fixed.Count == 0 ? none : $"{none} ({fixedList})") + carried;
        }
        var open = facts.OpenKeys.Count == 1 ? "1 open finding above the bar" : $"{facts.OpenKeys.Count} open findings above the bar";
        return $"{open} ({string.Join(", ", facts.OpenKeys.Select(Key))})" + (facts.Fixed.Count == 0 ? "" : $"; {fixedList}") + carried;
    }

    /// <summary>
    /// The default round summary, for example:
    /// <c>**Antiphon review**, round 2 (iteration 3): no open findings (F1 fixed in `abc1234`).</c>, the reasons a person is needed
    /// as a list, then <c>Waiting on @org/team. [Open the gate in Antiphon](&lt;link&gt;)</c>.
    /// </summary>
    public static string DefaultBody(GateSummaryFacts facts)
    {
        var text = new StringBuilder()
            .Append(Heading).Append(", round ").Append(facts.Round.ToString(CultureInfo.InvariantCulture))
            .Append(" (iteration ").Append(facts.Iteration.ToString(CultureInfo.InvariantCulture)).Append("): ")
            .Append(Outcome(facts)).Append(".\n\n")
            .Append(facts.Kind == ReviewGateKind.ApprovalGate ? "A human approval is still required because:" : "A human review is needed because:")
            .Append('\n').Append(Reasons(facts.Reasons, facts.Checks)).Append("\n\n")
            .Append("Waiting on ").Append(TeamMention(facts.Team) ?? "a person from the owning team").Append('.');
        if (GateLink(facts.Url) is { Length: > 0 } link)
            text.Append(' ').Append(link);
        return text.Append('\n').ToString();
    }

    /// <summary>
    /// The round summary: the gate node's <c>summaryTemplate</c> when it parses and renders to a non-empty body, else the
    /// default body with a warning.
    /// </summary>
    public static string Render(object? template, GateSummaryFacts facts, ICollection<string> warnings)
    {
        var body = DefaultBody(facts);
        if (template is null)
            return Layout(facts, warnings) ?? Compact(facts, body);
        if (ReviewSummaryTemplate.TryParse(template, null, out var parsed, ReviewSummaryTemplateKind.Gate)
            && parsed!.TryRender(name => name == "defaultBody" ? body.TrimEnd() : Slot(name, facts), ReviewSummaryRenderer.MaxCustomBodyBytes, out var rendered)
            && !string.IsNullOrWhiteSpace(rendered))
            return rendered;
        warnings.Add("Invalid, oversized or empty gate summary template; posted the default round summary.");
        return Layout(facts, warnings) ?? Compact(facts, body);
    }

    /// <summary>A gate summary slot (<see cref="ReviewSummaryTemplateKind.Gate"/>) other than <c>defaultBody</c>.</summary>
    private static string Slot(string name, GateSummaryFacts facts) => name switch
    {
        "run.title" => ReviewSummaryRenderer.Literal(facts.Title),
        "run.subject" => ReviewSummaryRenderer.Literal(facts.Subject),
        "round" => facts.Round.ToString(CultureInfo.InvariantCulture),
        "iteration" => facts.Iteration.ToString(CultureInfo.InvariantCulture),
        "runLink" => RunLink(facts.Url),
        "round.outcome" => Outcome(facts),
        "gate.kind" => KindLabel(facts.Kind),
        "gate.team" => TeamMention(facts.Team) ?? "",
        "gate.link" => GateLink(facts.Url),
        "gate.reasons" => Reasons(facts.Reasons, facts.Checks),
        "cost.total" => facts.Cost ?? "",
        // GitHub #278: a gate waits for a person, so its verdict is human required unless a blocker is open.
        _ => ReviewCompactSummary.SharedSlot(name, ReviewCompactSummary.Counts.Of(facts.OpenSeverities),
                 ReviewCompactSummary.LabelOf(ReviewCompactSummary.Counts.Of(facts.OpenSeverities), humanRequired: true),
                 facts.LayoutSettings?.Emoji, () => facts.Fixed.Count, () => facts.Url, facts.PrNumber, facts.Repo, ShortReasons(facts.Reasons))
             ?? throw new InvalidOperationException("Unrecognised gate summary slot."),
    };

    /// <summary>GitHub #278: the <c>human.reasons</c> slot: each reason in a few words (<see cref="ShortReason"/>), joined with <c>; </c>.</summary>
    public static string ShortReasons(IReadOnlyList<string> reasons) =>
        string.Join("; ", reasons.Select(ShortReason).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(ReviewSummaryRenderer.Literal));

    /// <summary>
    /// GitHub #278 follow-up: with <see cref="GateSummaryFacts.Layout"/> the default round summary in the policy's SummaryLayout (its Gate
    /// title and sections: <c>outcome</c>, <c>humanReasons</c>, <c>waiting</c>); null without it, or (with a warning) when its title cannot render.
    /// </summary>
    private static string? Layout(GateSummaryFacts facts, ICollection<string> warnings)
    {
        if (!facts.Layout)
            return null;
        var layout = ReviewSummaryLayout.For(facts.LayoutSettings, ReviewSummaryTemplateKind.Gate);
        if (ReviewSummaryLayout.TitleProblem(layout.Title, ReviewSummaryTemplateKind.Gate) is { } problem)
        {
            warnings.Add($"Review:Policy:SummaryLayout:Gate:Title {problem} Posted the default round summary.");
            return null;
        }
        var title = ReviewSummaryLayout.RenderTitle(layout.Title, name => Slot(name, facts));
        return ReviewSummaryLayout.Compose(layout, title, layout.Sections.Select(name => name switch
        {
            "outcome" => $"Round {facts.Round.ToString(CultureInfo.InvariantCulture)} (iteration {facts.Iteration.ToString(CultureInfo.InvariantCulture)}): {Outcome(facts)}.",
            "humanReasons" => (facts.Kind == ReviewGateKind.ApprovalGate ? "A human approval is still required because:" : "A human review is needed because:")
                + "\n" + Reasons(facts.Reasons, facts.Checks),
            "waiting" => $"Waiting on {TeamMention(facts.Team) ?? "a person from the owning team"}."
                + (GateLink(facts.Url) is { Length: > 0 } link ? $" {link}" : ""),
            _ => null,
        }), "\n");
    }

    /// <summary>
    /// GitHub #278: with <see cref="GateSummaryFacts.Compact"/> the default round summary is one <c>&lt;details&gt;</c> block: a 👤 line (❌
    /// when a blocker is open) with the run link, round, verdict, open counts and cost, the reasons and the rest of the body inside.
    /// </summary>
    private static string Compact(GateSummaryFacts facts, string body)
    {
        if (!facts.Compact)
            return body;
        var counts = ReviewCompactSummary.Counts.Of(facts.OpenSeverities);
        var human = facts.Kind == ReviewGateKind.ApprovalGate ? "human approval required" : "human review required";
        var line = ReviewCompactSummary.Line(ReviewCompactSummary.Verdict(counts, human, "approved"), facts.Round, counts, facts.Url, facts.Cost);
        return ReviewCompactSummary.Wrap(line, body, null, "\n");
    }

    /// <summary>
    /// The bot approval body from the bot-approve node's <c>summaryTemplate</c>: <c>{{defaultBody}}</c> is the fixed first line
    /// and any advice list, <c>{{approval.rationale}}</c> the GitHub #117 rationale (empty when none is configured). Null when
    /// the template does not parse or renders empty; the caller then uses the default body.
    /// </summary>
    public static string? RenderApproval(object? template, ApprovalSummaryFacts facts, string defaultBody, string? rationale,
        ICollection<string> warnings, (string Footer, string Details)? cost = null, IReadOnlyList<string>? humanReasons = null,
        ReviewCheckLinks? checks = null)
    {
        if (ReviewSummaryTemplate.TryParse(template, null, out var parsed, ReviewSummaryTemplateKind.Approval)
            && parsed!.TryRender(Slot, ReviewSummaryRenderer.MaxCustomBodyBytes, out var rendered)
            && !string.IsNullOrWhiteSpace(rendered))
            return rendered;
        warnings.Add("Invalid, oversized or empty approval summary template; used the default approval body.");
        return null;

        string Slot(string name) => name switch
        {
            "defaultBody" => defaultBody.TrimEnd(),
            "approval.rationale" => rationale?.Trim() ?? "",
            // GitHub #278 point 5: the ShowCost footer whole or its collapsed block alone (empty with ShowCost off).
            "cost.footer" => cost?.Footer ?? "",
            "costDetails" => cost?.Details ?? "",
            // CARD-2501: the reasons the iteration's needs-human question recorded, one literal list entry each; empty when none.
            "human.reasons" => humanReasons is { Count: > 0 } reasons ? Reasons(reasons, checks) : "",
            _ => ApprovalSlot(name, facts),
        };
    }

    /// <summary>
    /// GitHub #278: an approval's inline slot, for its template and its layout title. Its verdict is always <c>APPROVED</c>; the open counts
    /// are the advice it approved over.
    /// </summary>
    public static string ApprovalSlot(string name, ApprovalSummaryFacts facts) => name switch
    {
        "run.title" => ReviewSummaryRenderer.Literal(facts.Title),
        "run.subject" => ReviewSummaryRenderer.Literal(facts.Subject),
        "round" => facts.Round.ToString(CultureInfo.InvariantCulture),
        "iteration" => facts.Iteration.ToString(CultureInfo.InvariantCulture),
        "runLink" => RunLink(facts.Url),
        "cost.total" => facts.Cost ?? "",
        _ => ReviewCompactSummary.SharedSlot(name, facts.Counts, ReviewCompactSummary.LabelOf(facts.Counts, humanRequired: false, approval: true),
                 facts.Emoji, () => facts.Fixed, () => facts.Url, facts.PrNumber, facts.Repo, "")
             ?? throw new InvalidOperationException("Unrecognised approval summary slot."),
    };

    /// <summary>
    /// The posted decision: who approved, who asked for another round and with which steer, or who closed the review.
    /// <paramref name="roundAfter"/> is the run's round once the decision is applied.
    /// </summary>
    public static string DecisionBody(ReviewGateKind kind, ReviewGateDecision decision, string by, string via, string? steer, int roundAfter,
        string? url, string? note = null)
    {
        var who = ReviewSummaryRenderer.Literal(by) + via;
        var gate = KindLabel(kind);
        var text = new StringBuilder(Heading).Append(" · ").Append(gate).Append(" decided: ");
        text.Append(decision switch
        {
            ReviewGateDecision.Approve => kind == ReviewGateKind.ApprovalGate ? $"approved by {who}." : $"accepted by {who}.",
            ReviewGateDecision.AnotherRound => $"{who} asked for another round (round {roundAfter.ToString(CultureInfo.InvariantCulture)}).",
            _ => $"closed by {who}; the review is finished.",
        });
        if (decision == ReviewGateDecision.AnotherRound && !string.IsNullOrWhiteSpace(steer))
            text.Append("\n\nSteer: ").Append(ReviewSummaryRenderer.Literal(steer));
        // GitHub #334: what decided it, when it was not a click (an approval on the code host).
        if (!string.IsNullOrWhiteSpace(note))
            text.Append("\n\n").Append(note);
        if (RunLink(url) is { Length: > 0 } link)
            text.Append("\n\n").Append(link);
        return text.Append('\n').ToString();
    }

    /// <summary>GitHub #343: a merge the code host refused for want of an approving review, said on the PR.</summary>
    public static string MergeRefusedBody(string text, string? url)
    {
        var body = new StringBuilder(Heading).Append(" · merge: ").Append(text);
        if (RunLink(url) is { Length: > 0 } link)
            body.Append("\n\n").Append(link);
        return body.Append('\n').ToString();
    }

    /// <summary>GitHub #334: what a gate did with an approval on the code host (shown only, or dismissed), said on the PR.</summary>
    public static string HostApprovalBody(ReviewGateKind kind, string text, string? url)
    {
        var body = new StringBuilder(Heading).Append(" · ").Append(KindLabel(kind)).Append(": ").Append(text);
        if (RunLink(url) is { Length: > 0 } link)
            body.Append("\n\n").Append(link);
        return body.Append('\n').ToString();
    }

    /// <summary>
    /// The pending <c>antiphon/approval</c> description: <c>Human approval: XL size; persistent-data check</c>, at most
    /// <see cref="StatusDescriptionLimit"/> characters, cut on a whole character with an ellipsis.
    /// </summary>
    public static string StatusDescription(ReviewGateKind kind, IReadOnlyList<string> reasons)
    {
        var label = kind == ReviewGateKind.ApprovalGate ? "Human approval" : "Human review";
        var shortReasons = reasons.Select(ShortReason).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Truncate(shortReasons.Count == 0 ? $"Waiting on {label.ToLowerInvariant()}" : $"{label}: {string.Join("; ", shortReasons)}",
            StatusDescriptionLimit);
    }

    /// <summary>A few words for one approval reason (design 4.10's wording), for the status description.</summary>
    public static string ShortReason(string reason)
    {
        var r = OneLine(reason);
        if (LargeSize().Match(r) is { Success: true } large)
            return $"{large.Groups["bucket"].Value} size";
        if (HumanCheck().Match(r) is { Success: true } check)
            return $"{check.Groups["id"].Value} check";
        if (Category().Match(r) is { Success: true } category)
            return $"{category.Groups["name"].Value} risk";
        if (Unverified().Match(r) is { Success: true } unverified)
            return $"{unverified.Groups["id"].Value} unverified";
        if (r.StartsWith("blast radius: external contract", StringComparison.Ordinal))
            return "external contract";
        if (r.StartsWith("blast radius: reversal after months", StringComparison.Ordinal))
            return "hard to reverse";
        if (r.StartsWith("an earlier round needed a human approval", StringComparison.Ordinal))
            return "earlier round";
        if (r.Contains("disputes conceded", StringComparison.Ordinal))
            return "conceded disputes";
        if (r.Contains("bot-only rounds without a human", StringComparison.Ordinal))
            return "bot-only round limit";
        if (r.EndsWith("(OnPatternMismatch: human)", StringComparison.Ordinal))
            return "pattern mismatch";
        if (r.StartsWith("simple-change ", StringComparison.Ordinal) || r.StartsWith("NoHuman:", StringComparison.Ordinal))
            return "required facts";
        var paren = r.IndexOf(" (", StringComparison.Ordinal);
        return Truncate(paren > 0 ? r[..paren] : r, 40);
    }

    /// <summary>
    /// <paramref name="text"/> on one line, at most <paramref name="limit"/> UTF-16 characters: cut between whole text elements
    /// (never inside a surrogate pair or a combining sequence) and ended with an ellipsis.
    /// </summary>
    public static string Truncate(string text, int limit)
    {
        var line = OneLine(text);
        if (line.Length <= limit)
            return line;
        var cut = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(line);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (cut.Length + element.Length > limit - 1)
                break;
            cut.Append(element);
        }

        return cut.ToString().TrimEnd(' ', ';', ',', ':') + "…";
    }

    /// <summary>
    /// A GitHub team mention for an <c>org/team</c> owner (<c>@org/team</c>), else the team key as literal text with no
    /// <c>@</c>, so a bare key never pings a user of that name. Null without a team.
    /// </summary>
    public static string? TeamMention(string? team)
    {
        if (string.IsNullOrWhiteSpace(team))
            return null;
        var key = team.Trim();
        return GitHubTeam().IsMatch(key) ? "@" + key.TrimStart('@') : ReviewSummaryRenderer.Literal(key);
    }

    /// <summary>The gate link: the run page, where the open gate is decided; empty without a public base URL.</summary>
    public static string GateLink(string? url) => url is null ? "" : $"[Open the gate in Antiphon](<{url}>)";

    /// <summary>
    /// The reasons as a Markdown list, each reason as literal text. GitHub #202: with <paramref name="checks"/>, a check a reason names is a
    /// link to its detail page, titled at its first mention.
    /// </summary>
    public static string Reasons(IReadOnlyList<string> reasons, ReviewCheckLinks? checks = null)
    {
        if (reasons.Count == 0)
            return "- the workflow routes here";
        var mentions = checks?.Body();
        return string.Join("\n", reasons.Select(r => "- " + (mentions is null ? ReviewSummaryRenderer.Literal(r) : mentions.Reason(r))));
    }

    /// <summary>
    /// The facts of the walk's gate: open findings that block (the route's rule, GitHub #200: carried findings by their own round's
    /// bar), every still-open finding from earlier rounds with its fix verdict, the fix check's fixed findings, the run link.
    /// </summary>
    public static async Task<GateSummaryFacts> FactsAsync(ReviewWalk walk, ReviewGateKind kind, IReadOnlyList<string> reasons, string? team,
        CancellationToken ct)
    {
        var run = walk.Run;
        var policy = walk.Policy.ForRepo(run.Subject.Repo).Policy;
        var findings = await walk.Store.TrackedFindingsAsync(run, ct);
        var blocking = findings.Where(f => ReviewRoundsPolicy.IsBlocking(f, run.Round, policy)).OrderBy(f => f.CreatedAt).ToList();
        var open = blocking.Select(f => f.Key).ToList();
        var report = ReviewFixVerifySteps.Report(walk);
        var fixedFindings = report?.Verdicts.Where(v => v.Verdict == FixVerifyVerdicts.Fixed)
            .Select(v => new GateFixedFinding(v.Key, v.Commit)).ToList() ?? [];
        var url = ReviewRunUrl.Create(walk.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.PublicBaseUrl, run.Id);
        var subject = run.Subject.PrNumber is { } number ? $"{run.Subject.Repo} #{number}" : run.Subject.Repo;
        var compact = ReviewCompactSummary.IsOn(policy);
        return new GateSummaryFacts(run.Round, walk.Iteration.Iteration, kind, reasons, team, url, open, fixedFindings, run.Subject.Title, subject)
        {
            Carried = ReviewCarriedFindings.Of(findings, run.Round, policy, report),
            Checks = walk.CheckLinks(),
            Compact = compact,
            OpenSeverities = blocking.Select(f => f.Severity).ToList(),
            // Null while ShowCost is off (no usage is read then).
            Cost = ReviewCompactSummary.Cost(walk, policy),
            Layout = ReviewSummaryLayout.IsOn(policy),
            LayoutSettings = policy.SummaryLayout,
            Repo = run.Subject.Repo,
            PrNumber = run.Subject.PrNumber,
        };
    }

    /// <summary>
    /// Posts <paramref name="body"/> as a PR conversation comment through the walk's host (a dry run records it). A host that takes
    /// no conversation comments, an empty body or a refused post is a warning on the step, never a failure. True when posted.
    /// </summary>
    public static async Task<bool> PostAsync(ReviewWalk walk, string body, string what, CancellationToken ct)
    {
        if (!walk.Host.Capabilities.CanPostConversation || walk.Run.Subject.PrNumber is null)
            return false;
        if (ReviewPostGuard.SkipEmpty(body, ReviewPostGuard.Logger(walk.Services), walk.Run.Id, what))
        {
            walk.Warnings.Add($"{what} not posted: its body is empty");
            return false;
        }

        try
        {
            await walk.Host.PostConversationCommentAsync(walk.Binding.Target, body, ct);
            return true;
        }
        catch (CodeHostException ex)
        {
            walk.Warnings.Add($"{what} not posted: {ex.Message}");
            return false;
        }
    }

    private static string KindLabel(ReviewGateKind kind) => kind switch
    {
        ReviewGateKind.ApprovalGate => "approval gate",
        ReviewGateKind.MergeGate => "merge gate",
        _ => "review gate",
    };

    private static string RunLink(string? url) => url is null ? "" : $"[View this review in Antiphon](<{url}>)";

    private static string Key(string key) => ReviewSummaryRenderer.Literal(key);

    /// <summary>A commit SHA as its short form, or null when the value is not a hex SHA.</summary>
    private static string? Sha(string? commit) =>
        commit is { Length: >= 7 and <= 64 } && commit.All(char.IsAsciiHexDigit) ? ReviewIntake.Short(commit) : null;

    private static string OneLine(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^the PR is large \(size (?<bucket>[A-Za-z]+)", RegexOptions.CultureInvariant)]
    private static partial Regex LargeSize();

    [GeneratedRegex(@"^check (?<id>\S+) requires a human$", RegexOptions.CultureInvariant)]
    private static partial Regex HumanCheck();

    [GeneratedRegex(@"^risk category (?<name>.+) \(HumanRequiredCategories\)$", RegexOptions.CultureInvariant)]
    private static partial Regex Category();

    [GeneratedRegex(@"^high-severity check (?<id>\S+) was marked unverified", RegexOptions.CultureInvariant)]
    private static partial Regex Unverified();

    [GeneratedRegex(@"^@?[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTeam();
}
