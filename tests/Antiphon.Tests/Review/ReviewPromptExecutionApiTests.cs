using System.Net;
using System.Net.Http.Json;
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

/// <summary>
/// GH-63 S2: the run detail carries a Prompt execution's parsed output and per-call metadata for the
/// read-only inspector, a failed one's reason, and null for every other kind.
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewPromptExecutionApiTests(AntiphonWebAppFactory factory)
{
    [Test]
    public async Task A_prompt_execution_carries_its_parsed_fields_and_call_metadata_and_other_kinds_carry_none()
    {
        var answered = new PromptOutput(
            new Dictionary<string, string> { ["headline"] = "Tighten the cache key", ["risk"] = "low" },
            [
                new PromptAttempt("primary", "Malformed", "gpt-5.6-luna", 120, 30, 0.002m, "metered", 900),
                new PromptAttempt("fallback", "Ok", "claude-sonnet-5-5", 140, 40, 0.004m, "metered", 1500),
            ]);
        var failed = new PromptOutput(null, [new PromptAttempt("primary", "Timeout", null, 0, 0, 0m, "none", 30000)]);
        var now = DateTime.UtcNow;
        var run = new ReviewRun
        {
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = now },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = now,
            UpdatedAt = now,
            Nodes =
            [
                Execution("intake", 1, ReviewNodeKind.Code, ReviewNodeStatus.Succeeded, "{\"values\":{\"a\":\"b\"}}", "intake"),
                Execution("compose", 1, ReviewNodeKind.Prompt, ReviewNodeStatus.Succeeded, ReviewWalk.ToJson(answered),
                    "Prompt answered 2 field(s) via fallback"),
                Execution("compose", 2, ReviewNodeKind.Prompt, ReviewNodeStatus.FailedContinued, ReviewWalk.ToJson(failed),
                    "Failed, continued (onFailure: continue): Prompt chain 'fast' failed (Exhausted): primary timeout\nContinued without this step.\nwarning: x"),
                Execution("compose", 3, ReviewNodeKind.Prompt, ReviewNodeStatus.Succeeded, null, "legacy row"),
            ],
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.Add(run);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/api/review-runs/{run.Id}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var nodes = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nodes").EnumerateArray().ToList();
        JsonElement Prompt(string nodeId, int iteration)
        {
            var node = nodes.Single(n => n.GetProperty("nodeId").GetString() == nodeId && n.GetProperty("iteration").GetInt32() == iteration);
            node.TryGetProperty("prompt", out var prompt).ShouldBeTrue($"{nodeId} it{iteration} carries the prompt field");
            return prompt;
        }

        var ok = Prompt("compose", 1);
        ok.ValueKind.ShouldBe(JsonValueKind.Object);
        ok.GetProperty("fields").EnumerateArray().Select(f => $"{f.GetProperty("key").GetString()}={f.GetProperty("value").GetString()}")
            .ShouldBe(["headline=Tighten the cache key", "risk=low"]);
        ok.GetProperty("failureReason").ValueKind.ShouldBe(JsonValueKind.Null);
        var calls = ok.GetProperty("attempts").EnumerateArray().ToList();
        calls.Select(c => $"{c.GetProperty("provider").GetString()}/{c.GetProperty("model").GetString()}/{c.GetProperty("outcome").GetString()}")
            .ShouldBe(["primary/gpt-5.6-luna/Malformed", "fallback/claude-sonnet-5-5/Ok"]);
        calls[1].GetProperty("inputTokens").GetInt64().ShouldBe(140);
        calls[1].GetProperty("outputTokens").GetInt64().ShouldBe(40);
        calls[1].GetProperty("costUsd").GetDecimal().ShouldBe(0.004m);
        calls[1].GetProperty("latencyMs").GetInt64().ShouldBe(1500);

        var continued = Prompt("compose", 2);
        continued.GetProperty("fields").ValueKind.ShouldBe(JsonValueKind.Null);
        continued.GetProperty("failureReason").GetString().ShouldBe("Prompt chain 'fast' failed (Exhausted): primary timeout");
        continued.GetProperty("attempts").EnumerateArray().Single().GetProperty("outcome").GetString().ShouldBe("Timeout");

        Prompt("compose", 3).ValueKind.ShouldBe(JsonValueKind.Null, "a row with no stored output reads null");
        Prompt("intake", 1).ValueKind.ShouldBe(JsonValueKind.Null, "other kinds read null");
    }

    private static ReviewNodeExecution Execution(string nodeId, int iteration, ReviewNodeKind kind, ReviewNodeStatus status,
        string? outputJson, string summary) => new()
    {
        NodeId = nodeId, Iteration = iteration, Sequence = iteration, Kind = kind, Status = status, OutputJson = outputJson, Summary = summary,
    };
}
