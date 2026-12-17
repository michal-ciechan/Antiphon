using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using static Antiphon.Server.Application.Review.Deck.ReviewDeckBuilder;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #219: one pull request of a deck over several, as read from its review run: where it is, the head and base it is pinned at,
/// its URL, and (when it has a readable review run) its deck draft (the hunks, the test rows, the seeded questions and the run's
/// categorise and findings) and a reader for its files at that head. A PR of a release range with no review run has no draft.
/// </summary>
public sealed record ReviewDeckMemberSource(string Repo, int Number, string Title, Guid? RunId, string HeadSha, string BaseSha, string? Url,
    ReviewDeckDraft? Draft, Func<string, CancellationToken, Task<string?>>? ReadFile);

/// <summary>
/// GitHub #219: the code-written half of a deck over several pull requests and the request for its model-written half. Hunk ids carry
/// their PR's place in the deck (<c>p2-h3</c>); files, hunks, test rows and question references carry their repo.
/// </summary>
public sealed record ReviewDeckMultiDraft(string Kind, string Host, string Repo, string? FromRef, string? ToRef, IReadOnlyList<ReviewDeckMemberSource> Members,
    DeckHunks Hunks, IReadOnlyList<DeckTestRow> Tests, IReadOnlyList<ReviewDeckSeed> Seeds, IReadOnlyList<DeckPrRow> Rows, CompletionRequest Request);

/// <summary>
/// GitHub #219: decks over several pull requests. A <c>linked</c> change shows one flow across the repos and each PR's step in the
/// rollout, with questions whose file:line references resolve in their own repo; a <c>release-range</c> deck lists every PR merged
/// between two refs, grouped by area, with each one's risk badge and test status. Each pins every PR's head SHA (<c>ReviewDeckMembers</c>);
/// a later head of any of them (a push) marks the deck stale. Code writes the PR rows, files, hunks and test rows; one model call
/// writes the rest, checked against each PR's own diff like a single-PR deck.
/// </summary>
public static partial class ReviewDeckMulti
{
    /// <summary>Marks a deck call over several pull requests (it contains <see cref="RequestMarker"/> too, so it counts as a deck call).</summary>
    public const string MultiRequestMarker = "spanning several pull requests";

    private const int MaxMembers = 8;
    private const int MaxRangeMembers = 50;
    private const int MaxQuestions = 8;

    internal const string MultiRules = """
        Label every prose claim: "verified" only when a diff shows it, "documented" when only a PR body claims it, "inferred" for your
        own reading, "missing" when there is no evidence. Flow nodes name the repo they are in, real identifiers from that repo's diff
        in "symbol" and the hunk ids (p1-h1, p2-h3, ...) they come from; a node's state is added, removed, changed or same. Every path
        and line you give must name its repo and be a changed file of that repo's pull request, at a line of its diff or of the file at its
        head. When deck.previous is given the deck is an update: keep what is still true and change what the pull requests in deck.moved
        changed.
        """;

    private const string LinkedShape = """
        {"summary":{"headline":"","why":"","whyLabel":"documented","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}},
         "flows":[{"title":"","nodes":[{"id":"n1","label":"","state":"changed","repo":"owner/name","symbol":"","hunks":["p1-h1"],"path":"","line":1}],"edges":[{"from":"n1","to":"n2","state":"same"}]}],
         "steps":[{"pr":"owner/name#12","text":"","label":"inferred"}],
         "asks":[{"id":"p1-q1","ask":""}],
         "questions":[{"level":"minor","body":"","ask":"","label":"inferred","refs":[{"repo":"owner/name","path":"","line":1}]}],
         "rollout":[{"text":"","label":"inferred"}]}
        """;

    private const string RangeShape = """
        {"summary":{"headline":"","why":"","whyLabel":"documented","points":[{"text":"","label":"inferred"}],"risk":{"level":"low|medium|high","reason":""}},
         "areas":[{"area":"","text":"","label":"inferred"}],
         "rollout":[{"text":"","label":"inferred"}],
         "rollback":[{"text":"","label":"inferred"}],
         "watch":[{"text":"","label":"inferred"}]}
        """;

    private static readonly string LinkedInstructions = $"""
        You write the model half of a {RequestMarker} {MultiRequestMarker} (kind linked change): one change split over the pull requests
        in deck.prs, possibly in different repos (the writer and the reader of the same data may live in different repos: show both).
        Code already wrote each PR's row, the file list, the hunks and the test rows; you write the summary of the whole change, ONE flow
        diagram across the repos, each pull request's step in the rollout (in the order they must ship, "pr" as owner/name#number), the
        wording of the seeded questions, any extra questions, and rollout notes.
        {MultiRules}
        Answer with exactly one JSON object and nothing else:
        {LinkedShape}
        """;

