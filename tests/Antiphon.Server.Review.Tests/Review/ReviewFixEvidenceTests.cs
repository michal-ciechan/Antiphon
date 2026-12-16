using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #326: what the fix check shows a finding. Code the author moved into a new file follows the flagged line, a missing-tests
/// finding sees its test hunks before production hunks, the head excerpt and the PR description are in the state, and the hunks the
/// budget left out are listed. Built from author commits directly: no host and no model.
/// </summary>
[Category("Unit")]
public class ReviewFixEvidenceTests
{
    private const string Sha = "3333333333333333333333333333333333333333";

    [Test]
    public void C326_code_moved_into_a_new_file_is_evidence_and_the_state_says_where_the_line_went()
    {
        var finding = Finding("F32", "src/Importer.cs", "failed += batch.Count;", 41, "The failure path loses the row counts");
        finding.Hunk = "@@ -38,6 +38,6 @@ public int ImportBatch(Batch batch)\n     try\n     {\n+        failed += batch.Count;\n     }";
        var commit = Commit(
            ("src/Importer.cs", Removed(38, "    try", "    {", "        failed += batch.Count;", "    }")),
            ("src/Importer.Batch.cs", Added(1, "public partial class Importer", "{", "    public int ImportBatch(Batch batch)", "    {",
                "        failed += batch.Count;", "    }", "}")),
            ("src/Importer.Rows.cs", Added(1, "public partial class Importer", "{", "    public int ImportBatch(Batch batch) => 0;", "}")),
            ("src/Unrelated.cs", Added(1, "var x = 1;")));

        var evidence = ReviewFixVerifier.Evidence(finding, [commit], new FixAnchorLocation("gone", null), 6000);

        evidence.MovedTo.ShouldBe("src/Importer.Batch.cs:5", "the exact flagged line, in the file that adds it");
        evidence.Hunks.Where(h => h.Tag == "moved").Select(h => h.Path).ShouldBe(["src/Importer.Batch.cs", "src/Importer.Rows.cs"],
            "the flagged line, then the member it was in (ImportBatch)");
        evidence.Hunks.ShouldNotContain(h => h.Path == "src/Unrelated.cs");
        var state = ReviewFixVerifier.State([(finding, evidence, [])], Sha, Change());
        state.ShouldContain("Flagged line now: not found in the file; the author's change adds it at src/Importer.Batch.cs:5 (see the moved hunks)");
        state.ShouldContain("src/Importer.Batch.cs (moved):");

        // A line still in the file is not searched for elsewhere.
        ReviewFixVerifier.Evidence(finding, [commit], new FixAnchorLocation("moved", 12), 6000).Hunks.ShouldNotContain(h => h.Tag == "moved");
        ReviewFixVerifier.EnclosingMember(finding).ShouldBe("ImportBatch");
    }

    [Test]
    public void C326_a_missing_tests_finding_gets_its_test_hunks_before_the_production_hunks()
    {
        var production = Added(10, Enumerable.Range(0, 9).Select(i => $"        retry.Attempt({i}); // keep the backoff for attempt {i}").Prepend("        retry.Run();").ToArray());
        var tests = Added(30, "    [Test] public void Retries_after_a_timeout() => Retry.Run().ShouldBe(2);",
            "    [Test] public void Gives_up_after_the_last_attempt() => Retry.Run().ShouldBe(0);");
        var commit = Commit(("src/Retry.cs", production), ("tests/RetryTests.cs", tests));
        var gap = Finding("F31", "src/Retry.cs", "retry.Run();", 10, "Missing tests for the timeout and give-up paths");
        var bug = Finding("F30", "src/Retry.cs", "retry.Run();", 10, "The backoff is reset on every attempt");
        // Room for the production hunk (under the 1500-character hunk cap), or for the test hunk, never both.
        var budget = production.TrimEnd('\n').Length + 20;
        budget.ShouldBeInRange(500, 1500);

        var forBug = ReviewFixVerifier.Evidence(bug, [commit], new FixAnchorLocation("same-line", 10), budget);
        var forGap = ReviewFixVerifier.Evidence(gap, [commit], new FixAnchorLocation("same-line", 10), budget);

        ReviewFixVerifier.IsTestGap(gap).ShouldBeTrue();
        ReviewFixVerifier.IsTestGap(bug).ShouldBeFalse();
        forBug.Hunks.Select(h => h.Path).ShouldBe(["src/Retry.cs"]);
        forBug.Dropped.ShouldNotBeNull().ShouldHaveSingleItem().ShouldStartWith("tests/RetryTests.cs (related, ");
        forGap.Hunks.Select(h => h.Path).ShouldBe(["tests/RetryTests.cs"]);
        forGap.Dropped.ShouldNotBeNull().ShouldHaveSingleItem().ShouldStartWith("src/Retry.cs (anchor, ");
        forGap.Budget.ShouldBe(budget);
        ReviewFixVerifier.State([(gap, forGap, [])], Sha, Change()).ShouldContain("(more of the change was left out: 1 hunk)");
    }

