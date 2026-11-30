using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #93: with ProxyAnchor same-file, a finding outside the diff is a thread on an innocent diff line of its file.</summary>
    [Test]
    public async Task A_finding_outside_the_diff_is_posted_as_a_thread_on_a_proxy_line_with_a_note()
    {
        const int number = 113;
        const string anchor = "public Lease(IDbContext db)";
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\npublic sealed class Lease\n{\n    " + anchor + "\n    {\n    }\n}\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", anchor, "The constructor never takes the lock",
                "The lease is usable before it holds the lock."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            policy.ProxyAnchor = "same-file";
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var comment = pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem());
            comment.Path.ShouldBe("src/Lease.cs");
            comment.Line.ShouldNotBe(5, "line 5 is the finding's real line, outside the diff");
            comment.Body.ShouldStartWith("ℹ️ This thread is about `src/Lease.cs:5`");
            comment.Body.ShouldContain("The constructor never takes the lock");
            Node(run, 1, "publish").GetProperty("summary").GetString()!.ShouldContain("Threads on a proxy line (GitHub #93): F1 about src/Lease.cs:5 on src/Lease.cs:");
        }
        finally
        {
            policy.ProxyAnchor = "off";
            factory.Host.Capabilities = capabilities;
        }
    }
}