    private static readonly string RangeInstructions = $"""
        You write the model half of a {RequestMarker} {MultiRequestMarker} (kind release over a ref range): every pull request merged
        between the two refs in deck.range, listed in deck.prs with its area, risk badge and test status. Code already grouped them by
        area; you write the summary of the release, one short note per area, the rollout order, the rollback plan and what to watch after
        release.
        {MultiRules}
        Answer with exactly one JSON object and nothing else:
        {RangeShape}
        """;

    private static string InstructionsOf(string kind) => kind == ReviewDeckKinds.ReleaseRange ? RangeInstructions : LinkedInstructions;

    /// <summary>GitHub #220: today's instructions for a deck over several pull requests.</summary>
    internal static string BuiltInText(string kind) => InstructionsOf(kind);

    public static string PromptVersionFor(string kind) =>
        $"v{ReviewDeckSchema.Version}-{kind}-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(InstructionsOf(kind))))[..12]}";

    /// <summary>The most members a deck of <paramref name="kind"/> takes.</summary>
    public static int MaxOf(string kind) => kind == ReviewDeckKinds.ReleaseRange ? MaxRangeMembers : MaxMembers;

    // owner/name#12, a PR URL (https://host/owner/name/pull/12) or #12 (the anchor's repo).
    [GeneratedRegex(@"https?://[^\s/]+/(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/pull/(?<n>\d+)|(?<![\w/])(?<repo>[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)#(?<n>\d+)\b|(?<![\w/#])#(?<n>\d+)\b",
        RegexOptions.CultureInvariant, 250)]
    private static partial Regex PrReference();

