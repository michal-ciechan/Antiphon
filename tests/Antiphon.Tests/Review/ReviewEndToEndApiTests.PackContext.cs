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
    /// <summary>
    /// GitHub #71: a reviewer can check the change against its description from the pack alone: the PR description is in
    /// every pack and in select's input, and with PackWholeFileMaxChars a small changed file is in the pack whole.
    /// </summary>
    [Test]
    public async Task Packs_carry_the_PR_description_and_small_changed_files_whole()
    {
        const int number = 117;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\npublic sealed class Lease { /* whole-file marker */ }\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            policy.PackWholeFileMaxChars = 2_000;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            var pack = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).Select(r => r.Pack).First();
            pack.ShouldContain("## Description\nKeeps the lease until the save completes.".ReplaceLineEndings());
            pack.ShouldContain("### src/Lease.cs");
            pack.ShouldContain("/* whole-file marker */");
            factory.Decisions.Requests.Where(r => r.Questions.Any(q => q.Name.StartsWith("applies_", StringComparison.Ordinal)))
                .ShouldContain(r => r.State.Contains("Keeps the lease until the save completes."), "select sees the description");
        }
        finally
        {
            policy.PackWholeFileMaxChars = 0;
            factory.Host.Capabilities = capabilities;
        }
    }
}
