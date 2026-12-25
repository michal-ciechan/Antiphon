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

        // 2026-12-17: one agent's inputs and outputs as a download of that execution; the parts not kept are in the manifest.
        using var download = await client.GetAsync($"/api/review-runs/{run.Id}/artifacts.zip?execution={reviewer.Id}&include=inputs,outputs");
        download.EnsureSuccessStatusCode();
        download.Headers.CacheControl!.NoStore.ShouldBeTrue();
        download.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        FileName(download).ShouldBe($"review-{run.Id.ToString("N")[..8]}-reviewer-security-it1.zip");
        using var zip = await ZipAsync(download);
        const string prefix = "it1/reviewer/security/";
        zip.Entries.Select(entry => entry.FullName).ShouldBe([
            prefix + "output.json", prefix + "summary.md", prefix + "pack.txt", prefix + "2-input.txt", prefix + "2-output.txt", "manifest.json"]);
        (await TextAsync(zip, prefix + "2-input.txt")).ShouldBe(input);
        (await TextAsync(zip, prefix + "pack.txt")).ShouldBe("# Pack\nfiles: a.cs\nghp_***");
        (await TextAsync(zip, prefix + "summary.md")).ShouldBe("reviewer done");
        var manifest = JsonDocument.Parse(await TextAsync(zip, "manifest.json")).RootElement;
        manifest.GetProperty("include").EnumerateArray().Select(kind => kind.GetString()).ShouldBe(["inputs", "outputs"]);
        var entry = manifest.GetProperty("executions").EnumerateArray().Single();
        entry.GetProperty("folder").GetString().ShouldBe("it1/reviewer/security");
        entry.GetProperty("notRetained").EnumerateArray()
            .Select(part => $"{part.GetProperty("part").GetString()}:{part.GetProperty("reason").GetString()}")
            .ShouldBe(["1-input:expired", "1-output:expired"]);
        await ShouldBeNotFoundAsync(client, $"/api/review-runs/{Guid.NewGuid()}/artifacts.zip");
    }

    [Test]
    public async Task Downloads_a_group_with_its_logic_and_trace_narrows_to_one_agent_and_refuses_what_the_run_does_not_have()
    {
        var categorise = Execution("categorise", ReviewNodeKind.Decision);
        var security = Execution("reviewer", ReviewNodeKind.Agent, "security");
        var style = Execution("reviewer", ReviewNodeKind.Agent, "style");
        var again = Execution("reviewer", ReviewNodeKind.Agent, "security");
        again.Iteration = 2;
        var run = NewRun(categorise, security, style, again);
        var other = NewRun(Execution("intake", ReviewNodeKind.Code));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.AddRange(run, other);
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        var url = $"/api/review-runs/{run.Id}/artifacts.zip";

        // The fan-out group (every agent of the step, every iteration) with its logic: the execution and the step's definition.
        using (var group = await client.GetAsync($"{url}?node=reviewer&include=decisions"))
        {
            group.EnsureSuccessStatusCode();
            FileName(group).ShouldBe($"review-{run.Id.ToString("N")[..8]}-reviewer.zip");
            using var zip = await ZipAsync(group);
            zip.Entries.Select(entry => entry.FullName).ShouldBe([
                "it1/reviewer/security/execution.json", "it1/reviewer/security/step.json",
                "it1/reviewer/style/execution.json", "it1/reviewer/style/step.json",
                "it2/reviewer/security/execution.json", "it2/reviewer/security/step.json", "manifest.json"]);
            var execution = JsonDocument.Parse(await TextAsync(zip, "it1/reviewer/style/execution.json")).RootElement;
            execution.GetProperty("id").GetGuid().ShouldBe(style.Id);
            execution.GetProperty("itemKey").GetString().ShouldBe("style");
            execution.GetProperty("kind").GetString().ShouldBe("Agent");
            var step = JsonDocument.Parse(await TextAsync(zip, "it1/reviewer/style/step.json")).RootElement;
            step.GetProperty("step").GetProperty("id").GetString().ShouldBe("reviewer");
            step.GetProperty("incoming").GetArrayLength().ShouldBe(0);
            var fanOut = step.GetProperty("fanOut");
            fanOut.GetProperty("step").GetProperty("id").GetString().ShouldBe("review");
            fanOut.GetProperty("incoming").EnumerateArray().Select(edge => edge.GetProperty("from").GetString()).ShouldContain("packs");
            fanOut.GetProperty("outgoing").EnumerateArray().Select(edge => edge.GetProperty("to").GetString()).ShouldContain("collate");
        }

        // One agent of one iteration, its trace only.
        using (var agent = await client.GetAsync($"{url}?node=reviewer&item=security&iteration=2&include=trace"))
        {
            agent.EnsureSuccessStatusCode();
            FileName(agent).ShouldBe($"review-{run.Id.ToString("N")[..8]}-reviewer-security-it2.zip");
            using var zip = await ZipAsync(agent);
            zip.Entries.Select(entry => entry.FullName).ShouldBe(["it2/reviewer/security/trace.otlp.json", "manifest.json"]);
            JsonDocument.Parse(await TextAsync(zip, "it2/reviewer/security/trace.otlp.json")).RootElement
                .GetProperty("resourceSpans").GetArrayLength().ShouldBeGreaterThan(0);
        }

        // The whole run with the trace carries the run's own trace too; a decision step keeps no raw parts and says why.
        using (var whole = await client.GetAsync($"{url}?include=trace,inputs"))
        {
            whole.EnsureSuccessStatusCode();
            FileName(whole).ShouldBe($"review-{run.Id:N}-artifacts.zip");
            using var zip = await ZipAsync(whole);
            zip.GetEntry("run.trace.otlp.json").ShouldNotBeNull();
            var manifest = JsonDocument.Parse(await TextAsync(zip, "manifest.json")).RootElement;
            var decision = manifest.GetProperty("executions").EnumerateArray().Single(entry => entry.GetProperty("step").GetString() == "categorise");
            decision.GetProperty("notRetained").EnumerateArray().Select(part => part.GetProperty("reason").GetString()).Distinct()
                .ShouldBe(["No model call artifacts are available for this execution."]);
        }

        using (var bad = await client.GetAsync($"{url}?include=bogus"))
            bad.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        await ShouldBeNotFoundAsync(client, $"{url}?execution={other.Nodes.Single().Id}");
        await ShouldBeNotFoundAsync(client, $"{url}?node=no-such-step");
    }

    private static string FileName(HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition!;
        return disposition.FileNameStar ?? disposition.FileName!.Trim('"');
    }

    private static async Task<ZipArchive> ZipAsync(HttpResponseMessage response)
    {
        var buffer = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
        return new ZipArchive(buffer, ZipArchiveMode.Read);
    }

    private static async Task<string> TextAsync(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return await reader.ReadToEndAsync();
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
