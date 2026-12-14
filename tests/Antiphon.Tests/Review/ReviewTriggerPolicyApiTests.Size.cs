using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public sealed partial class ReviewTriggerPolicyApiTests
{
    [Test]
    public async Task C273_a_size_guard_counts_the_prs_changed_lines_and_explain_names_the_limit()
    {
        const string repo = "size-org/service";
        const int pr = 8731;
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8731);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.Open(pr, "Grow", "bob", "size-base", "size-head",
            [new("src/a.cs", CodeHostFileStatus.Modified, 8, 0), new("src/b.cs", CodeHostFileStatus.Modified, 2, 3)], "");
        using var client = factory.CreateClient();
        var key = Uri.EscapeDataString(identity.Key);
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var rulePath = $"/api/review-triggers/rules/repo/{key}";
        try
        {
            using (var zero = await client.PutAsJsonAsync(rulePath, new { maxChangedFiles = 0 }))
                zero.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            using (var action = await client.PutAsJsonAsync(rulePath, new { maxChangedLines = 10, sizeAction = "workflow" }))
                action.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rulePath, new { maxChangedLines = 10 })).EnsureSuccessStatusCode();

            var large = await Explain();
            large.GetProperty("result").GetString().ShouldBe("Ignore");
            large.GetProperty("reason").GetString().ShouldStartWith("Not reviewed: PR is too large (13 changed lines, over 10); a review command starts it");

            (await client.PutAsJsonAsync(rulePath, new { maxChangedLines = 13, maxChangedFiles = 2 })).EnsureSuccessStatusCode();
            (await Explain()).GetProperty("result").GetString().ShouldBe("StartRun");
        }
        finally
        {
            await client.DeleteAsync(rulePath);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Pr(pr).Close();
        }

        async Task<JsonElement> Explain()
        {
            using var response = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, pr });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
