using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #217: the PR explainer deck's code-written half and the engine's checks of the model's half: hunks with old and new line
/// numbers and the code host's sha256 anchor, test-plan rows (in-pr, documented, missing), the focus file, the published schema, the
/// identifier and file:line checks against the diff, the single-file download and the deck routes' read scope (403).
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckTests
{
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private const string Diff = """
        diff --git a/src/Retry.cs b/src/Retry.cs
        --- a/src/Retry.cs
        +++ b/src/Retry.cs
        @@ -10,4 +10,5 @@ public sealed class RetryController
             public IActionResult Retry(string id)
             {
        -        return _retries.Run(id);
        +        var limit = overrides?.MaxAttempts ?? 3;
        +        return _retries.Run(id, limit);
             }
        @@ -40,2 +41,3 @@ public sealed class RetryController
             // tail
        +    private const int Floor = 1;
             // end
        diff --git a/tests/RetryTests.cs b/tests/RetryTests.cs
        new file mode 100644
        --- /dev/null
        +++ b/tests/RetryTests.cs
        @@ -0,0 +1,5 @@
        +public class RetryTests
        +{
        +    [Test]
        +    [Arguments(2)]
        +    public void Retry_uses_the_override(int attempts) { }
        """;

    private static readonly IReadOnlyList<CodeHostChangedFile> Files =
    [
        new("src/Retry.cs", CodeHostFileStatus.Modified, 3, 1),
        new("tests/RetryTests.cs", CodeHostFileStatus.Added, 5, 0),
    ];

    [Test]
    public void Hunks_carry_old_and_new_line_numbers_and_the_code_host_anchor()
    {
        var hunks = ReviewDeckHunksBuilder.Build(Diff.Replace("\r\n", "\n"), Files, ReviewFileClassifier.Default, Head);

        hunks.Hunks.Select(h => (h.Id, h.Path, h.OldStart, h.OldLines, h.NewStart, h.NewLines))
            .ShouldBe([("h1", "src/Retry.cs", 10, 4, 10, 5), ("h2", "src/Retry.cs", 40, 2, 41, 3), ("h3", "tests/RetryTests.cs", 0, 0, 1, 5)]);
        var first = hunks.Hunks[0].Lines;
        first.Select(l => (l.Kind, l.Old, l.New)).ShouldBe(
        [
            ("ctx", (int?)10, (int?)10), ("ctx", 11, 11), ("del", 12, null), ("add", null, 12), ("add", null, 13), ("ctx", 13, 14),
        ]);
        first[3].Text.ShouldBe("        var limit = overrides?.MaxAttempts ?? 3;");
        hunks.Hunks[1].Lines.Single(l => l.Kind == "add").New.ShouldBe(42);

        var retry = hunks.Files.Single(f => f.Path == "src/Retry.cs");
        (retry.Additions, retry.Deletions, retry.Kind).ShouldBe((3, 1, "production"));
        retry.Anchor.ShouldBe("diff-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("src/Retry.cs"))).ToLowerInvariant());
        hunks.Files.Single(f => f.Path == "tests/RetryTests.cs").Kind.ShouldBe("test");
        ReviewDeckHunksBuilder.InDiff(hunks, "src/Retry.cs", 13).ShouldBeTrue();
        ReviewDeckHunksBuilder.InDiff(hunks, "src/Retry.cs", 30).ShouldBeFalse();
    }

    [Test]
    public void Test_rows_found_in_the_diff_are_in_pr_a_body_only_claim_is_documented_and_no_evidence_is_missing()
    {
        var hunks = ReviewDeckHunksBuilder.Build(Diff, Files, ReviewFileClassifier.Default, Head);
        var rows = ReviewDeckTestPlan.Build(hunks, "Adds overrides.\n\n- [x] Tested manually against staging.");

        // GitHub #318: the parameterised method is one row that counts its cases.
        rows.Where(r => r.Layer == "unit").Select(r => (r.Status, r.Name, r.Detail)).ShouldBe([("in-pr", "Retry_uses_the_override", "test method, 1 case")]);
        rows.Single(r => r.Name == "Retry_uses_the_override").Ref.ShouldBe(new DeckRef("tests/RetryTests.cs", 5, true));
        rows.Single(r => r.Layer == "manual").Status.ShouldBe("documented");
        rows.Single(r => r.Layer == "manual").Name.ShouldBe("Tested manually against staging.");
        rows.Single(r => r.Layer == "integration").Status.ShouldBe("missing");
        rows.Single(r => r.Layer == "post-release").Status.ShouldBe("missing");
    }

    [Test]
    public void Focus_comes_from_the_request_anchor_else_the_file_with_the_highest_risk_score()
    {
        var anchor = ReviewDeckHunksBuilder.Anchor("tests/RetryTests.cs");
        var hunks = ReviewDeckHunksBuilder.Build(Diff, Files, ReviewFileClassifier.Default, Head);
        ReviewDeckBuilder.Focus(Inputs() with { Focus = $"#{anchor}R3" }, hunks).Path.ShouldBe("tests/RetryTests.cs");
        ReviewDeckBuilder.Focus(Inputs() with { Focus = "tests/RetryTests.cs" }, hunks).Path.ShouldBe("tests/RetryTests.cs");
        ReviewDeckBuilder.Focus(Inputs(), hunks).Path.ShouldBe("src/Retry.cs", "categorise's blast radius counts on production files");
    }

    [Test]
    public void The_schema_admits_a_well_formed_answer_and_refuses_others()
    {
        ReviewDeckBuilder.RejectAnswer(Answer()).ShouldBeNull();
        ReviewDeckBuilder.RejectAnswer("no json here").ShouldNotBeNull();
        ReviewDeckBuilder.RejectAnswer("""{"summary":{"headline":"x","why":"y","risk":{"level":"severe","reason":"r"}},"flows":[],"questions":[],"rollout":[]}""")
            .ShouldNotBeNull();
        ReviewDeckBuilder.RejectAnswer("""{"summary":{"headline":"x","why":"y","risk":{"level":"low","reason":"r"}}}""").ShouldNotBeNull();
        using var schema = JsonDocument.Parse(ReviewDeckSchema.Json);
        schema.RootElement.GetProperty("$defs").GetProperty("answer").GetProperty("required").GetArrayLength().ShouldBe(4);
    }

    [Test]
    public async Task The_engine_checks_identifiers_and_file_line_references_against_the_diff_and_the_file_at_head()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(), ReviewFileClassifier.Default);
        draft.Seeds.Select(s => (s.Id, s.Level, s.Source)).ShouldBe([("q1", "major", "finding"), ("q2", "check", "check")],
            "the verified finding first, then the high-risk selected check no finding answers");
        draft.Request.Instructions.ShouldContain(ReviewDeckBuilder.RequestMarker);

        var reads = new List<string>();
        var result = await ReviewDeckBuilder.AssembleAsync(draft, Answer(), (path, _) =>
        {
            reads.Add(path);
            return Task.FromResult<string?>(string.Join("\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));
        }, CancellationToken.None);

        var flow = result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckFlowBlock>().ShouldHaveSingleItem();
        var run = flow.Nodes.Single(n => n.Id == "run");
        (run.State, run.Symbol, run.Provenance).ShouldBe(("changed", "_retries.Run", "verified"));
        run.Hunks.ShouldBe(["h1"], "the unknown hunk h9 is dropped");
        run.Ref.ShouldBe(new DeckRef("src/Retry.cs", 13, true));
        var ghost = flow.Nodes.Single(n => n.Id == "ghost");
        (ghost.Symbol, ghost.Provenance, ghost.Ref).ShouldBe(((string?)null, "inferred", (DeckRef?)null));
        flow.Edges.Select(e => (e.From, e.To)).ShouldBe([("api", "run")], "an edge to an unknown node is dropped");

        var questions = result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckQuestionBlock>().ToList();
        questions[0].Ask.ShouldBe("Why three attempts by default?");
        questions[0].Refs.ShouldBe([new DeckRef("src/Retry.cs", 12, true)]);
        questions[1].Body.Label.ShouldBe(ReviewDeckSchema.CheckLabel, "GitHub #316: a check no finding answers is a question, not a defect");
        var own = questions.Single(q => q.Source == "model");
        own.Refs.ShouldBe([new DeckRef("src/Retry.cs", 3, false)], "outside the diff but inside the file at head; past the end and unchanged paths are dropped");
        reads.ShouldBe(["src/Retry.cs"], "the file at head is read once, only for a line outside the diff");

        var summary = result.Story.Slides[0].Columns[0].OfType<DeckSummaryBlock>().Single();
        summary.Points.Single().Label.ShouldBe("inferred", "a verified claim without a checked reference is downgraded");
        summary.Risk.Level.ShouldBe("medium");
        summary.Totals.ShouldBe(new DeckTotals(2, 3, 1, 5, 0));
        result.Story.Pr.FocusFile.ShouldBe("src/Retry.cs");
        result.Problems.ShouldContain(p => p.Contains("h9"));
        result.Problems.ShouldContain(p => p.Contains("src/Other.cs"));
        result.Problems.ShouldContain(p => p.Contains("src/Retry.cs:500"));
        result.Story.Slides.Select(s => s.Kicker).ShouldBe(["The change", "Call path", "Read first", "Questions", "Rollout", "Test plan"]);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Story, ReviewWalk.Json));
        ReviewDeckSchema.Validate(json.RootElement).ShouldBeEmpty();
        ReviewDeckSchema.Validate(JsonDocument.Parse("""{"version":1,"pr":{},"slides":[{"kicker":"k","title":"t","layout":"wide","columns":[[{"type":"x"}]]}]}""").RootElement)
            .ShouldNotBeEmpty();
    }

    [Test]
    public void The_download_is_one_self_contained_html_file()
    {
        var deck = new ReviewDeck
        {
            Title = "acme/widgets#7 </title><script>alert(1)</script>",
            StoryJson = """{"version":1,"pr":{"title":"</script><script>alert(1)</script>"},"slides":[]}""",
            HunksJson = """{"version":1,"files":[],"hunks":[]}""",
        };
        var html = ReviewDeckHtml.Render(deck);

        html.ShouldStartWith("<!doctype html>");
        html.ShouldNotContain("<script src", Case.Insensitive);
        html.ShouldNotContain("<link", Case.Insensitive);
        html.ShouldNotContain("</script><script>alert");
        html.ShouldContain("id=\"story\"");
        html.ShouldContain("id=\"hunks\"");
        html.ShouldContain("'ArrowRight'");
        html.ShouldContain("k==='b'||k==='B'");
        html.ShouldContain("k==='Escape'");
    }

    /// <summary>
    /// CARD-2606: the offline flow placed every row 80 px below the last, so a long, wrapped label ran into the node below it. Like the
    /// live deck (CARD-2562 flowLayout.ts), a row now starts below the measured height of the one above, with 80 px as the floor for short
    /// rows, and the placement runs once the slide is in the page, where heights are known. No JS engine here: this reads the page source.
    /// </summary>
    [Test]
    public void C2606_OfflineFlowRowsAreSpacedByMeasuredHeight()
    {
        var html = ReviewDeckHtml.Render(new ReviewDeck
        {
            Title = "d",
            StoryJson = """{"version":1,"pr":{"title":"t"},"slides":[]}""",
            HunksJson = """{"version":1,"files":[],"hunks":[]}""",
        });

        html.ShouldNotContain("(rows[d]-1)*80", Case.Sensitive, "no fixed row pitch: a wrapped label must push the next row down");
        html.ShouldContain("next[c]=y+Math.max(80,n._el.offsetHeight+16)", Case.Sensitive,
            "a short row keeps the compact 80 px pitch; a taller one gets its measured height plus a 16 px gap");
        html.ShouldContain("m.appendChild(cols);laid.forEach(function(f){f()})", Case.Sensitive,
            "the rows are placed after the slide is attached, when offsetHeight is real");
        html.ShouldContain("overflow-wrap:anywhere", Case.Sensitive, "an unbroken label wraps inside the node instead of spilling out");
    }

    [Test]
    public async Task A_viewer_who_cannot_read_the_run_gets_403_and_an_unknown_run_404()
    {
        var store = new InMemoryReviewStore();
        var subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = "key|2", Title = "t", AuthorLogin = "a" };
        var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed };
        store.Runs.Add(run);
        var decks = new MemoryDecks();
        var deck = new ReviewDeck { Id = Guid.NewGuid(), RunId = run.Id, Repo = "octo/repo", PrNumber = 7, HeadSha = Head, Title = "d",
            StoryJson = "{}", HunksJson = "{}" };
        await decks.AddAsync(deck, CancellationToken.None);
        var reads = new ReviewReadScope(store, Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } }),
            new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

        var outsider = Service(store, decks, reads, new ReviewViewer("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { "key|1" }));
        (await Should.ThrowAsync<ForbiddenException>(() => outsider.GetAsync(run.Id, deck.Id, CancellationToken.None))).StatusCode.ShouldBe(403);
        await Should.ThrowAsync<ForbiddenException>(() => outsider.DownloadAsync(run.Id, deck.Id, CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => outsider.GetAsync(Guid.NewGuid(), deck.Id, CancellationToken.None));

        var member = Service(store, decks, reads, new ReviewViewer("member", null, [], new HashSet<string>(StringComparer.Ordinal) { "key|2" }));
        (await member.DownloadAsync(run.Id, deck.Id, CancellationToken.None)).FileName.ShouldBe($"octo-repo-pr7-{Head[..7]}-deck.html");
        await Should.ThrowAsync<NotFoundException>(() => member.GetAsync(run.Id, Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task C2566_PickerUsesStampedOutline()
    {
        const string yaml = """
            policy:
              deck:
                outlines:
                  reviewer:
                    - { slide: story, words: 120 }
                    - { slide: images }
                    - { slide: read-first, words: 120 }
                    - { slide: flows }
                    - { slide: rollout, words: 120 }
            """;
        var bundle = new ReviewBundle(ReviewLayerKinds.Org, "default", ReviewHost.GitHub, "acme/policy", "", Head, true, null,
            new Dictionary<string, string> { ["policy.yaml"] = yaml }, []);
        var notes = new List<string>();
        var layers = ReviewPolicyResolver.BundleLayers(bundle, ReviewPolicyLayering.OrgLayer, [], notes);
        notes.ShouldBeEmpty();
        var policy = Options.Create(new ReviewPolicySettings());
        var subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets",
            ProviderRepositoryKey = "key|2", PrNumber = 7, Title = "Retry overrides", AuthorLogin = "dana" };
        var resolved = ReviewPolicyLayering.Resolve(policy.Value, subject.Repo, layers);
        resolved.Warnings.ShouldBeEmpty();
        resolved.Layers.ShouldContain(l => l.Layer == "org" && l.Applied);
        var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject,
            EffectivePolicy = ReviewPolicyLayering.StampOf(resolved) };
        var deck = ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy)!.ForRepo(subject.Repo).Policy.Deck!;
        deck.Outlines!["reviewer"].Select(s => s.Slide).ShouldBe(["story", "images", "read-first", "flows", "rollout"]);

        var store = new InMemoryReviewStore();
        store.Runs.Add(run);
        var settings = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } });
        using var services = new ServiceCollection().AddSingleton(settings).AddSingleton(policy).BuildServiceProvider();
        var workflows = new ReviewWorkflowService(Options.Create(new ReviewDecisionSettings()), Options.Create(new ReviewCompletionSettings()),
            policy, settings, NullLogger<ReviewWorkflowService>.Instance);
        var reads = new ReviewReadScope(store, settings, new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));
        var member = new ReviewViewer("member", null, [], new HashSet<string>(StringComparer.Ordinal) { "key|2" });
        var service = new ReviewDeckService(store, new MemoryDecks(), reads, member, services, null!, null!, workflows,
            TimeProvider.System, policy, new NoPreferences());
        var list = await service.ListAsync(run.Id, CancellationToken.None);
        list.Decks.ShouldBeEmpty();
        var reviewer = list.Kinds!.Single(k => k.Kind == "reviewer");
        var release = list.Kinds!.Single(k => k.Kind == "release");
        Console.WriteLine($"bounded={reviewer.PromptVersion} default={ReviewDeckBuilder.PromptVersion} release={release.PromptVersion}");
        reviewer.PromptVersion.ShouldBe(ReviewDeckPrompts.Resolve("reviewer", diffChars: deck.DiffChars, deck: deck).Version);
        reviewer.PromptVersion.ShouldNotBe(ReviewDeckBuilder.PromptVersion);
        list.PromptVersion.ShouldBe(reviewer.PromptVersion);
        release.PromptVersion.ShouldBe(ReviewDeckKinds.PromptVersionOf("release"));
        release.Outline.ShouldBe(["The change", "Rollout", "Configuration", "Rollback", "Watch after release", "Post-release tests"]);
        reviewer.Outline.ShouldBe(["Before and after", "Screenshots", "Read first", "Call path", "Rollout"]);
    }

    private static ReviewDeckService Service(InMemoryReviewStore store, IReviewDeckStore decks, ReviewReadScope reads, ReviewViewer viewer) =>
        new(store, decks, reads, viewer, null!, null!, null!, null!, TimeProvider.System, Options.Create(new ReviewPolicySettings()), new NoPreferences());

    private static ReviewDeckInputs Inputs() => new("GitHub", "acme/widgets", 7, "Retry overrides", new string('a', 40), Head, "dana",
        "https://github.example/acme/widgets/pull/7", "Adds optional overrides. Tested manually against staging.", Diff, Files,
        new CategorisationOutcome("feature", 3, 2, 1, 2, 1, 2, ["api"]),
        new SelectOutput("seed", [],
        [
            new("SEED-0001", "Retries stay bounded", "correctness", ReviewSeverity.Major, 0.9, true, "applies"),
            new("SEED-0002", "Public API is versioned", "api", ReviewSeverity.Blocker, 0.8, true, "applies"),
            new("SEED-0003", "Typos", "docs", ReviewSeverity.Nit, 0.9, true, "applies"),
        ]),
        [new FindingCandidate("c1", "g", "SEED-0001", ReviewSeverity.Major, 0.9, "src/Retry.cs", 12, null, true, "var limit", "Unbounded default",
            "body", null, [], null)],
        "S", null, null);

    private static string Answer() => """
        Here is the deck.
        {"summary":{"headline":"Retry takes optional overrides","why":"Callers need a per-request limit","whyLabel":"documented",
          "points":[{"text":"Defaults stay at three","label":"verified"}],"risk":{"level":"low","reason":"small"}},
         "flows":[{"title":"Retry request","nodes":[
            {"id":"api","label":"POST /retry","state":"same"},
            {"id":"run","label":"RetryService.Run","state":"changed","symbol":"_retries.Run","hunks":["h1","h9"],"path":"src/Retry.cs","line":13},
            {"id":"ghost","label":"Ghost","state":"added","symbol":"NotInTheDiff","path":"src/Other.cs","line":2}],
           "edges":[{"from":"api","to":"run","state":"same"},{"from":"run","to":"nowhere"}]}],
         "asks":[{"id":"q1","ask":"Why three attempts by default?"}],
         "questions":[{"level":"minor","body":"Is the floor used?","ask":"Where is Floor read?","label":"verified",
            "refs":[{"path":"src/Retry.cs","line":3},{"path":"src/Retry.cs","line":500},{"path":"src/Other.cs","line":1}]}],
         "rollout":[{"text":"Ship behind no flag; defaults unchanged","label":"inferred"}],
         "contracts":[]}
        """;

    private sealed class MemoryDecks : IReviewDeckStore
    {
        private readonly List<ReviewDeck> _decks = [];

        public Task AddAsync(ReviewDeck deck, CancellationToken ct)
        {
            _decks.Add(deck);
            return Task.CompletedTask;
        }

        public Task<ReviewDeck?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(_decks.FirstOrDefault(d => d.Id == id));

        public Task<IReadOnlyList<ReviewDeckHeader>> ListAsync(Guid runId, string repo, int? prNumber, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewDeckHeader>>(_decks.Select(d => new ReviewDeckHeader(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha,
                d.Iteration, d.Kind, d.Title, d.FocusFile, d.Source, d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt)).ToList());

        public Task<IReadOnlyList<ReviewDeckHeader>> FindCachedAsync(Guid runId, string repo, int? prNumber, string headSha, string kind,
            string promptVersion, CancellationToken ct, string? finding = null) => Task.FromResult<IReadOnlyList<ReviewDeckHeader>>([]);

        public Task<IReadOnlyList<ReviewDeckHeader>> FindPreviousAsync(Guid runId, string repo, int? prNumber, string headSha, string kind,
            CancellationToken ct) => Task.FromResult<IReadOnlyList<ReviewDeckHeader>>([]);

        public Task UpdateSlidesAsync(Guid id, string storyJson, string slideVersionsJson, decimal regenerationCostUsd, CancellationToken ct) =>
            Task.CompletedTask;

        public Task UpdateOpenedSlideAsync(Guid id, string storyJson, decimal costUsd, long inputTokens, long outputTokens, string? model,
            CancellationToken ct) => Task.CompletedTask;

        public Task<decimal?> RecentCostAsync(string repo, CancellationToken ct) => Task.FromResult<decimal?>(null);

        public Task AddMembersAsync(IReadOnlyList<ReviewDeckMember> members, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<ReviewDeckMember>> ListMembersAsync(IReadOnlyCollection<Guid> deckIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewDeckMember>>([]);

        public Task<IReadOnlyList<ReviewDeckPrRun>> FindPrRunsAsync(IReadOnlyCollection<(string Repo, int PrNumber)> prs, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewDeckPrRun>>([]);

        public Task<IReadOnlyList<ReviewDeckPrRun>> FindRunsMentioningAsync(string text, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewDeckPrRun>>([]);
    }

    private sealed class NoPreferences : IReviewUserPreferenceStore
    {
        public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) => Task.FromResult<ReviewUserPreference?>(null);

        public Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct) =>
            Task.FromResult(new ReviewUserPreference { Login = login, DeckGeneration = deckGeneration, UpdatedAt = now });

        public Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct) =>
            Task.FromResult(new ReviewUserPreference { Login = login, SummaryLayout = summaryLayout, UpdatedAt = now });

        public Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct) =>
            Task.FromResult(new ReviewUserPreference { Login = login, QueueFilters = queueFilters, UpdatedAt = now });

        public Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct) =>
            Task.FromResult(new ReviewUserPreference { Login = login, QueueSections = queueSections, UpdatedAt = now });

        public Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct) =>
            Task.FromResult(new ReviewUserPreference { Login = login, PeopleDisplay = peopleDisplay, UpdatedAt = now });
    }
}