    [Test]
    public void C326_the_state_carries_the_head_excerpt_and_for_a_description_finding_the_description()
    {
        var head = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"line {i}"));
        var commit = Commit(("src/A.cs", Added(20, "line 20")));
        var code = Finding("F1", "src/A.cs", "line 20", 20, "A null row is dereferenced");
        var described = Finding("F6", "src/A.cs", "line 20", 20, "The PR description promises a project that is not in the change");

        var evidence = ReviewFixVerifier.Evidence(code, [commit], new FixAnchorLocation("same-line", 20), 6000, head, "Adds the Importer project.");
        var aboutDescription = ReviewFixVerifier.Evidence(described, [commit], new FixAnchorLocation("same-line", 20), 6000, head, "Adds the Importer project.");

        evidence.HeadExcerpt.ShouldBe(string.Join("\n", Enumerable.Range(14, 13).Select(i => $"{i} {(i == 20 ? '>' : '|')} line {i}")));
        evidence.Description.ShouldBeNull("the finding is not about the description");
        aboutDescription.Description.ShouldBe("Adds the Importer project.");
        var state = ReviewFixVerifier.State([(described, aboutDescription, [])], Sha, Change()).ReplaceLineEndings("\n");
        state.ShouldContain("At the head:\n```\n14 | line 14");
        state.ShouldContain("PR description now:\n```\nAdds the Importer project.\n```");
        ReviewFixVerifier.HeadExcerpt(head, 99).ShouldBeNull();
        ReviewFixVerifier.HeadExcerpt(null, 3).ShouldBeNull();
        ReviewFixVerifier.IsAboutDescription(Finding("F7", "", "", 0, "Release notes are missing")).ShouldBeTrue("a finding with no file");
    }

    [Test]
    public void C326_evidence_budgets_are_settable_per_repo_and_validated()
    {
        var defaults = new ReviewFixVerifySettings();
        (defaults.EvidenceChars, defaults.EscalationEvidenceChars).ShouldBe((6000, 12000));
        var instance = new ReviewPolicySettings { Repos = { ["acme/widgets"] = new() { FixVerify = new() { EvidenceChars = 9000, EscalationEvidenceChars = 20000 } } } };
        var repo = instance.ForRepo("acme/widgets").Policy.FixVerify;
        (repo.EvidenceChars, repo.EscalationEvidenceChars).ShouldBe((9000, 20000));
        instance.ForRepo("acme/other").Policy.FixVerify.EvidenceChars.ShouldBe(6000);
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
        {
            FixVerify = new() { EscalationEvidenceChars = 0 },
            Repos = { ["acme/*"] = new() { FixVerify = new() { EvidenceChars = -1 } } },
        }).ShouldBe(["Review:Policy:FixVerify:EscalationEvidenceChars must be positive.", "Review:Policy:Repos:acme/*:FixVerify:EvidenceChars must be positive."]);
    }

    private static AuthorChange Change() => new("interdiff", "1111111", Sha, [], null, new Dictionary<string, IReadOnlyList<string>>());

    private static AuthorCommitChange Commit(params (string Path, string Section)[] sections) =>
        new(Sha, "Split the importer into partial files", false, sections.ToDictionary(s => s.Path, s => s.Section, StringComparer.Ordinal));

    private static string Added(int start, params string[] lines) =>
        $"@@ -{start},0 +{start},{lines.Length} @@\n" + string.Join("\n", lines.Select(l => "+" + l)) + "\n";

    private static string Removed(int start, params string[] lines) =>
        $"@@ -{start},{lines.Length} +{start},0 @@\n" + string.Join("\n", lines.Select(l => "-" + l)) + "\n";

    private static ReviewFinding Finding(string key, string file, string anchor, int line, string title) => new()
    {
        Id = Guid.NewGuid(), Key = key, CheckId = "SEED-0001", Severity = ReviewSeverity.Minor, Confidence = 0.8, FilePath = file, Anchor = anchor,
        LineStart = line, Title = title, Body = "Body.", Status = ReviewFindingStatus.Open, RoundRaised = 1,
    };
}
