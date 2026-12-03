using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #77 end to end: a PR whose diff starts with more than 24,000 characters of tests. Categorise records what it saw,
    /// and the verifier is shown the finding's own file and hunk, which the old first-24,000-characters cut left out.
    /// </summary>
    [Test]
    public async Task The_verifier_sees_the_findings_file_after_a_large_test_diff_and_categorise_records_what_it_saw()
    {
        const int number = 2310;
        var bigTests = "diff --git a/app/tests/BigTests.cs b/app/tests/BigTests.cs\nnew file mode 100644\n--- /dev/null\n+++ b/app/tests/BigTests.cs\n"
            + "@@ -0,0 +1,1 @@\n+// " + new string('x', 25_000) + "\n";
        IReadOnlyList<CodeHostChangedFile> files = [new("app/tests/BigTests.cs", CodeHostFileStatus.Added, 1, 0), .. Files];
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, files, bigTests + Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The release can run twice", "A second release throws."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForAsync(client, id, "AwaitingFixes");

        Node(run, 1, "categorise").GetProperty("summary").GetString()!.ShouldContain("\nSaw the 1 production file; 1 of 2 test files in full, 1 cut short");
        Node(run, 1, "verify").GetProperty("summary").GetString().ShouldBe("1 kept, 0 disproved; saw the whole diff (1 files) of the findings' files");
        var request = factory.Completions.Requests.Single(r => r.Instructions.Contains($"verify-{Guid.Parse(id):N}-1", StringComparison.Ordinal));
        var diff = request.Inputs.Single(i => i.Name == "diff").Body;
        diff.ShouldContain("+++ b/src/Lease.cs");
        diff.ShouldContain(LeaseAnchor);
        diff.ShouldNotContain("BigTests.cs", Case.Sensitive);
        var findings = request.Inputs.Single(i => i.Name == "findings").Body;
        findings.ShouldContain("hunk at the reviewed head:\n@@ -10,4 +10,6 @@");
        findings.ShouldContain(LeaseAnchor);
    }
}
