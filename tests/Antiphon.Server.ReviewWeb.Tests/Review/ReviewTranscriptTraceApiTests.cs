using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.TranscriptTrace;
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

/// <summary>
/// GitHub #147: the transcript trace routes against the real host and Postgres: an execution's retained attempts
/// (<c>GET /api/review-runs/{id}/executions/{executionId}/trace</c>, over a file artifact store in this test's own temporary
/// directory), the run trace's opt-in content, and a session's transcript (<c>GET /api/sessions/{id}/transcript/trace</c>).
/// Content is off by default and redacted when on. The repository read scope is covered in
/// <c>ReviewSignInApiTests.Transcript_trace_routes_mask_another_repositorys_runs_and_sessions</c>.
/// </summary>
[Category("Integration")]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerClass)]
public sealed class ReviewTranscriptTraceApiTests(AntiphonWebAppFactory factory)
{
    private static readonly string Pat = "ghp_" + new string('e', 36);

    [Test]
    public async Task Execution_trace_exports_retained_attempts_and_adds_content_only_on_request()
    {
        var root = Directory.CreateTempSubdirectory("review-transcript-trace-");
        try
        {
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.PostConfigure<ReviewArtifactSettings>(settings =>
                {
                    settings.Store = "File";
                    settings.Path = root.FullName;
                    settings.Prune.Enabled = false;
                })));
            var start = DateTime.UtcNow.AddMinutes(-10);
            var (run, reviewer) = OneShotRun(start);
            var other = OneShotRun(start).Run;
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReviewRuns.AddRange(run, other);
                await db.SaveChangesAsync();
            }
            var store = host.Services.GetRequiredService<IReviewArtifactStore>();
            var location = ReviewArtifactLocation.For(run, reviewer);
            await store.WriteAsync(location, 1, ReviewExecutionArtifactReadService.Input, $"Review this pack {Pat}", default);
            await store.WriteAsync(location, 1, ReviewExecutionArtifactReadService.Output, ReviewExecutionTraceBuilderTests.OutputHeader($"auth {Pat}"), default);
            await store.WriteAsync(location, 1, ReviewArtifactParts.Transcript,
                ReviewExecutionTraceBuilderTests.SnapshotTranscript(start.AddMinutes(1)), default);

            using var client = host.CreateClient();
            var url = $"/api/review-runs/{run.Id}/executions/{reviewer.Id}/trace";
            using (var plain = await client.GetAsync(url))
            {
                plain.StatusCode.ShouldBe(HttpStatusCode.OK);
                plain.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
                plain.Headers.CacheControl!.NoStore.ShouldBeTrue();
                var body = await plain.Content.ReadAsStringAsync();
                var spans = Spans(body);
                spans.ShouldAllBe(s => s.TraceId == run.Id.ToString("N"));
                var node = spans[0];
                node.SpanId.ShouldBe(ReviewTraceIds.Node(run.Id, reviewer.Id));
                node.Parent.ShouldBeNull();
                var attempt = spans.Single(s => s.Parent == node.SpanId);
                attempt.Name.ShouldBe("invoke_agent claude");
                attempt.Attributes["antiphon.exit_code"].ShouldBe("0");
                attempt.Attributes["antiphon.transcript.status"].ShouldBe("final");
                spans.Where(s => s.Parent == attempt.SpanId).Select(s => s.Name).ShouldBe(
                    ["chat claude-sonnet-4", "execute_tool Read", "chat claude-sonnet-4", "execute_tool Task", "chat claude-sonnet-4"]);
                spans.SelectMany(s => s.Attributes.Keys).ShouldNotContain(TranscriptTraceKeys.InputValue);
                spans.SelectMany(s => s.Attributes.Keys).ShouldNotContain(TranscriptTraceKeys.OutputValue);
                body.ShouldNotContain("Review this pack", Case.Sensitive, "content is off by default");
                body.ShouldNotContain("auth ", Case.Sensitive);
            }

            using (var withContent = await client.GetAsync($"{url}?content=true"))
            {
                withContent.StatusCode.ShouldBe(HttpStatusCode.OK);
                var body = await withContent.Content.ReadAsStringAsync();
                body.ShouldNotContain(Pat);
                var attempt = Spans(body).Single(s => s.Name == "invoke_agent claude");
                attempt.Attributes[TranscriptTraceKeys.InputValue].ShouldBe("Review this pack ghp_***");
                attempt.Attributes[TranscriptTraceKeys.Stderr].ShouldBe("auth ghp_***");
                attempt.Attributes[TranscriptTraceKeys.OutputValue].ShouldBe("{\"findings\":[]}");
            }

            using (var jsonl = await client.GetAsync($"{url}?format=jsonl&attempt=1&part=transcript"))
            {
                jsonl.StatusCode.ShouldBe(HttpStatusCode.OK);
                jsonl.Content.Headers.ContentType!.MediaType.ShouldBe("application/x-ndjson");
                (await jsonl.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBeGreaterThan(5);
            }

            (await client.GetAsync($"{url}?attempt=0")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await client.GetAsync($"{url}?part=pack")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await client.GetAsync($"{url}?format=xml")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await client.GetAsync($"{url}?content=maybe")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.GetAsync($"/api/review-runs/{other.Id}/executions/{reviewer.Id}/trace")).StatusCode
                .ShouldBe(HttpStatusCode.NotFound, "an execution id paired with another run's id is not found");
            (await client.GetAsync($"/api/review-runs/{run.Id}/executions/{Guid.NewGuid()}/trace")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            using (var runTrace = await client.GetAsync($"/api/review-runs/{run.Id}/trace?sessions=true&content=true"))
            {
                runTrace.StatusCode.ShouldBe(HttpStatusCode.OK);
                var spans = Spans(await runTrace.Content.ReadAsStringAsync());
                var agent = spans.Single(s => s.SpanId == ReviewTraceIds.Node(run.Id, reviewer.Id));
                var attempt = spans.Single(s => s.Parent == agent.SpanId);
                attempt.Name.ShouldBe("invoke_agent claude", "sessions=true nests a one-shot reviewer's retained transcript");
                attempt.Attributes[TranscriptTraceKeys.InputValue].ShouldBe("Review this pack ghp_***");
            }
        }
        finally
        {
            // Only this test's own temporary directory.
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Run_trace_content_flag_exports_session_text_redacted()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var runId = Guid.NewGuid();
        var reviewer = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = runId, NodeId = "reviewer", Iteration = 1, Sequence = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, ItemKey = "security", Provider = "delegate-claudecode", Model = "claude-opus",
            Transport = ReviewTransport.Seat, StartedAt = start.AddMinutes(1), CompletedAt = start.AddMinutes(5),
            OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 1)),
        };
        var run = new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/trace-content", CreatedAt = start },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = start,
            UpdatedAt = start.AddMinutes(6),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "manual", StartedAt = start }],
            Nodes = [reviewer],
        };
        var session = NewSession(start);
        var taskId = ReviewPackTaskIdentity.ForAttempt(runId, 1, "security", reviewer.Id, 1);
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
            db.TranscriptEntries.AddRange(SessionRows(session.Id, start));
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var url = $"/api/review-runs/{runId}/trace?sessions=true";
        var plain = await client.GetStringAsync(url);
        plain.ShouldNotContain("review the change", Case.Sensitive, "content stays off without the flag");
        plain.ShouldNotContain("class A {}");

        var body = await client.GetStringAsync($"{url}&content=true");
        body.ShouldNotContain(Pat);
        var spans = Spans(body);
        var tool = spans.Single(s => s.Name == "execute_tool Read");
        tool.Attributes[TranscriptTraceKeys.OutputValue].ShouldBe("class A {}");
        tool.Attributes[TranscriptTraceKeys.InputValue].ShouldContain("ghp_***");
        var chat = spans.First(s => s.Name == "chat claude-opus-4");
        chat.Attributes[TranscriptTraceKeys.InputValue].ShouldBe("review the change");

        (await client.GetAsync($"{url}&content=maybe")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Session_transcript_trace_maps_the_stored_rows_and_adds_text_only_on_request()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var session = NewSession(start);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AgentSessions.Add(session);
            db.TranscriptEntries.AddRange(SessionRows(session.Id, start));
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var url = $"/api/sessions/{session.Id}/transcript/trace";
        using (var plain = await client.GetAsync(url))
        {
            plain.StatusCode.ShouldBe(HttpStatusCode.OK);
            plain.Headers.CacheControl!.NoStore.ShouldBeTrue();
            var body = await plain.Content.ReadAsStringAsync();
            var spans = Spans(body);
            spans.ShouldAllBe(s => s.TraceId == session.Id.ToString("N"));
            var root = spans[0];
            root.Name.ShouldBe("invoke_agent reviewer");
            root.Parent.ShouldBeNull();
            root.Attributes["gen_ai.provider.name"].ShouldBe("anthropic");
            spans.Where(s => s.Parent == root.SpanId).Select(s => s.Name)
                .ShouldBe(["chat claude-opus-4", "execute_tool Read", "chat claude-opus-4"]);
            body.ShouldNotContain("review the change", Case.Sensitive, "content is off by default");
            body.ShouldNotContain("class A {}");
        }

        var withContent = Spans(await client.GetStringAsync($"{url}?content=true"));
        withContent.Single(s => s.Name == "execute_tool Read").Attributes[TranscriptTraceKeys.OutputValue].ShouldBe("class A {}");
        withContent[0].Attributes["antiphon.usage.input_tokens"].ShouldBe("1100");

        using (var jsonl = await client.GetAsync($"{url}?format=jsonl"))
            jsonl.Content.Headers.ContentType!.MediaType.ShouldBe("application/x-ndjson");
        (await client.GetAsync($"{url}?format=xml")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await client.GetAsync($"/api/sessions/{Guid.NewGuid()}/transcript/trace")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// CARD-2940: ?last= and ?before= read a page, redacted like the whole answer, which itself does not name hasEarlier.
    /// mutation: no Mask for a page. red: the token.
    /// </summary>
    [Test]
    public async Task Session_transcript_gives_a_page_of_its_newest_lines_on_request()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var session = NewSession(start);
        var rows = SessionRows(session.Id, start).OrderBy(row => row.Sequence).ToArray();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AgentSessions.Add(session);
            db.TranscriptEntries.AddRange(rows);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var url = $"/api/sessions/{session.Id}/transcript";
        var all = await client.GetStringAsync(url);
        all.ShouldNotContain("hasEarlier");
        var page = await client.GetStringAsync($"{url}?last={rows.Length - 1}");
        page.ShouldContain("\"hasEarlier\":true");
        page.ShouldNotContain(Pat);
        page.ShouldContain("ghp_***");
        page.ShouldContain($"\"lastSequence\":{rows[^1].Sequence}");
        var older = await client.GetStringAsync($"{url}?before={rows[1].Sequence}");
        older.ShouldContain($"\"sequence\":{rows[0].Sequence}");
        older.ShouldNotContain($"\"sequence\":{rows[1].Sequence}");

        // Past the end the answer gives the highest stored number: lower than the one asked for means the session was numbered anew.
        (await client.GetStringAsync($"{url}?since=500")).ShouldEndWith($"\"entries\":[],\"lastSequence\":{rows[^1].Sequence}}}");
        (await client.GetStringAsync($"{url}?since={rows[^1].Sequence}")).ShouldEndWith($"\"lastSequence\":{rows[^1].Sequence}}}");

        foreach (var wrong in new[] { "?last=0", "?last=5001", "?last=5&since=1" })
            (await client.GetAsync(url + wrong)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, wrong);
        (await client.GetAsync($"/api/sessions/{Guid.NewGuid()}/transcript?last=5")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static (ReviewRun Run, ReviewNodeExecution Reviewer) OneShotRun(DateTime start)
    {
        var runId = Guid.NewGuid();
        var reviewer = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = runId, NodeId = "reviewer", Iteration = 1, Sequence = 1, Kind = ReviewNodeKind.Agent,
            Status = ReviewNodeStatus.Succeeded, ItemKey = "security", Provider = "claude-cli", Model = "claude-sonnet-4",
            Transport = ReviewTransport.OneShot, InputTokens = 47, OutputTokens = 15, CostUsd = 0.0123m,
            StartedAt = start, CompletedAt = start.AddMinutes(2),
        };
        var run = new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/transcript-trace", CreatedAt = start },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = start,
            UpdatedAt = start.AddMinutes(3),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "manual", StartedAt = start }],
            Nodes = [reviewer],
        };
        return (run, reviewer);
    }

    /// <summary>
    /// A stopped session as a real one is stored. <c>LastSeenAt</c> must be set: left at its default (year 1) the row
    /// is a 90-day-stale terminal session, and the host's startup retention sweep (<c>DataRetentionHostedService</c>,
    /// which every boot of this factory, including the first test's <c>WithWebHostBuilder</c> host, runs against the
    /// same cloned database) deletes it, and the route then answers 404.
    /// </summary>
    private static AgentSession NewSession(DateTime start) => new()
    {
        Id = Guid.NewGuid(), DefinitionName = "reviewer", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Stopped,
        CreatedAt = start, StartedAt = start, Cwd = Path.GetTempPath(), EndedAt = start.AddMinutes(5),
        LastSeenAt = start.AddMinutes(5),
    };

    private static List<TranscriptEntry> SessionRows(Guid sessionId, DateTime start)
    {
        TranscriptEntry Row(long sequence, string kind, double minute) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind,
            Timestamp = start.AddMinutes(minute), CreatedAt = start.AddMinutes(minute),
        };
        var prompt = Row(1, TranscriptKinds.UserPrompt, 2.1);
        prompt.Text = "review the change";
        var call = Row(2, TranscriptKinds.ToolCall, 2.2);
        call.ApiCallId = "msg_1";
        call.ToolName = "Read";
        call.ToolUseId = "toolu_1";
        call.ToolInput = $$"""{"file_path":"a.cs","note":"{{Pat}}"}""";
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
        return [prompt, call, result, end];
    }

    private sealed record OtlpSpan(string TraceId, string SpanId, string? Parent, string Name, Dictionary<string, string> Attributes);

    /// <summary>The spans of an OTLP/JSON body, with every attribute value as text (an int as its decimal string).</summary>
    private static List<OtlpSpan> Spans(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans").EnumerateArray()
            .Select(span => new OtlpSpan(
                span.GetProperty("traceId").GetString()!,
                span.GetProperty("spanId").GetString()!,
                span.TryGetProperty("parentSpanId", out var parent) ? parent.GetString() : null,
                span.GetProperty("name").GetString()!,
                span.GetProperty("attributes").EnumerateArray()
                    .GroupBy(a => a.GetProperty("key").GetString()!)
                    .ToDictionary(g => g.Key, g =>
                    {
                        var value = g.First().GetProperty("value").EnumerateObject().First();
                        return value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : value.Value.GetRawText();
                    })))
            .ToList();
    }
}
