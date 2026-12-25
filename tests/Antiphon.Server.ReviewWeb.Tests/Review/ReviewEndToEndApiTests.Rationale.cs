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
    /// <summary>The repo whose image-bump rule explains itself from facts and requires category C (GitHub #117).</summary>
    private const string RationaleRepo = "acme/deployments-rationale";

    private static readonly ReviewSimpleChangeRule RationaleImageBumpRule = new()
    {
        Id = "release-image-bump",
        Files = ["tenants/**/values.yaml"],
        AllowedKeys = ["image.tag", "**.image.tag"],
        ValuePattern = @"^\d+(\.\d+){1,3}$",
        Rationale = "Simple {{env}} image bump of a risk category {{app.riskCategory}} application ({{app.name}} {{old}} -> {{new}}, change {{change.ticket}}). "
            + "Policy {{policy.ref}}: category {{app.riskCategory}} release bumps need no reviewer approval.",
        PolicyRef = "CP-7 3.2",
        RequireFacts = new() { ["app.riskCategory"] = ["C"] },
    };

    private static readonly ReviewFactsSettings RationaleFacts = new()
    {
        PathPatterns = ["tenants/<team>/<cluster>_<env>/apps/<app>/"],
        Apps = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ledger"] = new() { ["riskCategory"] = "C", ["owner"] = "team-ledger" },
            ["payments"] = new() { ["riskCategory"] = "A", ["owner"] = "team-payments" },
        },
        ChangeTicketPattern = @"CHG\d+",
    };

    [Test]
    public async Task A_category_C_image_bump_is_bot_approved_with_its_rationale_and_facts()
    {
        const int number = 11701;
        const string path = "tenants/fin/eu1_production/apps/ledger/values.yaml";
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump ledger to 1.2.150 (CHG4711)", "dana", baseSha, headSha,
            [new(path, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-  tag: 1.2.149\n+  tag: 1.2.150\n");
        factory.Host.FileContents[(baseSha, path)] = "image:\n  tag: 1.2.149\n";
        factory.Host.FileContents[(headSha, path)] = "image:\n  tag: 1.2.150\n";
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = RationaleRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "MergeGate");
        const string rationale = "Simple production image bump of a risk category C application (ledger 1.2.149 -> 1.2.150, change CHG4711). "
            + "Policy CP-7 3.2: category C release bumps need no reviewer approval.";
        var decide = Node(run, 1, "needs-human-approval");
        decide.GetProperty("outcome").GetString().ShouldBe("no");
        var approval = decide.GetProperty("approval");
        approval.GetProperty("rationale").GetString().ShouldBe(rationale);
        var facts = approval.GetProperty("facts").EnumerateArray()
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => (string.Join(", ", f.GetProperty("values").EnumerateArray().Select(v => v.GetString())), f.GetProperty("source").GetString()));
        facts["env"].ShouldBe(("production", "path"));
        facts["app.riskCategory"].ShouldBe(("C", "static"));
        facts["app.owner"].ShouldBe(("team-ledger", "static"));
        facts["change.ticket"].ShouldBe(("CHG4711", "change-ticket"));
        Node(run, 1, "bot-approve").GetProperty("approval").GetProperty("rationale").GetString().ShouldBe(rationale);
        // GitHub #198: the structured rationale (RationaleDetail standard, the default) follows the configured one, folded.
        var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
        body.ShouldStartWith($"Approved by Antiphon: round 1 is clean and no rule needs a human.\n\n{rationale}\n\n<details>\n"
            + "<summary>Why Antiphon approved: simple change · no model review · no human-gate rule fired</summary>\n\n");
        body.ShouldContain("- **Change:** simple change (release&#45;image&#45;bump) · categories: none · blast radius: not scored\n");
        body.ShouldContain("no earlier round needed a person; no human&#45;required category; contract not scored; reversal not scored; size XS not in LargeSizes");
        body.ShouldContain("1 required facts allowed &#40;RequireFacts&#41;");
        body.ShouldContain("- **Verify:** not run: a simple change takes no model review\n");
        body.ShouldEndWith("\n</details>");
    }

    /// <summary>GitHub #198: <c>Approval:RationaleDetail</c> minimal posts the approval body exactly as before #198.</summary>
    [Test]
    public async Task RationaleDetail_minimal_keeps_the_approval_body_as_it_was()
    {
        const int number = 11703;
        const string path = "tenants/fin/eu1_production/apps/ledger/values.yaml";
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump ledger to 1.2.151 (CHG4712)", "dana", baseSha, headSha,
            [new(path, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-  tag: 1.2.150\n+  tag: 1.2.151\n");
        factory.Host.FileContents[(baseSha, path)] = "image:\n  tag: 1.2.150\n";
        factory.Host.FileContents[(headSha, path)] = "image:\n  tag: 1.2.151\n";
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var entry = policy.Repos[RationaleRepo];
        using var client = factory.CreateClient();
        try
        {
            entry.Approval = new() { RationaleDetail = "minimal" };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = RationaleRepo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem()).ShouldBe("Approved by Antiphon: round 1 is clean and no rule needs a human.\n\n"
                + "Simple production image bump of a risk category C application (ledger 1.2.150 -> 1.2.151, change CHG4712). "
                + "Policy CP-7 3.2: category C release bumps need no reviewer approval.");
        }
        finally
        {
            entry.Approval = null;
        }
    }

    [Test]
    public async Task A_category_A_image_bump_needs_a_person_and_says_which_fact()
    {
        const int number = 11702;
        const string path = "tenants/fin/eu1_production/apps/payments/values.yaml";
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump payments to 3.4.5", "dana", baseSha, headSha,
            [new(path, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-  tag: 3.4.4\n+  tag: 3.4.5\n");
        factory.Host.FileContents[(baseSha, path)] = "image:\n  tag: 3.4.4\n";
        factory.Host.FileContents[(headSha, path)] = "image:\n  tag: 3.4.5\n";
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = RationaleRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        Node(run, 1, "simple-change").GetProperty("outcome").GetString().ShouldBe("simple");
        Node(run, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes");
        OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldContain(
            "simple-change release-image-bump: fact app.riskCategory is A (from static), not one RequireFacts allows (C)");
        pr.Read(p => p.Approvals.ToList()).ShouldBeEmpty();
    }
}
