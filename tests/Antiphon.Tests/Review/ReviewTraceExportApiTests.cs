using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #112: <c>GET /api/review-runs/{id}/trace</c> exports a stored run as OTLP/JSON or JSONL.</summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewTraceExportApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task Stored_run_exports_as_otlp_json_and_jsonl()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var runId = Guid.NewGuid();
        var fanOut = Execution(runId, "review", ReviewNodeKind.FanOut, 1, start);
        var reviewer = Execution(runId, "reviewer", ReviewNodeKind.Agent, 2, start, "security");
        reviewer.Provider = "claude";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1200;
        reviewer.OutputTokens = 300;
        reviewer.CostUsd = 0.25m;
        reviewer.CostBasis = "api-equivalent";
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 1));
        var run = new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = start },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = start,
            UpdatedAt = start.AddMinutes(5),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "manual", StartedAt = start }],
            Nodes = [fanOut, reviewer],
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.Add(run);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        using (var otlp = await client.GetAsync($"/api/review-runs/{runId}/trace"))
        {
            otlp.StatusCode.ShouldBe(HttpStatusCode.OK);
            otlp.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
            otlp.Headers.CacheControl!.NoStore.ShouldBeTrue();
            using var document = JsonDocument.Parse(await otlp.Content.ReadAsStringAsync());
            var spans = document.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans")
                .EnumerateArray().ToList();
            spans.Count.ShouldBe(4); // run, iteration, fan-out, reviewer
            spans.ShouldAllBe(s => s.GetProperty("traceId").GetString() == runId.ToString("N"));
            spans[0].GetProperty("name").GetString().ShouldBe("review acme/widgets");
            var agent = spans.Single(s => s.GetProperty("name").GetString() == "invoke_agent security");
            var keys = agent.GetProperty("attributes").EnumerateArray().Select(a => a.GetProperty("key").GetString()).ToList();
            keys.ShouldContain("gen_ai.usage.input_tokens");
            keys.ShouldContain("llm.token_count.prompt");
            agent.GetProperty("events").EnumerateArray().Count(e => e.GetProperty("name").GetString() == "antiphon.agent_task").ShouldBe(1);
        }

        using (var jsonl = await client.GetAsync($"/api/review-runs/{runId}/trace?format=jsonl"))
        {
            jsonl.StatusCode.ShouldBe(HttpStatusCode.OK);
            jsonl.Content.Headers.ContentType!.MediaType.ShouldBe("application/x-ndjson");
            var lines = (await jsonl.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            lines.Length.ShouldBe(5);
            using var header = JsonDocument.Parse(lines[0]);
            header.RootElement.GetProperty("spanCount").GetInt32().ShouldBe(4);
        }

        using (var unknownFormat = await client.GetAsync($"/api/review-runs/{runId}/trace?format=xml"))
            unknownFormat.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var missing = await client.GetAsync($"/api/review-runs/{Guid.NewGuid()}/trace"))
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static ReviewNodeExecution Execution(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, DateTime start,
        string? itemKey = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = itemKey, Summary = $"{nodeId} done",
        StartedAt = start.AddMinutes(sequence), CompletedAt = start.AddMinutes(sequence + 2),
    };
}
