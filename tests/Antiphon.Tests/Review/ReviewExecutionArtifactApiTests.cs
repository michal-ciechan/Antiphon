using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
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
public sealed class ReviewExecutionArtifactApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Reviewer_execution_pages_retained_brief_and_answer_and_reports_unretained_kinds()
    {
        var token = "ghp_" + new string('a', 36);
        var brief = $"Review the pack 🚀 with {token} then answer.";
        const string answer = "@abf review-findings/1\r\nsummary: clean ✓";
        var pack = $"# Pack\nfiles: a.cs\n{token}";
        var now = DateTime.UtcNow;
        var reviewer = Execution("reviewer", ReviewNodeKind.Agent, "security",
            ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 2)));
        reviewer.Transport = ReviewTransport.Seat;
        var decision = Execution("categorise", ReviewNodeKind.Decision);
        var completion = Execution("verify", ReviewNodeKind.Completion);
        var publish = Execution("publish", ReviewNodeKind.Code);
        var run = NewRun(reviewer, decision, completion, publish);
        var other = NewRun(Execution("intake", ReviewNodeKind.Code));
        var taskId = ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", reviewer.Id, 2);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.AddRange(run, other);
            db.ReviewContextPacks.Add(new ReviewContextPack
            {
                Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = "security", Content = pack, CreatedAt = now,
            });
            // Attempt 1's task was pruned by retention; attempt 2's is kept.
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Goal = brief, Title = "Security review", Result = answer,
                Role = AgentTaskRole.Review, Status = AgentTaskStatus.Succeeded, WorkingDirectory = Path.GetTempPath(),
                CreatedAt = now, CompletedAt = now, ReviewerRunId = run.Id, ReviewerNodeId = reviewer.Id, ReviewerAttempt = 2,
            });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var listing = await GetJsonAsync(client, ArtifactsUrl(run, reviewer));
        listing.GetProperty("executionId").GetGuid().ShouldBe(reviewer.Id);
        listing.GetProperty("kind").GetString().ShouldBe("Agent");
        var items = listing.GetProperty("items").EnumerateArray().ToList();
        items.Select(Describe).ShouldBe(
        [
            "pack::True:",
            "input:1:False:expired",
            "output:1:False:expired",
            "input:2:True:",
            "output:2:True:",
        ]);
        items[3].GetProperty("taskId").GetGuid().ShouldBe(taskId);

        var input = await ReassembleAsync(client, $"{ArtifactsUrl(run, reviewer)}/input?attempt=2", 4);
        input.ShouldBe("Review the pack 🚀 with ghp_*** then answer.");
        input.ShouldNotContain(token);
        (await ReassembleAsync(client, $"{ArtifactsUrl(run, reviewer)}/output", 4096)).ShouldBe(answer);
        (await ReassembleAsync(client, $"{ArtifactsUrl(run, reviewer)}/pack", 4096)).ShouldBe(pack);
        await ShouldBeNotFoundAsync(client, $"{ArtifactsUrl(run, reviewer)}/input?attempt=1");
        await ShouldBeNotFoundAsync(client, $"{ArtifactsUrl(run, reviewer)}/input?attempt=3");

        foreach (var unretained in new[] { decision, completion, publish })
        {
            var parts = (await GetJsonAsync(client, ArtifactsUrl(run, unretained))).GetProperty("items").EnumerateArray().ToList();
            parts.Count.ShouldBeGreaterThan(0);
            foreach (var part in parts)
            {
                part.GetProperty("available").GetBoolean().ShouldBeFalse(unretained.NodeId);
                part.GetProperty("reason").GetString().ShouldBe(unretained == publish
                    ? "A Code step keeps no raw input or output."
                    : "No model call artifacts are available for this execution.");
            }
            await ShouldBeNotFoundAsync(client, $"{ArtifactsUrl(run, unretained)}/input");
            await ShouldBeNotFoundAsync(client, $"{ArtifactsUrl(run, unretained)}/output");
        }

        // An execution id paired with another run's id is not found.
        await ShouldBeNotFoundAsync(client, ArtifactsUrl(other, reviewer));
        await ShouldBeNotFoundAsync(client, $"{ArtifactsUrl(other, reviewer)}/input?attempt=2");

        using var download = await client.GetAsync($"/api/review-runs/{run.Id}/artifacts.zip");
        download.EnsureSuccessStatusCode();
        download.Headers.CacheControl!.NoStore.ShouldBeTrue();
        download.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        await using var stream = await download.Content.ReadAsStreamAsync();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var prefix = $"1/{reviewer.Id:N}/";
        zip.Entries.Select(entry => entry.FullName).ShouldBe([prefix + "pack.txt", prefix + "2-input.txt", prefix + "2-output.txt"]);
        using var reader = new StreamReader(zip.GetEntry(prefix + "2-input.txt")!.Open());
        (await reader.ReadToEndAsync()).ShouldBe(input);
        using var packReader = new StreamReader(zip.GetEntry(prefix + "pack.txt")!.Open());
        (await packReader.ReadToEndAsync()).ShouldBe("# Pack\nfiles: a.cs\nghp_***");
        await ShouldBeNotFoundAsync(client, $"/api/review-runs/{Guid.NewGuid()}/artifacts.zip");
    }

    private static string Describe(JsonElement item) =>
        $"{item.GetProperty("part").GetString()}:"
        + $"{(item.TryGetProperty("attempt", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt32() : null)}:"
        + $"{item.GetProperty("available").GetBoolean()}:"
        + $"{(item.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null)}";

    private static async Task<string> ReassembleAsync(HttpClient client, string url, int limit)
    {
        var text = new StringBuilder();
        int? offset = 0;
        var separator = url.Contains('?') ? '&' : '?';
        for (var pages = 0; offset is { } current; pages++)
        {
            pages.ShouldBeLessThan(200, "paging terminates");
            var page = await GetJsonAsync(client, $"{url}{separator}offset={current}&limit={limit}");
            var chunk = page.GetProperty("text").GetString()!;
            Encoding.UTF8.GetByteCount(chunk).ShouldBeLessThanOrEqualTo(limit);
            text.Append(chunk);
            var next = page.GetProperty("nextOffset");
            offset = next.ValueKind == JsonValueKind.Null ? null : next.GetInt32();
        }
        return text.ToString();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task ShouldBeNotFoundAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, url);
    }

    private static string ArtifactsUrl(ReviewRun run, ReviewNodeExecution execution) =>
        $"/api/review-runs/{run.Id}/executions/{execution.Id}/artifacts";

    private static ReviewNodeExecution Execution(string nodeId, ReviewNodeKind kind, string? itemKey = null, string? outputJson = null) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = 1, Kind = kind, Status = ReviewNodeStatus.Succeeded, ItemKey = itemKey,
        Summary = $"{nodeId} done", OutputJson = outputJson,
    };

    private static ReviewRun NewRun(params ReviewNodeExecution[] nodes)
    {
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = now },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = now,
            UpdatedAt = now,
            Nodes = [.. nodes],
        };
        foreach (var node in nodes)
            node.RunId = run.Id;
        return run;
    }
}
