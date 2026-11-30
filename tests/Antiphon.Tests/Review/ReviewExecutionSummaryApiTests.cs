using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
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

    [Test]
    public async Task Run_detail_previews_a_long_intake_summary_and_keeps_short_and_route_failure_summaries_whole()
    {
        // GH-61 S-PAY: a 200-file intake body is over 4,096 UTF-8 bytes; a rocket straddles the 1,024 cut.
        var files = Enumerable.Range(0, ReviewIntake.SummaryFileLimit)
            .Select(i => new CodeHostChangedFile($"src/feature/module{i:000}/Component{i:000}.cs", CodeHostFileStatus.Modified, i, 1))
            .ToList();
        var intake = ReviewIntake.Summary(files, "base 1111111, head 2222222");
        intake = intake[..1023] + "🚀" + intake[1023..];
        string[] warnings = ["Commit status refused: 403"];
        var longRun = NewRun($"{intake}\n{warnings[0]}");
        longRun.Nodes.Single().Warnings = warnings;
        const string shortSummary = "12 files, +340 -20, size M";
        var shortRun = NewRun(shortSummary);
        var routeFailure = $"{intake}\n{warnings[0]}\nNo edge leaves 'intake' for outcome 'moved'.";
        var failedRun = NewRun(routeFailure);
        var failedNode = failedRun.Nodes.Single();
        failedNode.Status = ReviewNodeStatus.Failed;
        failedNode.Outcome = "moved";
        failedNode.Warnings = warnings;
        await SaveAsync(longRun, shortRun, failedRun);
        using var client = factory.CreateClient();

        var preview = await DetailNodeAsync(client, longRun);
        var text = preview.GetProperty("summary").GetString()!;
        text.Length.ShouldBeLessThanOrEqualTo(1024);
        text.ShouldBe(intake[..1023], "the cut keeps the rocket's surrogate pair whole");
        preview.GetProperty("summaryTruncated").GetBoolean().ShouldBeTrue();

        var full = new StringBuilder();
        int? offset = 0;
        while (offset is { } next)
        {
            var page = await ReadPageAsync(client, $"{SummaryUrl(longRun)}?offset={next}");
            full.Append(page.GetProperty("text").GetString());
            var nextOffset = page.GetProperty("nextOffset");
            offset = nextOffset.ValueKind == JsonValueKind.Null ? null : nextOffset.GetInt32();
        }
        var body = full.ToString()[..^(warnings[0].Length + 1)];
        body.ShouldBe(intake);
        preview.GetProperty("summaryLength").GetInt32().ShouldBe(body.EnumerateRunes().Count());

        foreach (var (run, stored) in new[] { (shortRun, shortSummary), (failedRun, routeFailure) })
        {
            var node = await DetailNodeAsync(client, run);
            node.GetProperty("summary").GetString().ShouldBe(stored);
            node.GetProperty("summaryTruncated").GetBoolean().ShouldBeFalse();
            node.GetProperty("summaryLength").ValueKind.ShouldBe(JsonValueKind.Null);
        }
    }

    private static async Task<JsonElement> DetailNodeAsync(HttpClient client, ReviewRun run)
    {
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{run.Id}");
        return detail.GetProperty("nodes").EnumerateArray().Single();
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