    // A ticket key such as CARD-123 or ABC-42.
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,9}-\d{1,7}\b", RegexOptions.CultureInvariant, 250)]
    private static partial Regex TicketKey();

    // A merge commit ("Merge pull request #12 from ...") or a squash merge ("Title (#12)") on the commit's first line.
    [GeneratedRegex(@"^Merge pull request #(?<n>\d+)\b|\(#(?<n>\d+)\)\s*$", RegexOptions.CultureInvariant, 250)]
    private static partial Regex MergedPr();

    /// <summary>The pull requests <paramref name="text"/> names: <c>owner/name#12</c>, a PR URL, or <c>#12</c> of <paramref name="repo"/>.</summary>
    public static IReadOnlyList<(string Repo, int Number)> References(string? text, string repo)
    {
        var found = new List<(string, int)>();
        if (string.IsNullOrWhiteSpace(text))
            return found;
        try
        {
            foreach (Match match in PrReference().Matches(text))
            {
                if (!int.TryParse(match.Groups["n"].Value, out var n) || n <= 0)
                    continue;
                var at = match.Groups["repo"].Success && match.Groups["repo"].Value.Length > 0 ? match.Groups["repo"].Value : repo;
                if (!found.Any(f => string.Equals(f.Item1, at, StringComparison.OrdinalIgnoreCase) && f.Item2 == n))
                    found.Add((at, n));
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return found;
    }

    /// <summary>The ticket keys in the texts, in order: <paramref name="pattern"/> (the facts' change-ticket pattern) when set, else <c>ABC-123</c>.</summary>
    public static IReadOnlyList<string> Tickets(string? pattern, params string?[] texts)
    {
        if (!string.IsNullOrWhiteSpace(pattern))
            return ReviewChangeTicket.Find(pattern, texts);
        var keys = new List<string>();
        try
        {
            foreach (var text in texts.Where(t => !string.IsNullOrWhiteSpace(t)))
                foreach (Match match in TicketKey().Matches(text!))
                    if (!keys.Contains(match.Value, StringComparer.Ordinal))
                        keys.Add(match.Value);
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return keys;
    }

    /// <summary>The PR numbers merged by <paramref name="commits"/> (merge or squash commits), in commit order.</summary>
    public static IReadOnlyList<int> MergedPullRequests(IEnumerable<CodeHostCommit> commits)
    {
        var numbers = new List<int>();
        foreach (var commit in commits)
        {
            var first = (commit.Message ?? "").Split('\n', 2)[0].Trim();
            try
            {
                if (MergedPr().Match(first) is { Success: true } match && int.TryParse(match.Groups["n"].Value, out var n) && !numbers.Contains(n))
                    numbers.Add(n);
            }
            catch (RegexMatchTimeoutException)
            {
            }
        }

        return numbers;
    }

    /// <summary>A PR's area: the top-level folder most of its production files (else any files) are in; <c>unknown</c> without a review run.</summary>
    internal static string AreaOf(ReviewDeckMemberSource member)
    {
        if (member.Draft is not { } draft || draft.Hunks.Files.Count == 0)
            return "unknown";
        var files = draft.Hunks.Files.Where(f => f.Kind == "production").ToList() is { Count: > 0 } production ? production : draft.Hunks.Files.ToList();
        return files.Select(f => f.Path.Replace('\\', '/')).Select(p => p.Contains('/') ? p[..p.IndexOf('/')] : "(root)")
            .GroupBy(a => a, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
    }

    private static (string Tests, string Tone) TestsOf(ReviewDeckMemberSource member)
    {
        if (member.Draft is not { } draft)
            return ("no review run", "info");
        if (draft.Inputs.Signals is { CheckRuns.Count: > 0 } signals)
        {
            var failing = signals.CheckRuns.Count(r => r.Conclusion is "failure" or "timed_out" or "cancelled" or "action_required");
            var pending = signals.CheckRuns.Count(r => r.Conclusion is null);
            return failing > 0 ? ($"{failing} checks failing", "risk") : pending > 0 ? ($"{pending} checks pending", "warn")
                : ($"{signals.CheckRuns.Count} checks passing", "ok");
        }

        var inPr = draft.Tests.Count(t => t.Status == "in-pr");
        return inPr > 0 ? ($"{inPr} tests in the PR", "ok") : ("no tests in the PR", "warn");
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private static string Label(ReviewDeckMemberSource m) => $"{m.Repo}#{m.Number}";

    /// <summary>Builds the code-written half and the request of a deck over <paramref name="members"/> (the first is the run it was asked from).</summary>
    public static ReviewDeckMultiDraft Prepare(string kind, string host, string repo, string? fromRef, string? toRef, IReadOnlyList<ReviewDeckMemberSource> members,
        string? previousStory = null, IReadOnlyList<string>? moved = null, ReviewDeckPrompt? prompt = null)
    {
        var files = new List<DeckFile>();
        var hunks = new List<DeckHunk>();
        var tests = new List<DeckTestRow>();
        var seeds = new List<ReviewDeckSeed>();
        var rows = new List<DeckPrRow>();
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            var prefix = $"p{i + 1}-";
            var (testsLine, tone) = TestsOf(m);
            var risk = m.Draft is { } d0 ? CodeRisk(d0.Inputs).Level : "unknown";
            rows.Add(new DeckPrRow(m.Repo, m.Number, m.Title, m.HeadSha, m.Url, AreaOf(m), risk, testsLine, tone, null, m.RunId));
            if (m.Draft is not { } draft)
                continue;
            files.AddRange(draft.Hunks.Files.Select(f => f with { Repo = m.Repo }));
            hunks.AddRange(draft.Hunks.Hunks.Select(h => h with { Id = prefix + h.Id, Repo = m.Repo }));
            tests.AddRange(draft.Tests.Select(t => t with { Name = $"{Label(m)}: {t.Name}", Ref = t.Ref is null ? null : t.Ref with { Repo = m.Repo } }));
            foreach (var seed in draft.Seeds)
            {
                if (seeds.Count >= MaxQuestions)
                    break;
                seeds.Add(seed with { Id = prefix + seed.Id, Body = $"{Label(m)}: {seed.Body}", Refs = seed.Refs.Select(r => r with { Repo = m.Repo }).ToList() });
            }
        }

        var deckHunks = new DeckHunks(1, toRef ?? members.FirstOrDefault()?.HeadSha ?? "", files, hunks);
        var instructions = prompt is { Changed: true } ? prompt.Instructions : null;
        return new ReviewDeckMultiDraft(kind, host, repo, fromRef, toRef, members, deckHunks, tests, seeds, rows,
            Request(kind, fromRef, toRef, members, rows, seeds, tests, previousStory, moved, instructions));
    }

    private static CompletionRequest Request(string kind, string? fromRef, string? toRef, IReadOnlyList<ReviewDeckMemberSource> members,
        IReadOnlyList<DeckPrRow> rows, IReadOnlyList<ReviewDeckSeed> seeds, IReadOnlyList<DeckTestRow> tests, string? previousStory, IReadOnlyList<string>? moved,
        string? instructions = null)
    {
        var range = kind == ReviewDeckKinds.ReleaseRange;
        var prs = string.Join("\n", members.Select((m, i) =>
            $"p{i + 1} {Label(m)} [area {rows[i].Area}, risk {rows[i].Risk}, tests {rows[i].Tests}] head {m.HeadSha} base {m.BaseSha}: {m.Title}"));
        var bodies = new StringBuilder();
        var files = new StringBuilder();
        var diffs = new StringBuilder();
        var perDiff = Math.Max(2_000, 24_000 / Math.Max(1, members.Count(m => m.Draft is not null)));
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            if (m.Draft is not { } draft)
                continue;
            if (!string.IsNullOrWhiteSpace(draft.Inputs.Body))
                bodies.Append($"### p{i + 1} {Label(m)}\n{ReviewPromptContext.CapLines(draft.Inputs.Body, range ? 400 : 1_500)}\n");
            foreach (var file in draft.Hunks.Files.Take(range ? 8 : 60))
            {
                var ids = range ? "" : " hunks: " + string.Join(",", draft.Hunks.Hunks.Where(h => h.Path == file.Path).Select(h => $"p{i + 1}-{h.Id}(+{h.NewStart},{h.NewLines})"));
                files.Append($"p{i + 1} {m.Repo} {file.Path} [{file.Kind}, {file.Status}, +{file.Additions}/-{file.Deletions}]{ids}\n");
            }

            if (!range && draft.Inputs.Diff is { } diff)
                diffs.Append($"### p{i + 1} {Label(m)}\n{ReviewPromptContext.CapLines(diff, perDiff)}\n");
        }

        List<CompletionInput> inputs =
        [
            new("deck.prs", prs.Length == 0 ? ReviewPromptInputs.Unavailable : prs),
        ];
        if (range)
            inputs.Add(new("deck.range", $"from {fromRef} to {toRef}: {members.Count} pull requests merged"));
        inputs.Add(new("deck.bodies", bodies.Length == 0 ? ReviewPromptInputs.Unavailable : bodies.ToString()));
        inputs.Add(new("deck.files", files.Length == 0 ? ReviewPromptInputs.Unavailable : files.ToString()));
        if (!range)
        {
            inputs.Add(new("deck.seeded-questions", seeds.Count == 0 ? "none"
                : string.Join("\n", seeds.Select(s => $"{s.Id} [{s.Level}, {s.Source}] {s.Body}"
                    + (s.Refs.Count > 0 ? $" at {string.Join(", ", s.Refs.Select(r => $"{r.Repo} {r.Path}:{r.Line}"))}" : "")))));
            inputs.Add(new("deck.tests", string.Join("\n", tests.Select(t => $"{t.Layer} {t.Status}: {t.Name}"))));
            inputs.Add(new("deck.diff", diffs.Length == 0 ? ReviewPromptInputs.Unavailable : diffs.ToString()));
        }

        if (previousStory is not null)
        {
            inputs.Add(new("deck.previous", ReviewPromptContext.CapLines(previousStory, 12_000)));
            inputs.Add(new("deck.moved", moved is { Count: > 0 } ? string.Join("\n", moved) : "none"));
        }

        return new CompletionRequest(instructions ?? InstructionsOf(kind), inputs, "text");
    }

    /// <summary>Null when <paramref name="text"/> is a deck-over-several answer of <paramref name="kind"/>; otherwise why not.</summary>
    public static Func<string, string?> RejectAnswer(string kind) => text => TryParse(text, out _, out var reason) ? null : reason;

    internal static bool TryParse(string text, out MultiAnswer answer, out string reason)
    {
        answer = null!;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            reason = "The answer holds no JSON object.";
            return false;
        }

        try
        {
            answer = JsonSerializer.Deserialize<MultiAnswer>(text[start..(end + 1)], AnswerJson)!;
        }
        catch (JsonException ex)
        {
            reason = $"The answer is not the deck's JSON: {ex.Message}";
            return false;
        }

        if (answer?.Summary is not { Headline.Length: > 0, Why: not null, Risk.Level: { } level } || !ReviewDeckSchema.RiskLevels.Contains(level))
        {
            reason = "summary needs headline, why and risk.level low, medium or high.";
            return false;
        }

        reason = "";
        return true;
    }

    /// <summary>
    /// Assembles the deck from the draft and the model's admitted answer: every hunk id, identifier and file:line is checked against the
    /// diff of the PR in the repo it names (and that PR's file at its pinned head for a line outside its diff).
    /// </summary>
    public static async Task<ReviewDeckResult> AssembleAsync(ReviewDeckMultiDraft draft, string answerText, CancellationToken ct)
    {
        if (!TryParse(answerText, out var answer, out var reason))
            throw new FormatException(reason);
        var problems = new List<string>();
        var withDraft = draft.Members.Where(m => m.Draft is not null).ToList();
        var hunkIds = draft.Hunks.Hunks.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        var diffText = string.Join("\n", draft.Hunks.Hunks.SelectMany(h => h.Lines).Select(l => l.Text));
        var fileLines = new Dictionary<(string, string), string[]?>();

        ReviewDeckMemberSource? MemberOf(string? repo, string path) =>
            repo is { Length: > 0 }
                ? withDraft.FirstOrDefault(m => string.Equals(m.Repo, repo.Trim(), StringComparison.OrdinalIgnoreCase))
                : withDraft.Where(m => m.Draft!.Hunks.Files.Any(f => f.Path == path)).ToList() is { Count: 1 } only ? only[0] : null;

        async Task<DeckRef?> CheckRef(string? repo, string? path, int? line, string where)
        {
            if (string.IsNullOrWhiteSpace(path) || line is null)
                return null;
            var member = MemberOf(repo, path);
            if (member is null || member.Draft!.Hunks.Files.All(f => f.Path != path))
            {
                problems.Add($"{where}: {repo} {path} is not a changed file of a pull request in the deck; the reference was dropped.");
                return null;
            }

            if (line < 1)
            {
                problems.Add($"{where}: {path}:{line} is not a line; the reference was dropped.");
                return null;
            }

            if (ReviewDeckHunksBuilder.InDiff(member.Draft.Hunks, path, line.Value))
                return new DeckRef(path, line.Value, true) { Repo = member.Repo };
            if (!fileLines.TryGetValue((member.Repo, path), out var lines))
            {
                string? text = null;
                try
                {
                    text = member.ReadFile is null ? null : await member.ReadFile(path, ct);
                }
                catch (CodeHostException)
                {
                }

                fileLines[(member.Repo, path)] = lines = text?.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            }

            if (lines is not null && line > lines.Length)
            {
                problems.Add($"{where}: {member.Repo} {path}:{line} is past the end of the file at its head; the reference was dropped.");
                return null;
            }

            return new DeckRef(path, line.Value, false) { Repo = member.Repo };
        }

        // Flows across the repos: each node's hunks, identifier and file:line checked in its own repo.
        var flows = new List<DeckFlowBlock>();
        foreach (var (flow, index) in (answer.Flows ?? []).Take(2).Select((f, i) => (f, i)))
        {
            var nodes = new List<DeckFlowNode>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in (flow.Nodes ?? []).Take(16))
            {
                var id = string.IsNullOrWhiteSpace(node.Id) || !ids.Add(node.Id) ? $"n{nodes.Count + 1}x" : node.Id;
                ids.Add(id);
                var where = $"flow {index + 1} node {id}";
                var nodeHunks = (node.Hunks ?? []).Where(hunkIds.Contains).Distinct().ToList();
                foreach (var unknown in (node.Hunks ?? []).Where(h => !hunkIds.Contains(h)))
                    problems.Add($"{where}: hunk {unknown} is not in any diff; dropped.");
                string? symbol = null;
                if (!string.IsNullOrWhiteSpace(node.Symbol))
                {
                    if (diffText.Contains(node.Symbol.Trim(), StringComparison.Ordinal))
                        symbol = node.Symbol.Trim();
                    else
                        problems.Add($"{where}: identifier {node.Symbol} is not in any diff; the node is labelled inferred.");
                }

                var reference = await CheckRef(node.Repo, node.Path, node.Line, where);
                var repo = reference?.Repo ?? node.Repo?.Trim();
                var label = Clip(node.Label, 80) is { Length: > 0 } l ? l : id;
                if (repo is { Length: > 0 } && !label.Contains(repo, StringComparison.OrdinalIgnoreCase))
                    label = $"{repo[(repo.IndexOf('/') + 1)..]}: {label}";
                var state = ReviewDeckSchema.NodeStates.Contains(node.State ?? "") ? node.State! : "same";
                nodes.Add(new DeckFlowNode(id, label, state, nodeHunks, reference, symbol, symbol is not null || nodeHunks.Count > 0 ? "verified" : "inferred"));
            }

            var edges = (flow.Edges ?? []).Where(e => ids.Contains(e.From ?? "") && ids.Contains(e.To ?? ""))
                .Select(e => new DeckFlowEdge(e.From!, e.To!, ReviewDeckSchema.NodeStates.Contains(e.State ?? "") ? e.State! : "same")).ToList();
            if (nodes.Count > 0)
                flows.Add(new DeckFlowBlock($"flow{index + 1}", Clip(flow.Title, 120) is { Length: > 0 } title ? title : "Across the repos", nodes, edges));
        }

        // Questions: each PR's seeds first (worded by the model when it answered for them), then the model's own.
        var asks = (answer.Asks ?? []).Where(a => a.Id is not null && !string.IsNullOrWhiteSpace(a.Ask))
            .GroupBy(a => a.Id!).ToDictionary(g => g.Key, g => g.First().Ask!, StringComparer.Ordinal);
        var questions = draft.Seeds.Select(s => new DeckQuestionBlock(s.Level, new DeckText(s.Body, s.Source == "finding" ? "verified" : "missing"),
            Clip(asks.GetValueOrDefault(s.Id), 400) is { Length: > 0 } ask ? ask : s.DefaultAsk, s.Refs, s.Source, s.CheckId)).ToList();
        foreach (var (question, index) in (answer.Questions ?? []).Select((q, i) => (q, i)))
        {
            if (questions.Count >= MaxQuestions || string.IsNullOrWhiteSpace(question.Body))
                break;
            var refs = new List<DeckRef>();
            foreach (var r in question.Refs ?? [])
                if (await CheckRef(r.Repo, r.Path, r.Line, $"question {index + 1}") is { } ok)
                    refs.Add(ok);
            var level = ReviewDeckSchema.QuestionLevels.Contains(question.Level ?? "") ? question.Level! : "question";
            questions.Add(new DeckQuestionBlock(level, Text(question.Body, question.Label, refs.Count > 0), Clip(question.Ask, 400) ?? "", refs, "model", null));
        }

        // Summary: the model's prose, code's totals over every PR, and the highest of each PR's code risk and the model's.
        var files = draft.Hunks.Files;
        var totals = new DeckTotals(files.Count,
            files.Where(f => f.Kind == "production").Sum(f => f.Additions), files.Where(f => f.Kind == "production").Sum(f => f.Deletions),
            files.Where(f => f.Kind == "test").Sum(f => f.Additions), files.Where(f => f.Kind == "test").Sum(f => f.Deletions));
        var worst = draft.Rows.Where(r => r.Risk != "unknown").OrderByDescending(r => Rank(r.Risk)).FirstOrDefault();
        var modelRisk = answer.Summary!.Risk!.Level!;
        var risk = worst is not null && Rank(worst.Risk) >= Rank(modelRisk)
            ? new DeckRisk(worst.Risk, new DeckText($"{worst.Repo}#{worst.Number} has the highest code risk ({worst.Risk}).", "verified"))
            : new DeckRisk(modelRisk, Text(answer.Summary.Risk.Reason ?? "", "inferred", false));
        var summary = new DeckSummaryBlock(Text(answer.Summary.Headline!, "inferred", false), Text(answer.Summary.Why!, answer.Summary.WhyLabel ?? "inferred", false),
            (answer.Summary.Points ?? []).Take(6).Select(p => Text(p.Text ?? "", p.Label, ReviewDeckBuilder.IdentifiersInDiff(p.Text, diffText)))
                .Where(p => p.Text.Length > 0).ToList(), totals, risk);

        var slides = draft.Kind == ReviewDeckKinds.ReleaseRange
            ? RangeSlides(draft, summary, answer)
            : LinkedSlides(draft, summary, flows, questions, answer, problems);
        var story = new DeckStory(ReviewDeckSchema.Version, PrBlock(draft), slides)
        {
            Kind = draft.Kind,
            Prs = draft.Members.Select(m => new DeckPr(draft.Host, m.Repo, m.Number, m.Title, m.BaseSha, m.HeadSha, m.Draft?.Inputs.Author, m.Url, null, []))
                .ToList(),
        };
        return new ReviewDeckResult(story, draft.Hunks, problems);
    }

    private static DeckPr PrBlock(ReviewDeckMultiDraft draft)
    {
        var repos = draft.Members.Select(m => m.Repo).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var chip = new DeckChip($"{draft.Members.Count} pull requests in {repos} repo{(repos == 1 ? "" : "s")}", "info");
        if (draft.Kind == ReviewDeckKinds.ReleaseRange)
            return new DeckPr(draft.Host, draft.Repo, null, $"Release {draft.FromRef}..{draft.ToRef}", draft.FromRef ?? "", draft.ToRef ?? "", null, null, null,
                [chip, .. draft.Rows.GroupBy(r => r.Risk).Where(g => g.Key is "high" or "medium").Select(g => new DeckChip($"{g.Count()} {g.Key} risk", g.Key == "high" ? "risk" : "warn"))]);
        var anchor = draft.Members[0];
        var block = anchor.Draft is { } d
            ? ReviewDeckBuilder.PrBlock(d.Inputs, null)
            : new DeckPr(draft.Host, anchor.Repo, anchor.Number, anchor.Title, anchor.BaseSha, anchor.HeadSha, null, anchor.Url, null, []);
        return block with { Title = $"Linked change: {block.Title}", Chips = [chip, .. block.Chips] };
    }

    private static List<DeckSlide> LinkedSlides(ReviewDeckMultiDraft draft, DeckSummaryBlock summary, List<DeckFlowBlock> flows,
        List<DeckQuestionBlock> questions, MultiAnswer answer, List<string> problems)
    {
        // Each PR's step in the rollout, in the model's order; a PR the model gave no step gets a missing one at the end.
        var steps = new List<DeckText>();
        var stepOf = new Dictionary<int, string>();
        foreach (var step in answer.Steps ?? [])
        {
            if (string.IsNullOrWhiteSpace(step.Text))
                continue;
            var named = References(step.Pr, draft.Members[0].Repo).FirstOrDefault();
            var at = draft.Members.Select((m, i) => (m, i)).FirstOrDefault(x =>
                string.Equals(x.m.Repo, named.Repo, StringComparison.OrdinalIgnoreCase) && x.m.Number == named.Number
                || string.Equals(step.Pr?.Trim(), $"p{x.i + 1}", StringComparison.OrdinalIgnoreCase));
            if (at.m is null)
            {
                problems.Add($"rollout step for {step.Pr} names no pull request of the deck; dropped.");
                continue;
            }

            if (stepOf.ContainsKey(at.i))
                continue;
            var text = Clip(step.Text, 300)!;
            stepOf[at.i] = $"step {stepOf.Count + 1}: {text}";
            steps.Add(Text($"{Label(at.m)}: {text}", step.Label, false));
        }

        for (var i = 0; i < draft.Members.Count; i++)
            if (!stepOf.ContainsKey(i))
                steps.Add(new DeckText($"{Label(draft.Members[i])}: no step given; check where it ships in the rollout.", "missing"));
        var rows = draft.Rows.Select((r, i) => r with { Step = stepOf.GetValueOrDefault(i) }).ToList();

        var slides = new List<DeckSlide>
        {
            new("The change", summary.Headline.Text, "two", [[summary], [new DeckPrsBlock(null, rows)]]),
        };
        foreach (var flow in flows)
            slides.Add(new("Call path", flow.Title, "single", [[flow]]));
        List<DeckBlock> plan = [new DeckPlanBlock(steps)];
        if ((answer.Rollout ?? []).Any(s => !string.IsNullOrWhiteSpace(s.Text)))
            plan.Add(new DeckPlanBlock(Steps(answer.Rollout, "")));
        slides.Add(new("Rollout", "Each pull request's step in the rollout", "single", [plan]));
        if (questions.Count > 0)
        {
            var half = (questions.Count + 1) / 2;
            slides.Add(new("Questions", "What to ask the authors", questions.Count > 2 ? "two-even" : "single",
                questions.Count > 2 ? [questions.Take(half).ToList<DeckBlock>(), questions.Skip(half).ToList<DeckBlock>()] : [questions.ToList<DeckBlock>()]));
        }

        slides.Add(new("Test plan", "What is tested in each pull request", "single", [[new DeckTestsBlock(draft.Tests)]]));
        return slides;
    }

    private static List<DeckSlide> RangeSlides(ReviewDeckMultiDraft draft, DeckSummaryBlock summary, MultiAnswer answer)
    {
        var notes = (answer.Areas ?? []).Where(a => !string.IsNullOrWhiteSpace(a.Area) && !string.IsNullOrWhiteSpace(a.Text))
            .GroupBy(a => a.Area!.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byArea = new List<DeckBlock>();
        foreach (var area in draft.Rows.GroupBy(r => r.Area ?? "unknown", StringComparer.Ordinal).OrderBy(g => g.Key == "unknown" ? 1 : 0).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            byArea.Add(new DeckPrsBlock(area.Key, area.ToList()));
            if (notes.TryGetValue(area.Key, out var note))
                byArea.Add(new DeckCardBlock($"{area.Key}: what changed", Text(note.Text!, note.Label, false)));
        }

        return
        [
            new("The release", summary.Headline.Text, "single", [[summary]]),
            new("Pull requests", $"Merged between {draft.FromRef} and {draft.ToRef}, by area", "single", [byArea]),
            new("Rollout", "Rollout order", "single", [[new DeckPlanBlock(Steps(answer.Rollout, "No rollout order in the PR bodies."))]]),
            new("Rollback", "How to roll back", "single", [[new DeckPlanBlock(Steps(answer.Rollback, "No rollback plan in the PR bodies."))]]),
            new("Watch after release", "What to watch after release", "single", [[new DeckPlanBlock(Steps(answer.Watch, "Nothing to watch named in the PR bodies."))]]),
        ];
    }

    /// <summary>
    /// An update of a deck over several pull requests: a slide that comes out byte-for-byte as the previous deck's slide of the same
    /// kicker and title is carried (its previous JSON kept); any other is updated or added, and a previous slide with no successor removed.
    /// </summary>
    public static (DeckStory Story, IReadOnlyList<ReviewDeckSlideChange> Changes) Carry(DeckStory previous, DeckStory story, string previousHead)
    {
        static string Json(DeckSlide s) => JsonSerializer.Serialize(s, ReviewWalk.Json);
        var used = new HashSet<int>();
        var slides = story.Slides.ToList();
        var changes = new List<ReviewDeckSlideChange>();
        var keys = ReviewDeckIncremental.Keys(story);
        for (var i = 0; i < slides.Count; i++)
        {
            var old = Enumerable.Range(0, previous.Slides.Count).FirstOrDefault(j => !used.Contains(j)
                && previous.Slides[j].Kicker == slides[i].Kicker && previous.Slides[j].Title == slides[i].Title, -1);
            if (old < 0)
                old = Enumerable.Range(0, previous.Slides.Count).FirstOrDefault(j => !used.Contains(j) && previous.Slides[j].Kicker == slides[i].Kicker, -1);
            if (old < 0)
            {
                changes.Add(new(i, keys[i], slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Added, "new slide"));
                continue;
            }

            used.Add(old);
            if (Json(previous.Slides[old]) == Json(slides[i]))
            {
                slides[i] = previous.Slides[old];
                changes.Add(new(i, keys[i], slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Unchanged,
                    $"carried from {Short(previousHead)} (no change)", previousHead));
            }
            else
            {
                changes.Add(new(i, keys[i], slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Updated, "rewritten for the pull requests that moved"));
            }
        }

        var oldKeys = ReviewDeckIncremental.Keys(previous);
        for (var j = 0; j < previous.Slides.Count; j++)
            if (!used.Contains(j))
                changes.Add(new(-1, oldKeys[j], previous.Slides[j].Kicker, previous.Slides[j].Title, ReviewDeckSlideChange.Removed, "no longer in the deck"));
        return (story with { Slides = slides }, changes);
    }

    // The model's answer for a deck over several pull requests.
    internal sealed record MultiAnswer(AnswerSummary? Summary, IReadOnlyList<MultiFlow>? Flows, IReadOnlyList<MultiStep>? Steps, IReadOnlyList<MultiArea>? Areas,
        IReadOnlyList<AnswerAsk>? Asks, IReadOnlyList<MultiQuestion>? Questions, IReadOnlyList<AnswerText>? Rollout, IReadOnlyList<AnswerText>? Rollback,
        IReadOnlyList<AnswerText>? Watch);

    internal sealed record MultiFlow(string? Title, IReadOnlyList<MultiNode>? Nodes, IReadOnlyList<AnswerEdge>? Edges);

    internal sealed record MultiNode(string? Id, string? Label, string? State, string? Repo, string? Symbol, IReadOnlyList<string>? Hunks, string? Path, int? Line);

    internal sealed record MultiStep(string? Pr, string? Text, string? Label);

    internal sealed record MultiArea(string? Area, string? Text, string? Label);

    internal sealed record MultiQuestion(string? Level, string? Body, string? Ask, string? Label, IReadOnlyList<MultiRef>? Refs);

    internal sealed record MultiRef(string? Repo, string? Path, int? Line);
}
