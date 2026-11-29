using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <c>POST /api/review-runs/resolve</c> over HTTP against the real host and Postgres: the route, its
/// services, the 422 and the JSON shape the client reads. The text used is refused by pattern, so no
/// code host, git process or model is reached.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEngine")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
public class ReviewIntakeResolveApiTests(AntiphonWebAppFactory factory)
{
    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task Empty_text_is_a_422_and_a_folder_outside_every_configured_repo_is_an_unresolved_answer_that_creates_nothing()
    {
        using var client = factory.CreateClient();
        var runsBefore = (await client.GetFromJsonAsync<JsonElement>("/api/review-runs")).GetProperty("total").GetInt32();

        using var empty = await client.PostAsJsonAsync("/api/review-runs/resolve", new { text = "   " });
        empty.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await empty.Content.ReadAsStringAsync());
        (await empty.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").GetProperty("text").GetArrayLength().ShouldBe(1);

        var folder = Path.Combine(Path.GetTempPath(), "antiphon-intake-" + Guid.NewGuid().ToString("N"));
        using var refused = await client.PostAsJsonAsync("/api/review-runs/resolve", new { text = folder });
        refused.StatusCode.ShouldBe(HttpStatusCode.OK, await refused.Content.ReadAsStringAsync());
        var read = await refused.Content.ReadFromJsonAsync<JsonElement>();

        read.GetProperty("status").GetString().ShouldBe("Unresolved");
        read.GetProperty("source").GetString().ShouldBe("Pattern");
        read.GetProperty("kind").GetString().ShouldBe("LocalFolder");
        read.GetProperty("titleSource").GetString().ShouldBe("None");
        read.GetProperty("enterprise").GetBoolean().ShouldBeFalse();
        foreach (var absent in new[] { "request", "repo", "prNumber", "hostUrl", "title", "authorLogin", "state", "baseRef", "headRef", "local", "ai", "titleAi", "existingRunId" })
            read.GetProperty(absent).ValueKind.ShouldBe(JsonValueKind.Null, absent);
        read.GetProperty("candidates").GetArrayLength().ShouldBe(0);
        read.GetProperty("problem").GetString().ShouldNotBeNull().ShouldContain("is not inside a repository configured under Review:CodeHosts:Repos");
        read.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("name").GetString(), s.GetProperty("outcome").GetString())).ShouldBe(
            [("Known links", "NoMatch"), ("Local folder", "Failed")]);
        read.GetProperty("steps")[1].GetProperty("detail").GetString().ShouldBe(read.GetProperty("problem").GetString());

        (await client.GetFromJsonAsync<JsonElement>("/api/review-runs")).GetProperty("total").GetInt32().ShouldBe(runsBefore, "resolving creates nothing");
    }
}
