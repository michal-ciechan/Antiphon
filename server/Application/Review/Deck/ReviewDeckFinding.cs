using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #317: what code holds about the one finding a <c>finding</c> deck explains: its key, severity, check, lines, claim and
/// suggested fix, and the verifier's scores and reasons (null when verify left none).
/// </summary>
public sealed record ReviewDeckFindingFacts(string Key, string Severity, string? CheckId, string? CheckWhy, string Path, int? Line, int? LineEnd,
    string Title, string Body, string? Suggestion, ReviewVerification? Verification);

/// <summary>
/// GitHub #317: the deck for one finding, opened from the finding (run page, finding page or the link in its inline comment). Code writes
/// the claim and its severity, the evidence hunks (the hunk at the finding's line and the changed hunks that call the method it is in) and
/// what verify checked; the model writes a summary, the path to the line as a flow (as the code runs now, and with the suggested fix) and
/// the question for the author. Its cache key adds the finding's key and lines to the per-PR one, so a finding whose lines moved misses it.
/// </summary>
public static class ReviewDeckFinding
{
    public const string ClaimKicker = "The finding";
    public const string EvidenceKicker = "Evidence";
    public const string VerifyKicker = "What verify checked";
    private const int MaxCallers = 3;
    private const int MaxQuestions = 2;

    internal const string AnswerShape = """
        {"summary":{"headline":"","why":"","whyLabel":"inferred","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}},
         "flows":[{"title":"","nodes":[{"id":"n1","label":"","state":"same","symbol":"","hunks":["h1"],"path":"","line":1}],"edges":[{"from":"n1","to":"n2","state":"same"}]}],
         "asks":[{"id":"q1","ask":""}],
         "questions":[{"level":"minor","body":"","ask":"","label":"inferred","refs":[{"path":"","line":1}]}]}
        """;

    internal static readonly string Instructions = $"""
        You write the model half of a {ReviewDeckBuilder.RequestMarker} of kind finding: a short deck that explains ONE review finding
        (deck.finding) to the pull request's author and reviewers. Code already wrote the claim, its severity, the evidence hunks and what
        the verifier checked. You write the summary (the headline says what is wrong in at most 12 words, the why says what a caller sees
        if it ships, at most 3 points, the risk), up to two flow diagrams of the path to the finding's line (the first as the code runs
        now; the second with the suggested fix applied, where the steps the fix adds are added and the ones it removes are removed), the
        wording of the seeded question in asks, and at most one more question for the author.
        {ReviewDeckBuilder.Rules}
        Answer with exactly one JSON object and nothing else:
        {AnswerShape}
        """;

    /// <summary>The finding and its lines as the deck's cache key holds them: <c>F3@src/Leg.cs:40-44</c>.</summary>
    public static string KeyOf(ReviewFinding finding)
    {
        var lines = finding.LineStart is { } start ? $":{start}" + (finding.LineEnd is { } end && end != start ? $"-{end}" : "") : "";
        var key = $"{finding.Key}@{finding.FilePath}{lines}";
        return key.Length <= 1200 ? key : key[..1200];
    }

