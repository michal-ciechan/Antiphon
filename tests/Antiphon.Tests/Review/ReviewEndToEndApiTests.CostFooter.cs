using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo whose entry sets <c>Review:Policy:Repos:&lt;repo&gt;:ShowCost</c> footer (GitHub #114).</summary>
    private const string CostRepo = "acme/costs";

    /// <summary>
    /// GitHub #114 through the real steps: the repo entry turns the cost footer on (the instance stays off). The dry run's
    /// recorded summary carries "cost up to publish" with actual and estimated apart, and on this clean round the recorded
    /// approval carries "cost up to approval", both with the run link. The figures are the scripted models' stored usage.
    /// </summary>
    [Test]
    public async Task A_repo_with_ShowCost_footer_records_the_cost_line_on_the_dry_run_summary_and_approval()
    {
        const int number = 2390;
        OpenMinorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            policy.Repos[CostRepo] = new() { ShowCost = "footer" };
            policy.ShowCost.ShouldBe("off", "only the repo entry asks for the footer");
            var id = await StartDryRunAsync(client, CostRepo, number);
            var run = await WaitForAsync(client, id, "Closed");

            var writes = run.GetProperty("dryRunWrites").EnumerateArray().ToList();
            var summary = Body(writes, "review");
            var approval = Body(writes, "approve");
            var link = Regex.Escape($" · [run](<https://antiphon.test/reviews/{id}>)");
            // GitHub #233: one headline line, then the collapsed block with the round bullet and the run totals.
            const string Money = @"&#36;\d+\.\d{{2,4}}";
            const string Time = @"\d+(s|m\d\ds)";
            var line = @"Cost up to {0}: (" + Money + @" \(" + Money + @" actual, &#36;(?<estimated>\d+\.\d{{2,4}}) estimated\)|&#36;(?<estimated>\d+\.\d{{2,4}}) estimated)"
                + @" · 1 round · \d+ model calls? · work " + Time + "( · waited [^\n]*)?" + link + @"\r?\n\r?\n"
                + @"<details><summary>Cost and cache details</summary>\r?\n\r?\n"
                + @"- Round 1 · " + Money + @" · \d+ model calls? · [^\n]*work " + Time + @"[^\n]*\r?\n(  - [^\n]*\r?\n)*"
                + @"- Run totals · " + Money + " actual · " + Money + @" estimated · \d+ model calls? · models: [^\n]*claude&#45;scripted[^\n]* · "
                + Time + @" since start\r?\n\r?\n</details>";

            var published = Regex.Match(summary, string.Format(line, "publish") + @"\r?\n$");
            published.Success.ShouldBeTrue(summary);
            published.Groups["estimated"].Value.ShouldNotBe("0.00", "the scripted reviewer's api-equivalent cost is shown apart");
            summary.ShouldContain("Findings:");

            approval.ShouldStartWith("Approved by Antiphon: round 1 is clean and no rule needs a human.");
            Regex.IsMatch(approval, @"\n\n" + string.Format(line, "approval") + "$").ShouldBeTrue(approval);
        }
        finally
        {
            policy.Approval = null;
            policy.Repos.Remove(CostRepo);
        }

        static string Body(List<JsonElement> writes, string kind) =>
            writes.Single(w => w.GetProperty("kind").GetString() == kind).GetProperty("body").GetString()!;
    }
}
