using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewExecutionSummaryApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Summary_pages_reconstruct_utf8_and_crlf_and_reject_an_execution_from_another_run()
    {
        const string summary = "abc🚀xyz\r\né";
        var run = NewRun(summary);
        var other = NewRun("A different run's output");
        await SaveAsync(run, other);
        using var client = factory.CreateClient();

        var reconstructed = new StringBuilder();
        var offset = 0;
        (string Text, int? NextOffset)[] expected =
            [("abc", 3), ("🚀", 4), ("xyz", 7), ("\r\né", null)];
        foreach (var (expectedText, expectedNextOffset) in expected)
        {
            var page = await ReadPageAsync(client, $"{SummaryUrl(run)}?offset={offset}&limit=4");
            var text = page.GetProperty("text").GetString()!;
            text.ShouldBe(expectedText);
            Encoding.UTF8.GetByteCount(text).ShouldBeLessThanOrEqualTo(4);
            var next = page.GetProperty("nextOffset");
            if (expectedNextOffset is { } expectedOffset)
            {
                offset = next.GetInt32();
                offset.ShouldBe(expectedOffset);
            }
            else
            {
                next.ValueKind.ShouldBe(JsonValueKind.Null);
            }
            reconstructed.Append(text);
        }
        reconstructed.ToString().ShouldBe(summary);

        using var wrongRun = await client.GetAsync(SummaryUrl(other, run.Nodes.Single().Id));
        wrongRun.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var splitCrLf = await client.GetAsync($"{SummaryUrl(run)}?offset=8");
        splitCrLf.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task Empty_and_exact_size_pages_end_and_unavailable_summaries_are_not_found()
    {
        const int pageSize = 4096;
        var summary = new string('x', pageSize);
        var exact = NewRun(summary);
        var empty = NewRun("");
        var unavailable = NewRun(null);
        await SaveAsync(exact, empty, unavailable);
        using var client = factory.CreateClient();

        var exactPage = await ReadPageAsync(client, SummaryUrl(exact));
        exactPage.GetProperty("text").GetString().ShouldBe(summary);
        exactPage.GetProperty("nextOffset").ValueKind.ShouldBe(JsonValueKind.Null);
        var emptyPage = await ReadPageAsync(client, SummaryUrl(empty));
        emptyPage.GetProperty("text").GetString().ShouldBe("");
        emptyPage.GetProperty("nextOffset").ValueKind.ShouldBe(JsonValueKind.Null);

        using var missing = await client.GetAsync(SummaryUrl(unavailable));
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        foreach (var query in new[] { "limit=3", "limit=4097", "offset=-1", "offset=4097" })
        {
            using var invalid = await client.GetAsync($"{SummaryUrl(exact)}?{query}");
            invalid.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, query);
        }
    }

    private static string SummaryUrl(ReviewRun run, Guid? executionId = null) =>
        $"/api/review-runs/{run.Id}/executions/{executionId ?? run.Nodes.Single().Id}/summary";

    private static async Task<JsonElement> ReadPageAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "the run's execution summary page is served");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task SaveAsync(params ReviewRun[] runs)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewRuns.AddRange(runs);
        await db.SaveChangesAsync();
    }

    private static ReviewRun NewRun(string? summary)
    {
        var now = DateTime.UtcNow;
        return new ReviewRun
        {
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = now },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = now,
            UpdatedAt = now,
            Nodes =
            [
                new ReviewNodeExecution
                {
                    NodeId = "intake", Iteration = 1, Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Succeeded,
                    Summary = summary,
                },
            ],
        };
    }
}