    /// <summary>The finding from a request: its key (<c>F3</c>, any case) or its id.</summary>
    public static ReviewFinding? Find(IReadOnlyList<ReviewFinding> findings, string wanted)
    {
        var text = wanted.Trim();
        return Guid.TryParse(text, out var id)
            ? findings.FirstOrDefault(f => f.Id == id)
            : findings.FirstOrDefault(f => string.Equals(f.Key, text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The finding as a deck input: its stored lines (kept up to date across iterations), not the round's candidate.</summary>
    internal static FindingCandidate CandidateOf(ReviewFinding finding) =>
        new(finding.Key, "", finding.CheckId ?? "none", finding.Severity, finding.Confidence, finding.FilePath, finding.LineStart ?? 0, finding.LineEnd,
            finding.LineStart is not null, finding.Anchor, finding.Title, finding.Body, finding.Suggestion, finding.Flags, finding.Hunk);

    /// <summary>
    /// The finding's facts. The verifier's reasons come from the latest verify output's assessment of the candidate the finding was made
    /// from (same file, anchor and check); its scores fall back to the ones stored on the finding.
    /// </summary>
    internal static ReviewDeckFindingFacts FactsOf(ReviewFinding finding, IReadOnlyList<FindingCandidate> candidates, VerifyOutput? verify)
    {
        var check = finding.CheckId ?? "none";
        var source = candidates.FirstOrDefault(c => c.File == finding.FilePath && c.Anchor == finding.Anchor
            && string.Equals(c.Check, check, StringComparison.OrdinalIgnoreCase));
        var assessment = source is null ? null : verify?.Assessments?.GetValueOrDefault(source.Cid);
        return FactsOf(finding, assessment);
    }

    private static ReviewDeckFindingFacts FactsOf(ReviewFinding finding, ReviewVerification? assessment)
    {
        var facts = assessment?.Facts ?? finding.VerifierFacts;
        var worth = assessment?.Worth ?? finding.VerifierWorth;
        var verification = facts is null && worth is null && assessment is null
            ? null
            : new ReviewVerification(facts, worth, assessment?.FactsReason, assessment?.WorthReason);
        return new ReviewDeckFindingFacts(finding.Key, finding.Severity.ToString().ToLowerInvariant(), finding.CheckId, finding.CheckWhy, finding.FilePath,
            finding.LineStart, finding.LineEnd, finding.Title, finding.Body, finding.Suggestion, verification);
    }

    /// <summary>The <c>deck.finding</c> input: the finding the model explains, with the code it is on.</summary>
    internal static string Describe(ReviewDeckFindingFacts facts, string? hunk)
    {
        var text = new StringBuilder()
            .Append(facts.Key).Append(" [").Append(facts.Severity).Append(']').AppendLine(facts.CheckId is { } check ? $" check {check}" : "")
            .Append("at ").AppendLine(Where(facts))
            .Append("title: ").AppendLine(facts.Title)
            .AppendLine("body:").AppendLine(ReviewPromptContext.CapLines(facts.Body, 4_000));
        if (!string.IsNullOrWhiteSpace(facts.Suggestion))
            text.AppendLine("suggested fix:").AppendLine(ReviewPromptContext.CapLines(facts.Suggestion, 3_000));
        if (facts.Verification is { } v)
            text.Append("verify: facts ").Append(Score(v.Facts)).Append(v.FactsReason is { } fr ? $" ({fr})" : "")
                .Append(", worth ").Append(Score(v.Worth)).AppendLine(v.WorthReason is { } wr ? $" ({wr})" : "");
        if (!string.IsNullOrWhiteSpace(hunk))
            text.AppendLine("code at the finding:").AppendLine(ReviewPromptContext.CapLines(hunk, 4_000));
        return text.ToString();
    }

    /// <summary>The finding deck's slides: the claim, the flows, the evidence, what verify checked and the question for the author.</summary>
    internal static List<DeckSlide> Slides(ReviewDeckDraft draft, DeckSummaryBlock summary, List<DeckFlowBlock> flows, List<DeckQuestionBlock> questions)
    {
        var facts = draft.Finding ?? throw new InvalidOperationException("A finding deck is made from its finding.");
        var slides = new List<DeckSlide> { ClaimSlide(summary, facts, draft.Inputs.Findings.Count > 0) };
        slides.AddRange(flows.Select(f => new DeckSlide("Call path", f.Title, "single", [[f]])));
        slides.Add(EvidenceSlide(draft, facts));
        slides.Add(VerifySlide(facts));
        var asked = questions.Take(MaxQuestions).ToList<DeckBlock>();
        if (asked.Count > 0)
            slides.Add(new DeckSlide("Questions", "The question for the author", "single", [asked]));
        return slides;
    }

    private static DeckSlide ClaimSlide(DeckSummaryBlock summary, ReviewDeckFindingFacts facts, bool verified)
    {
        List<DeckBlock> claim =
        [
            new DeckCardBlock($"{facts.Key} · {facts.Severity}" + (facts.CheckId is { } check ? $" · {check}" : ""),
                new DeckText($"{facts.Title}\n{Where(facts)}", verified ? "verified" : "documented")),
            new DeckCardBlock("What the review found", new DeckText(Clip(facts.Body, 1_200), "inferred")),
        ];
        if (!string.IsNullOrWhiteSpace(facts.Suggestion))
            claim.Add(new DeckCardBlock("Suggested fix", new DeckText(Clip(facts.Suggestion, 1_200), "inferred")));
        return new DeckSlide(ClaimKicker, facts.Title, "two-even", [[summary], claim]);
    }

    /// <summary>
    /// The hunk at the finding's line (opened at its declaration when the hunk is long and starts the file), then up to three changed
    /// hunks that call the method or function the line is in; a <c>missing</c> card when the line or its callers are not in the diff.
    /// </summary>
    internal static DeckSlide EvidenceSlide(ReviewDeckDraft draft, ReviewDeckFindingFacts facts)
    {
        var hunks = draft.Hunks.Hunks;
        var at = facts.Line is { } line
            ? hunks.FirstOrDefault(h => h.Path == facts.Path && line >= h.NewStart && line < h.NewStart + Math.Max(1, h.NewLines))
            : null;
        var blocks = new List<DeckBlock>();
        if (at is null)
        {
            blocks.Add(new DeckCardBlock("Where", new DeckText(facts.Line is null
                ? $"{facts.Path}: the finding names no line."
                : $"{Where(facts)} is not a changed line at this head; the finding's own hunk is in its inline comment.", "missing")));
            return new DeckSlide(EvidenceKicker, Where(facts), "single", [blocks]);
        }

        blocks.Add(new DeckHunkBlock(at.Id, new DeckText($"{Where(facts)}: the line the finding is on.", "verified"))
        {
            From = ReviewDeckReadFirst.StartOf(at, draft.Inputs.Findings),
        });
        if (ReviewDeckReadFirst.EnclosingName(at, facts.Line!.Value) is { } name)
        {
            var callers = hunks.Where(h => h.Id != at.Id && h.Lines.Any(l => l.New is not null && ReviewDeckReadFirst.Calls(l.Text, name)))
                .Take(MaxCallers).ToList();
            blocks.AddRange(callers.Select(h => new DeckHunkBlock(h.Id, new DeckText($"{h.Path} calls `{name}`.", "verified"))));
            if (callers.Count == 0)
                blocks.Add(new DeckCardBlock("Callers", new DeckText($"No other changed hunk calls `{name}`; callers outside the diff are not shown.", "missing")));
        }

        return new DeckSlide(EvidenceKicker, Where(facts), "single", [blocks]);
    }

    /// <summary>The verifier's facts and worth scores with its reasons, and the check the finding came from.</summary>
    internal static DeckSlide VerifySlide(ReviewDeckFindingFacts facts)
    {
        var blocks = new List<DeckBlock>();
        if (facts.Verification is { } v)
        {
            blocks.Add(new DeckCardBlock($"Facts {Score(v.Facts)}", v.FactsReason is { } factsReason
                ? new DeckText(factsReason, "inferred") : new DeckText("The verifier gave no reason for its facts score.", "missing")));
            blocks.Add(new DeckCardBlock($"Worth {Score(v.Worth)}", v.WorthReason is { } worthReason
                ? new DeckText(worthReason, "inferred") : new DeckText("The verifier gave no reason for its worth score.", "missing")));
        }
        else
        {
            blocks.Add(new DeckCardBlock("Not verified", new DeckText(
                "The verifier left no scores for this finding: verify was off for the run, or the finding came from a thread on the PR.", "missing")));
        }

        if (facts.CheckId is { } check)
            blocks.Add(new DeckCardBlock($"Check {check}", string.IsNullOrWhiteSpace(facts.CheckWhy)
                ? new DeckText("The check says nothing about why it matters.", "missing") : new DeckText(facts.CheckWhy, "documented")));
        return new DeckSlide(VerifyKicker, "What verify checked", "single", [blocks]);
    }

    /// <summary>
    /// Writes and stores the deck for <paramref name="finding"/> at the walk's iteration: one model call on <paramref name="chain"/>, the
    /// whole deck at once (no outline, no incremental update).
    /// </summary>
    internal static async Task<ReviewDeckGenerated> GenerateAsync(ReviewWalk walk, string chain, ReviewFinding finding, string source,
        string? createdBy, CancellationToken ct)
    {
        var all = await ReviewDeckSteps.InputsAsync(walk, finding.FilePath, ct);
        // Publish maps the verifier's candidate IDs to persistent finding keys. The two ID
        // spaces are independent. Never use a stored finding key to look up a candidate score.
        var publication = ReviewInputResolver.Read<PublishOutput>(walk.LatestOf("Publish"));
        var facts = publication is null
            ? FactsOf(finding, ReviewDeckSteps.PendingCandidates(walk), ReviewWalk.Output<VerifyOutput>(walk.LatestOf("VerifyFindings")))
            : FactsOf(finding, publication.VerificationByFinding?.GetValueOrDefault(finding.Key));
        // A closed or unverified finding can be explained without accrediting it as a current finding.
        var eligible = all.Findings.Any(c => c.Cid == finding.Key && c.File == finding.FilePath && c.Anchor == finding.Anchor);
        var inputs = all with { Findings = eligible ? [CandidateOf(finding)] : [], Selection = null };
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, ReviewDeckKinds.Finding, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>(), ReviewDeckKinds.Finding, prompt);
        draft = draft with
        {
            Finding = facts,
            Request = draft.Request with { Inputs = [.. draft.Request.Inputs, new CompletionInput("deck.finding", Describe(facts, finding.Hunk))] },
        };

        var answered = await walk.Services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
            ReviewDeckSteps.Timed(walk, draft.Request) with { CorrelationId = $"deck-finding-{walk.Run.Id:N}-{finding.Key}" },
            ReviewDeckBuilder.RejectAnswerFor(ReviewDeckKinds.Finding), 0, ct);
        var head = inputs.HeadSha;
        var result = await ReviewDeckBuilder.AssembleAsync(draft, answered.Text, (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        var story = result.Story with { Prompts = prompt.Stamp, WorkflowRevisionId = walk.Run.WorkflowRevisionId };
        prompt.Record(walk);

        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head, BaseSha = inputs.BaseSha,
            Iteration = walk.Iteration.Iteration, Kind = ReviewDeckKinds.Finding, PromptVersion = prompt.Version, Finding = KeyOf(finding),
            InputTokens = answered.Calls.Sum(c => c.InputTokens), OutputTokens = answered.Calls.Sum(c => c.OutputTokens),
            Title = Clip($"{finding.Key}: {finding.Title} ({inputs.Repo}{(inputs.Number is { } n ? $"#{n}" : "")} at {Short(head)})", 500),
            FocusFile = finding.FilePath, Source = source, CreatedBy = createdBy, Slides = story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
            ProblemsJson = JsonSerializer.Serialize(result.Problems, ReviewWalk.Json), Model = answered.ServedBy.ResolvedModel, CostUsd = answered.CostUsd,
            CreatedAt = walk.Now(),
        };
        // A scope of its own: the walk's unit of work is the executor's, and a deck save must not flush the walk's pending rows.
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().AddAsync(deck, ct);
        return new ReviewDeckGenerated(deck, result.Problems, NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    private static string Where(ReviewDeckFindingFacts facts) =>
        facts.Line is { } line ? $"{facts.Path}:{line}" + (facts.LineEnd is { } end && end > line ? $"-{end}" : "") : facts.Path;

    private static string Score(double? score) => score is { } s ? s.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "none";

    private static string Clip(string text, int max) => text.Length <= max ? text.Trim() : text[..max].TrimEnd() + "…";

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
