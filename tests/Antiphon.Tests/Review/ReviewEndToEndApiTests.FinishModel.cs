using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #65 follow-up: with FinishModelCheck, a finding the anchor rule keeps open after an unreviewed push is asked
    /// still_present on the change; a confident no fixes it. With FinishComment the report is posted on the PR.
    /// </summary>
    [Test]
    public async Task On_merge_the_model_check_fixes_a_finding_whose_line_stayed_and_the_report_is_posted()
    {
        const int number = 128;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\n" + LeaseAnchor + "\n";
            factory.Decisions.Yes("still_present_f1", 0.1);
            policy.FinishModelCheck = true;
            policy.FinishComment = true;
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var run = await WaitForAsync(client, id, "Merged");
            var f1 = (await FindingsAsync(client, id))["F1"];
            f1.GetProperty("status").GetString().ShouldBe("Fixed", "the line stayed, but the model says the defect is gone");
            f1.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("text").GetString()!.Contains("still_present p=0.10"));
            run.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "review-run-finish")
                .GetProperty("summary").GetString()!.ShouldContain("1 fixed, 0 still open");
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldStartWith("**Antiphon review finished**");
        }
        finally
        {
            policy.FinishModelCheck = false;
            policy.FinishComment = false;
            factory.Host.Capabilities = capabilities;
        }
    }
}
