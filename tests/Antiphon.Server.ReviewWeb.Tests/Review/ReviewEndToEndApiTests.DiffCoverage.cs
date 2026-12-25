using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static string AddedFile(string path, char body, int chars) =>
        $"diff --git a/{path} b/{path}\nnew file mode 100644\n--- /dev/null\n+++ b/{path}\n@@ -0,0 +1 @@\n+{new string(body, chars)}\n";

    private ScriptedPr OpenShardedPr(int number)
    {
        // Three production files and a large test, none of which fits a shared diff budget of 500 tokens (2,000 characters).
        IReadOnlyList<CodeHostChangedFile> files =
        [
            .. Files,
            new("src/Shard/Alpha.cs", CodeHostFileStatus.Added, 1, 0),
            new("src/Shard/Beta.cs", CodeHostFileStatus.Added, 1, 0),
            new("src/Shard/Gamma.cs", CodeHostFileStatus.Added, 1, 0),
            new("tests/Shard.Tests/AlphaTests.cs", CodeHostFileStatus.Added, 1, 0),
        ];
        var diff = Diff + "\n" + AddedFile("src/Shard/Alpha.cs", 'a', 6_000) + AddedFile("src/Shard/Beta.cs", 'b', 6_000)
            + AddedFile("src/Shard/Gamma.cs", 'g', 6_000) + AddedFile("tests/Shard.Tests/AlphaTests.cs", 't', 20_000);
        var pr = factory.Host.Open(number, "Shard the lease work", "dana", BaseSha, HeadSha, files, diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "minor", 0.9, "src/Lease.cs", "_released = true;", AdviceTitle, "Set it before the release."));
        return pr;
    }

    private static async Task<string> StartWithPolicyAsync(HttpClient client, int number, object overrides)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, policyOverrides = overrides });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    /// <summary>
    /// GitHub #295 end to end: with a run's shared diff budget too small for any file, the files cut to hunk headers are shared out among
    /// the groups, so each production file is whole in some pack; the test too large for any group's share stays as headers. The run
    /// reports the coverage on its collate node, in the API and in the summary comment, and no production file goes unseen.
    /// </summary>
    [Test]
    public async Task GH295_a_diff_over_the_shared_budget_is_shared_out_among_the_groups_and_the_run_reports_its_coverage()
    {
        const int number = 2950;
        var pr = OpenShardedPr(number);
        using var client = factory.CreateClient();

        // The minor finding is advice, so the run reaches its gate.
        var id = await StartWithPolicyAsync(client, number,
            new { packDiffTokenBudget = 500, packShardTokenBudget = 1_000, approval = new { blockAtLeast = "major" } });
        var run = await WaitForAsync(client, id, "AtGate");

        Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("Diff shards: ");
        var packs = await PackContentsAsync(id);
        foreach (var body in new[] { 'a', 'b', 'g' })
            packs.ShouldContain(p => p.Contains(new string(body, 6_000)), $"the production file of '{body}' is whole in some pack");
        packs.ShouldAllBe(p => !p.Contains(new string('t', 20_000)), "no group has room for the test");
        packs.ShouldContain(p => p.Contains("## Diff given to this group"));

        var collate = Node(run, 1, "collate").GetProperty("summary").GetString()!;
        collate.ShouldContain("Diff coverage: 6 changed files: ");
        collate.ShouldContain("1 no reviewer saw (0 production)");
        var coverage = run.GetProperty("diffCoverage");
        coverage.GetProperty("changed").GetInt32().ShouldBe(6);
        coverage.GetProperty("unseen").GetInt32().ShouldBe(1);
        coverage.GetProperty("productionUnseen").GetInt32().ShouldBe(0);
        coverage.GetProperty("whole").GetInt32().ShouldBe(5);
        pr.Read(p => p.Reviews.Last().Body).ShouldContain("**Diff coverage:** 6 changed files: 5 whole in a reviewer's pack, 1 hunk headers only");
        Node(run, 1, "needs-human-approval").GetProperty("summary").GetString()!.ShouldNotContain("HumanRequiredWhenProductionUnseen");
    }

    /// <summary>
    /// GitHub #295: with sharding off, the production files cut to hunk headers go unseen: the run is flagged with them, the summary comment
    /// names them, and <c>humanRequiredWhenProductionUnseen</c> asks a person to approve it.
    /// </summary>
    [Test]
    public async Task GH295_production_files_no_reviewer_saw_flag_the_run_and_can_require_a_person()
    {
        const int number = 2951;
        var pr = OpenShardedPr(number);
        using var client = factory.CreateClient();

        var id = await StartWithPolicyAsync(client, number,
            new { packDiffTokenBudget = 500, packShardTokenBudget = 0, humanRequiredWhenProductionUnseen = true, approval = new { blockAtLeast = "major" } });
        var run = await WaitForAsync(client, id, "AtGate");

        var unseen = run.GetProperty("diffCoverage").GetProperty("unseenProduction").EnumerateArray().Select(p => p.GetString()).ToList();
        unseen.ShouldContain("src/Shard/Alpha.cs");
        unseen.ShouldContain("src/Shard/Beta.cs");
        unseen.ShouldContain("src/Shard/Gamma.cs");
        Node(run, 1, "collate").GetProperty("summary").GetString()!.ShouldContain("changed production files no reviewer saw whole or opened: ");
        pr.Read(p => p.Reviews.Last().Body).ShouldContain("Production files no reviewer saw: ");
        var needs = Node(run, 1, "needs-human-approval");
        needs.GetProperty("outcome").GetString().ShouldBe("yes", needs.GetProperty("summary").GetString());
        needs.GetProperty("summary").GetString()!.ShouldContain("no reviewer saw (HumanRequiredWhenProductionUnseen)");
    }
}
