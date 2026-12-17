using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #317: the deck for one finding: its cache key holds the finding and its lines; code writes the claim, the evidence hunks (the
/// line's hunk and the changed hunks that call its method) and what verify checked; the model writes the summary, the flows and the
/// question; a finding verify never scored, or whose line is not in the diff, says so.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckFindingTests
{
    private const string Diff = """
        diff --git a/src/Lease.cs b/src/Lease.cs
        --- a/src/Lease.cs
        +++ b/src/Lease.cs
        @@ -10,3 +10,5 @@ public sealed class Lease
             public async Task<int> RenewAsync(int id)
             {
        +        var lease = await store.FindAsync(id);
        +        return lease.Expires;
             }
        diff --git a/src/Worker.cs b/src/Worker.cs
        --- a/src/Worker.cs
        +++ b/src/Worker.cs
        @@ -20,2 +20,3 @@ public sealed class Worker
             {
        +        var left = await leases.RenewAsync(job.Id);
             }
        """;

    private const string Answer = """
        {"summary":{"headline":"Renew reads a lease that may be gone","why":"An expired id makes the worker crash","whyLabel":"inferred",
          "points":[],"risk":{"level":"medium","reason":"every renewal"}},
         "flows":[{"title":"Renew now","nodes":[
            {"id":"w","label":"Worker renews","state":"same","symbol":"RenewAsync","hunks":["h2"],"path":"src/Worker.cs","line":21},
            {"id":"r","label":"Read the expiry","state":"same","symbol":"Expires","hunks":["h1"],"path":"src/Lease.cs","line":13}],
           "edges":[{"from":"w","to":"r","state":"same"}]},
          {"title":"With the fix","nodes":[
            {"id":"w","label":"Worker renews","state":"same","symbol":"RenewAsync","hunks":["h2"]},
            {"id":"g","label":"Null check","state":"added"}],
           "edges":[{"from":"w","to":"g","state":"added"}]}],
         "asks":[{"id":"q1","ask":"What should a renewal of an expired lease return?"}],
         "questions":[]}
        """;

    [Test]
    public async Task C317_a_finding_deck_explains_the_claim_its_path_the_evidence_and_what_verify_checked()
    {
        var finding = Finding(12, 13);
        var verify = new VerifyOutput(["c1"], [], true)
        {
            Assessments = new Dictionary<string, ReviewVerification> { ["c1"] = new(0.82, 0.6, "FindAsync returns null for an expired id.", "The worker crashes.") },
        };
        var facts = ReviewDeckFinding.FactsOf(finding, [Candidate("c0", "other-anchor"), Candidate("c1", "anchor-a")], verify);
        facts.Verification.ShouldBe(new ReviewVerification(0.82, 0.6, "FindAsync returns null for an expired id.", "The worker crashes."));

        var draft = Draft(finding, facts);
        draft.Request.Instructions.ShouldContain("of kind finding");
        draft.Request.Instructions.ShouldBe(ReviewDeckBuilder.BuiltInText(ReviewDeckKinds.Finding));
        draft.Seeds.ShouldHaveSingleItem().Body.ShouldBe(finding.Title, "only the finding seeds a question");
        var described = draft.Request.Inputs.Single(i => i.Name == "deck.finding").Body;
        described.ShouldContain("F3 [major] check null-guard");
        described.ShouldContain("at src/Lease.cs:12-13");
        described.ShouldContain("suggested fix:");
        described.ShouldContain("verify: facts 0.82 (FindAsync returns null for an expired id.), worth 0.60 (The worker crashes.)");

        var deck = await ReviewDeckBuilder.AssembleAsync(draft, Answer, NoFile, default);
        var slides = deck.Story.Slides;
        slides.Select(s => s.Kicker).ShouldBe(["The finding", "Call path", "Call path", "Evidence", "What verify checked", "Questions"]);
        deck.Story.Kind.ShouldBe(ReviewDeckKinds.Finding);

        var claim = slides[0].Columns[1].OfType<DeckCardBlock>().ToList();
        claim.Select(c => c.Title).ShouldBe(["F3 · major · null-guard", "What the review found", "Suggested fix"]);
        claim[0].Body.ShouldBe(new DeckText("Renew reads a lease that may be gone\nsrc/Lease.cs:12-13", "verified"));
        slides[0].Columns[0].ShouldHaveSingleItem().ShouldBeOfType<DeckSummaryBlock>().Headline.Text.ShouldBe("Renew reads a lease that may be gone");

        var evidence = slides[3].Columns.ShouldHaveSingleItem().OfType<DeckHunkBlock>().ToList();
        evidence.Select(h => (h.Hunk, h.Note!.Text)).ShouldBe([
            ("h1", "src/Lease.cs:12-13: the line the finding is on."),
            ("h2", "src/Worker.cs calls `RenewAsync`."),
        ]);

        var verified = slides[4].Columns.ShouldHaveSingleItem().OfType<DeckCardBlock>().ToList();
        verified.Select(c => c.Title).ShouldBe(["Facts 0.82", "Worth 0.60", "Check null-guard"]);
        verified[0].Body.ShouldBe(new DeckText("FindAsync returns null for an expired id.", "inferred"));
        verified[2].Body.ShouldBe(new DeckText("A gone lease reads as null.", "documented"));

        var question = slides[5].Columns.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBeOfType<DeckQuestionBlock>();
        question.Ask.ShouldBe("What should a renewal of an expired lease return?");
        question.Refs.ShouldHaveSingleItem().ShouldBe(new DeckRef("src/Lease.cs", 12, true));
    }

    [Test]
    public void C317_a_finding_verify_never_scored_and_a_line_outside_the_diff_say_so()
    {
        var finding = Finding(40, null);
        finding.Suggestion = null;
        var facts = ReviewDeckFinding.FactsOf(finding, [], null);
        facts.Verification.ShouldBeNull();
        var draft = Draft(finding, facts);

        var evidence = ReviewDeckFinding.EvidenceSlide(draft, facts).Columns.ShouldHaveSingleItem().ShouldHaveSingleItem().ShouldBeOfType<DeckCardBlock>();
        (evidence.Title, evidence.Body.Label).ShouldBe(("Where", "missing"));
        evidence.Body.Text.ShouldContain("src/Lease.cs:40 is not a changed line at this head");
        var verified = ReviewDeckFinding.VerifySlide(facts).Columns.ShouldHaveSingleItem().OfType<DeckCardBlock>().ToList();
        (verified[0].Title, verified[0].Body.Label).ShouldBe(("Not verified", "missing"));

        // Scores stored on the finding stand in when the verify output is gone; its reasons are then missing.
        finding.VerifierFacts = 0.7;
        var stored = ReviewDeckFinding.FactsOf(finding, [], null);
        stored.Verification.ShouldBe(new ReviewVerification(0.7, null, null, null));
        var cards = ReviewDeckFinding.VerifySlide(stored).Columns.ShouldHaveSingleItem().OfType<DeckCardBlock>().ToList();
        cards.Select(c => (c.Title, c.Body.Label)).ShouldBe([("Facts 0.70", "missing"), ("Worth none", "missing"), ("Check null-guard", "documented")]);
    }

    [Test]
    public void C317_the_cache_key_holds_the_finding_and_its_lines_and_a_request_names_it_by_key_or_id()
    {
        ReviewDeckFinding.KeyOf(Finding(12, 13)).ShouldBe("F3@src/Lease.cs:12-13");
        ReviewDeckFinding.KeyOf(Finding(12, 12)).ShouldBe("F3@src/Lease.cs:12");
        ReviewDeckFinding.KeyOf(Finding(null, null)).ShouldBe("F3@src/Lease.cs");
        ReviewDeckFinding.KeyOf(Finding(14, 15)).ShouldNotBe(ReviewDeckFinding.KeyOf(Finding(12, 13)), "moved lines miss the cache");

        var findings = new[] { Finding(12, 13), Finding(20, null) };
        findings[1].Key = "F4";
        ReviewDeckFinding.Find(findings, " f4 ").ShouldBeSameAs(findings[1]);
        ReviewDeckFinding.Find(findings, findings[0].Id.ToString()).ShouldBeSameAs(findings[0]);
        ReviewDeckFinding.Find(findings, "F9").ShouldBeNull();

        var kind = ReviewDeckKinds.Find("finding").ShouldNotBeNull();
        (kind.Scope, ReviewDeckKinds.IsPerPr("finding"), ReviewDeckKinds.IsFinding("finding")).ShouldBe(("finding", false, true));
        ReviewDeckKinds.PromptVersionOf("finding").ShouldStartWith("v1-finding-");
    }

    [Test]
    [Arguments("    public async Task<int> RenewAsync(int id)", "RenewAsync")]
    [Arguments("export async function renew(lease) {", "renew")]
    [Arguments("    def renew(self, lease):", "renew")]
    [Arguments("func (s *Store) Renew(id int) error {", "Renew")]
    public void C317_the_method_a_line_is_in_is_read_from_its_declaration(string declaration, string name)
    {
        var hunk = new DeckHunk("h1", "src/x", "@@ -1 +1,3 @@", 1, 1, 5, 3,
            [new("context", 5, 5, declaration), new("add", null, 6, "    var lease = Find(id);"), new("add", null, 7, "    return lease.Expires;")]);

        ReviewDeckReadFirst.EnclosingName(hunk, 7).ShouldBe(name);
        ReviewDeckReadFirst.EnclosingName(hunk with { Lines = hunk.Lines.Skip(1).ToList() }, 7).ShouldBeNull();
        ReviewDeckReadFirst.Calls($"    var left = await leases.{name}(job.Id);", name).ShouldBeTrue();
        ReviewDeckReadFirst.Calls($"    var left = {name}(job.Id);", name).ShouldBeTrue();
        ReviewDeckReadFirst.Calls($"    var left = Sub{name}(job.Id);", name).ShouldBeFalse();
        ReviewDeckReadFirst.Calls("    public async Task<int> RenewAsync(int id)", "RenewAsync").ShouldBeFalse("a declaration is not a call");
    }

    [Test]
    public void C317_an_inline_comment_links_the_findings_deck()
    {
        var run = Guid.Parse("0e7c3a9e-1d2b-4c5d-8e9f-a0b1c2d3e4f5");
        ReviewRunUrl.FindingDeckLink("https://antiphon.test/base/", run, "F3")
            .ShouldBe($"[Explain it in a deck](<https://antiphon.test/base/reviews/{run:D}/decks/current?kind=finding&finding=F3>)");
        ReviewRunUrl.FindingDeckLink("http://localhost:17202", run, "F3").ShouldBeNull("a loopback base posts no link");
        ReviewRunUrl.FindingDeckLink(null, run, "F3").ShouldBeNull();
    }

    private static ReviewDeckDraft Draft(ReviewFinding finding, ReviewDeckFindingFacts facts)
    {
        var inputs = new ReviewDeckInputs("github", "acme/widgets", 7, "Renew leases", "base", "head", "dana", null, null, Diff,
            [new("src/Lease.cs", CodeHostFileStatus.Modified, 2, 0), new("src/Worker.cs", CodeHostFileStatus.Modified, 1, 0)], null, null,
            [ReviewDeckFinding.CandidateOf(finding)], null, null, finding.FilePath);
        var draft = ReviewDeckBuilder.Prepare(inputs, ReviewFileClassifier.Default, ReviewDeckKinds.Finding);
        return draft with
        {
            Finding = facts,
            Request = draft.Request with
            {
                Inputs = [.. draft.Request.Inputs, new CompletionInput("deck.finding", ReviewDeckFinding.Describe(facts, finding.Hunk))],
            },
        };
    }

    private static ReviewFinding Finding(int? start, int? end) => new()
    {
        Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Key = "F3", CheckId = "null-guard", CheckWhy = "A gone lease reads as null.",
        Severity = ReviewSeverity.Major, Confidence = 0.9, FilePath = "src/Lease.cs", LineStart = start, LineEnd = end, Anchor = "anchor-a",
        Title = "Renew reads a lease that may be gone", Body = "FindAsync can return null; Expires then throws.",
        Suggestion = "if (lease is null) return 0;", Hunk = "+        return lease.Expires;",
    };

    private static FindingCandidate Candidate(string cid, string anchor) =>
        new(cid, "fixture", "null-guard", ReviewSeverity.Major, 0.9, "src/Lease.cs", 13, null, true, anchor, "t", "b", null, [], null);

    private static Task<string?> NoFile(string path, CancellationToken ct) => Task.FromResult<string?>(null);
}
