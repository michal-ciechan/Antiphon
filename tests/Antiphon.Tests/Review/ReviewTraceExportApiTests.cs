using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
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

    [Test]
    public async Task Sessions_flag_adds_the_reviewer_task_session_as_chat_and_tool_spans()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var runId = Guid.NewGuid();
        var fanOut = Execution(runId, "review", ReviewNodeKind.FanOut, 1, start);
        var reviewer = Execution(runId, "reviewer", ReviewNodeKind.Agent, 2, start, "security");
        reviewer.Provider = "delegate-claudecode";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1200;
        reviewer.OutputTokens = 300;
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 1));
        var run = new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/sessions", CreatedAt = start },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = start,
            UpdatedAt = start.AddMinutes(5),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "manual", StartedAt = start }],
            Nodes = [fanOut, reviewer],
        };
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "reviewer", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Stopped,
            CreatedAt = start, StartedAt = start, Cwd = Path.GetTempPath(),
        };
        var taskId = ReviewPackTaskIdentity.ForAttempt(runId, 1, "security", reviewer.Id, 1);
        TranscriptEntry Row(long sequence, string kind, double minute) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Kind = kind,
            Timestamp = start.AddMinutes(minute), CreatedAt = start.AddMinutes(minute),
        };
        var prompt = Row(1, TranscriptKinds.UserPrompt, 2.1);
        prompt.Text = "review the change";
        var call = Row(2, TranscriptKinds.ToolCall, 2.2);
        call.ApiCallId = "msg_1";
        call.ToolName = "Read";
        call.ToolUseId = "toolu_1";
        call.ToolInput = """{"file_path":"a.cs"}""";
        call.InputTokens = 500;
        call.OutputTokens = 40;
        call.Model = "claude-opus-4";
        var result = Row(3, TranscriptKinds.ToolResult, 2.5);
        result.ToolUseId = "toolu_1";
        result.Text = "class A {}";
        result.ToolIsError = false;
        var end = Row(4, TranscriptKinds.TurnEnd, 3);
        end.ApiCallId = "msg_2";
        end.StopReason = "end_turn";
        end.InputTokens = 600;
        end.OutputTokens = 80;
        end.Model = "claude-opus-4";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewRuns.Add(run);
            db.AgentSessions.Add(session);
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, Goal = "review", Title = "Security review", Result = "clean",
                Role = AgentTaskRole.Review, Status = AgentTaskStatus.Succeeded, WorkingDirectory = Path.GetTempPath(),
                CreatedAt = start.AddMinutes(2), DispatchedAt = start.AddMinutes(2), CompletedAt = start.AddMinutes(4),
                ReviewerRunId = runId, ReviewerNodeId = reviewer.Id, ReviewerAttempt = 1, AgentSessionId = session.Id,
            });
            db.TranscriptEntries.AddRange(prompt, call, result, end);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        using (var plain = await client.GetAsync($"/api/review-runs/{runId}/trace?format=jsonl"))
        {
            plain.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await plain.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(5,
                "without the flag the export is unchanged");
        }

        using (var otlp = await client.GetAsync($"/api/review-runs/{runId}/trace?sessions=true"))
        {
            otlp.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await otlp.Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            var spans = document.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans")
                .EnumerateArray().ToList();
            var agentId = spans.Single(s => s.GetProperty("name").GetString() == "invoke_agent security").GetProperty("spanId").GetString();
            spans.Where(s => s.TryGetProperty("parentSpanId", out var parent) && parent.GetString() == agentId)
                .Select(s => s.GetProperty("name").GetString()).ShouldBe(["chat claude-opus-4", "execute_tool Read", "chat claude-opus-4"]);
            body.ShouldNotContain("review the change", Case.Sensitive, "prompt text is never exported");
            body.ShouldNotContain("class A {}", Case.Sensitive, "tool result text is never exported");
        }

        using (var bad = await client.GetAsync($"/api/review-runs/{runId}/trace?sessions=maybe"))
            bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Review_me_carries_the_trace_viewer_template_only_when_it_is_set()
    {
        // GitHub #124: the Trace tab reads Review:Trace:ViewerUrl from GET /api/review-me, placeholder unfilled.
        using (var client = factory.CreateClient())
        {
            using var me = await client.GetAsync("/api/review-me");
            me.StatusCode.ShouldBe(HttpStatusCode.OK);
            using var body = JsonDocument.Parse(await me.Content.ReadAsStringAsync());
            (body.RootElement.TryGetProperty("traceViewerUrl", out var unset) && unset.ValueKind != JsonValueKind.Null)
                .ShouldBeFalse("no viewer is configured by default");
        }

        const string template = "https://phoenix.example/projects/review/traces/{traceId}";
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<ReviewTraceViewerSettings>(settings => settings.ViewerUrl = template)));
        using var configured = host.CreateClient();
        using var response = await configured.GetAsync("/api/review-me");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("traceViewerUrl").GetString().ShouldBe(template);
    }

    private static ReviewNodeExecution Execution(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, DateTime start,
        string? itemKey = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = itemKey, Summary = $"{nodeId} done",
        StartedAt = start.AddMinutes(sequence), CompletedAt = start.AddMinutes(sequence + 2),
    };
}
