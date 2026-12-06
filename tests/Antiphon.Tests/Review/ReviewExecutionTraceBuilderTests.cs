using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Review.ReviewCliProfileTests;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #147: a one-shot reviewer execution's retained attempt (output header, snapshot header, stream-json transcript)
/// as a trace rooted at the execution's own run-trace span: the attempt span carries the header, the transcript nests
/// under it, usage is counted once, and content (prompt, answer, stderr) appears only when requested, redacted.
/// </summary>
[Category("Unit")]
public sealed class ReviewExecutionTraceBuilderTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly string Pat = "ghp_" + new string('d', 36);

    internal static string OutputHeader(string stderr = "warning: slow") =>
        "Provider: claude-cli\nTransport: OneShot\nModel: claude-sonnet-4\nCLI: claude 2.1.0\nDuration: 9000 ms\n"
        + "Exit code: 0\nTokens: 47 in, 15 out\nReported cost USD: 0.0123\nStatus: completed\nError: \n\n"
        + $"Stderr:\n{stderr}\n\nParsed answer:\n{{\"findings\":[]}}";

    internal static string SnapshotTranscript(DateTime capturedAt) =>
        "{\"type\":\"antiphon_transcript_snapshot\",\"status\":\"final\",\"final\":true,\"capturedAt\":\""
        + capturedAt.ToString("O") + "\",\"eventOffset\":9,\"truncated\":false,\"sessionId\":\"s-2\"}\n"
        + TranscriptTraceAdapterTests.StreamJson;

    [Test]
    public void One_shot_attempt_nests_its_stream_under_an_attempt_span_with_the_output_header()
    {
        var (run, node) = SampleRun();
        var attempts = new[]
        {
            new ReviewRetainedAttempt(1, $"Review this pack {Pat}", OutputHeader(),
                [new ReviewRetainedTranscript(ReviewArtifactParts.Transcript, SnapshotTranscript(T0.AddSeconds(10)))]),
        };
        var now = T0.AddMinutes(5);
        var trace = ReviewTraceMapper.Map(run, now);

        var spans = ReviewExecutionTraceBuilder.Build(trace, node, attempts, now, ReviewTraceProviderCatalog.Empty, TranscriptTraceOptions.Off);
        var root = spans[0];
        root.SpanId.ShouldBe(ReviewTraceIds.Node(run.Id, node.Id), "the root is the execution's own span in the run trace");
        root.ParentSpanId.ShouldBeNull();
        root.Name.ShouldBe("invoke_agent security");
        TranscriptTraceAdapterTests.Attr(root, "gen_ai.usage.input_tokens").ShouldBeNull("the attempt's calls carry the usage");
        TranscriptTraceAdapterTests.Attr(root, "gen_ai.usage.cost").ShouldBeNull("the attempt carries the cost");
        TranscriptTraceAdapterTests.Attr(root, "antiphon.usage.input_tokens").ShouldBe(47L);

        var attempt = TranscriptTraceAdapterTests.Children(spans, root).Single();
        attempt.Name.ShouldBe("invoke_agent claude");
        attempt.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.attempt").ShouldBe(1L);
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.transport").ShouldBe("OneShot");
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.cli.version").ShouldBe("2.1.0");
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.exit_code").ShouldBe(0L);
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.duration_ms").ShouldBe(9000L);
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.call.status").ShouldBe("completed");
        TranscriptTraceAdapterTests.Attr(attempt, "gen_ai.provider.name").ShouldBe("anthropic");
        TranscriptTraceAdapterTests.Attr(attempt, "gen_ai.system").ShouldBe("anthropic");
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.provider.alias").ShouldBe("claude-cli");
        TranscriptTraceAdapterTests.Attr(attempt, "gen_ai.usage.cost").ShouldBe(0.0123);
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.transcript.status").ShouldBe("final");
        TranscriptTraceAdapterTests.Attr(attempt, "antiphon.transcript.format").ShouldBe("claude-stream-json");
        TranscriptTraceAdapterTests.Attr(attempt, "gen_ai.conversation.id").ShouldBe("s-2");
        attempt.Start.ShouldBe(T0.AddSeconds(1), "capturedAt minus the header's duration");
        attempt.End.ShouldBe(T0.AddSeconds(10));
        TranscriptTraceAdapterTests.Children(spans, attempt).Select(s => s.Name).ShouldBe(
            ["chat claude-sonnet-4", "execute_tool Read", "chat claude-sonnet-4", "execute_tool Task", "chat claude-sonnet-4"]);

        var keys = spans.SelectMany(s => s.Attributes).Select(a => a.Key).ToHashSet();
        foreach (var key in TranscriptTraceKeys.Content)
            keys.ShouldNotContain(key, "content is off by default");
    }

    [Test]
    public async Task Retained_Codex_attempts_export_their_own_estimate_and_basis()
    {
        var (run, node) = SampleRun();
        node.CostUsd = 0.016761m;
        var location = ReviewArtifactLocation.For(run, node);
        const string model = "gpt-6.2-sol";
        string[] usage =
        [
            """{"input_tokens":17343,"cached_input_tokens":14208,"output_tokens":6}""",
            """{"input_tokens":1200,"cached_input_tokens":200,"output_tokens":60}""",
        ];
        var root = Directory.CreateTempSubdirectory("antiphon-c2297-trace-");
        try
        {
            var store = new FileReviewArtifactStore(Options.Create(new ReviewArtifactSettings { Path = root.FullName }),
                TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
            var invocation = 0;
            var cli = new RecordingCli(async request =>
            {
                var jsonl = CodexAnswer("fixture answer", usage[invocation++]);
                foreach (var line in jsonl.Split('\n'))
                    await request.CaptureEventLineAsync.ShouldNotBeNull()(line);
                return ParseCodex(request, jsonl);
            });
            await using var runner = new CliReviewAgentRunner(cli, new RecordingCheckout(), CodexSettings(model, model),
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root.FullName, store);
            var attempts = new List<ReviewRetainedAttempt>();
            for (var attempt = 1; attempt <= usage.Length; attempt++)
            {
                var request = new ReviewAgentRequest(run.Id, 1, 1, "security", "Fixture pack", "hash", [],
                    "acme/widgets", 57, new string('a', 40), attempt, CliProfile: "codex", ArtifactLocation: location);
                var started = await runner.RunAsync(request, CancellationToken.None);
                await runner.Completion(started.Handle.ShouldNotBeNull()).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6));
                var output = await store.ReadAsync(location, attempt, "output", CancellationToken.None);
                var stream = await store.ReadAsync(location, attempt, ReviewArtifactParts.Transcript, CancellationToken.None);
                attempts.Add(new ReviewRetainedAttempt(attempt, null, output.ShouldNotBeNull(),
                    [new ReviewRetainedTranscript(ReviewArtifactParts.Transcript, stream.ShouldNotBeNull())]));
            }

            var now = T0.AddMinutes(5);
            var spans = ReviewExecutionTraceBuilder.Build(ReviewTraceMapper.Map(run, now), node, attempts, now,
                ReviewTraceProviderCatalog.Empty, TranscriptTraceOptions.Off);
            var calls = TranscriptTraceAdapterTests.Children(spans, spans[0]);
            calls.Select(span => TranscriptTraceAdapterTests.Attr(span, "gen_ai.usage.cost")).ShouldBe([0.013581, 0.003180]);
            calls.Select(span => TranscriptTraceAdapterTests.Attr(span, "antiphon.cost_usd")).ShouldBe([0.013581, 0.003180]);
            calls.Select(span => TranscriptTraceAdapterTests.Attr(span, "antiphon.cost_basis")).ShouldBe(["api-equivalent", "api-equivalent"]);
            attempts.Select(attempt => attempt.Output).ShouldAllBe(output => !output!.Contains("Reported cost USD", StringComparison.Ordinal));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Empty_rate_table_attempt_reads_like_the_historical_header_with_an_explicit_basis()
    {
        var (run, node) = SampleRun();
        var location = ReviewArtifactLocation.For(run, node);
        const string answer = "Fixture answer.\nSecond line.";
        const string model = "gpt-6.2-sol";
        var historical = OneShotOutputHeader.Parse(
            "Provider: codex-cli\nTransport: OneShot\nModel: gpt-6.2-sol\nCLI: codex 0.172.0\nDuration: 1 ms\n"
            + "Exit code: 0\nTokens: 17343 in, 6 out\nReported cost USD: 0\nStatus: completed\nError: \n\n"
            + $"Stderr:\n\n\nParsed answer:\n{answer}").ShouldNotBeNull();

        var root = Directory.CreateTempSubdirectory("antiphon-c2297-unpriced-trace-");
        try
        {
            var store = new FileReviewArtifactStore(Options.Create(new ReviewArtifactSettings { Path = root.FullName }),
                TimeProvider.System, NullLogger<FileReviewArtifactStore>.Instance);
            var settings = Options.Create(new ReviewAgentSettings
            {
                Cli = { Profiles = { ["codex"] = new() { DefaultModel = model } } },
            });
            var cli = new RecordingCli(request => Task.FromResult(ParseCodex(request, CodexAnswer(answer,
                """{"input_tokens":17343,"cached_input_tokens":14208,"output_tokens":6}"""))));
            await using var runner = new CliReviewAgentRunner(cli, new RecordingCheckout(), settings,
                TimeProvider.System, NullLogger<CliReviewAgentRunner>.Instance, root.FullName, store);
            var request = new ReviewAgentRequest(run.Id, 1, 1, "security", "Fixture pack", "hash", [],
                "acme/widgets", 57, new string('a', 40), 1, CliProfile: "codex", ArtifactLocation: location);
            var started = await runner.RunAsync(request, CancellationToken.None);
            await runner.Completion(started.Handle.ShouldNotBeNull()).ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(6));
            var output = (await store.ReadAsync(location, 1, "output", CancellationToken.None)).ShouldNotBeNull();
            output.ShouldContain("Recorded cost USD: 0\nCost basis: unpriced");
            var current = OneShotOutputHeader.Parse(output).ShouldNotBeNull();
            (historical.HasHeader, current.HasHeader).ShouldBe((true, true));
            (historical.CostUsd, current.CostUsd).ShouldBe((0d, 0d));
            (historical.CostBasis, current.CostBasis).ShouldBe((null, "unpriced"));
            (historical.Answer, current.Answer).ShouldBe((answer, answer));
            (current.Model, current.InputTokens, current.OutputTokens).ShouldBe((model, 17343L, 6L));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void Content_on_adds_the_redacted_prompt_answer_and_stderr()
    {
        var (run, node) = SampleRun();
        var attempts = new[]
        {
            new ReviewRetainedAttempt(1, $"Review this pack {Pat}", OutputHeader($"auth {Pat}"),
                [new ReviewRetainedTranscript(ReviewArtifactParts.Transcript, SnapshotTranscript(T0.AddSeconds(10)))]),
        };
        var now = T0.AddMinutes(5);
        var spans = ReviewExecutionTraceBuilder.Build(ReviewTraceMapper.Map(run, now), node, attempts, now, ReviewTraceProviderCatalog.Empty,
            TranscriptTraceOptions.On);

        var attempt = spans.Single(s => s.Name == "invoke_agent claude");
        TranscriptTraceAdapterTests.Attr(attempt, TranscriptTraceKeys.InputValue).ShouldBe("Review this pack ghp_***");
        TranscriptTraceAdapterTests.Attr(attempt, TranscriptTraceKeys.OutputValue).ShouldBe("{\"findings\":[]}");
        TranscriptTraceAdapterTests.Attr(attempt, TranscriptTraceKeys.Stderr).ShouldBe("auth ghp_***");
        spans.SelectMany(s => s.Attributes).Where(a => a.Value is string).Select(a => (string)a.Value)
            .ShouldAllBe(value => !value.Contains(Pat));
    }

    [Test]
    public void A_decision_call_without_a_transcript_is_a_chat_span_and_a_failed_attempt_is_an_error()
    {
        var (run, node) = SampleRun();
        node.Kind = ReviewNodeKind.Decision;
        node.ItemKey = null;
        node.NodeId = "categorise";
        node.Transport = ReviewTransport.Http;
        var attempts = new[]
        {
            new ReviewRetainedAttempt(1, null,
                "{\"kind\":\"decision\",\"provider\":\"openrouter\",\"transport\":\"Http\",\"model\":\"m-1\",\"durationMs\":800,\"HttpStatus\":500}"
                + "\n\nHTTP body\n{\"error\":\"boom\"}\n\nError\nprovider failed", []),
            new ReviewRetainedAttempt(2, null,
                "{\"kind\":\"decision\",\"provider\":\"openrouter\",\"transport\":\"Http\",\"model\":\"m-1\",\"durationMs\":600,\"HttpStatus\":200}"
                + "\n\nParsed result\n{\"answer\":\"yes\"}", []),
        };
        var now = T0.AddMinutes(5);
        var spans = ReviewExecutionTraceBuilder.Build(ReviewTraceMapper.Map(run, now), node, attempts, now, ReviewTraceProviderCatalog.Empty,
            TranscriptTraceOptions.Off);

        var root = spans[0];
        var calls = TranscriptTraceAdapterTests.Children(spans, root);
        calls.Select(s => s.Name).ShouldBe(["chat m-1", "chat m-1"]);
        calls.ShouldAllBe(s => s.Kind == ReviewTraceMapper.KindClient);
        calls[0].StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        TranscriptTraceAdapterTests.Attr(calls[0], "http.response.status_code").ShouldBe(500L);
        calls[1].StatusCode.ShouldBe(ReviewTraceMapper.StatusUnset);
        TranscriptTraceAdapterTests.Attr(root, TranscriptTraceKeys.DescendantErrors).ShouldBe(1L);
    }

    private static (ReviewRun Run, ReviewNodeExecution Node) SampleRun()
    {
        var runId = Guid.NewGuid();
        var node = new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), RunId = runId, NodeId = "reviewer", ItemKey = "security", Iteration = 1, Sequence = 1,
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Succeeded, Transport = ReviewTransport.OneShot, Provider = "claude-cli",
            Model = "claude-sonnet-4", InputTokens = 47, OutputTokens = 15, CostUsd = 0.0123m, StartedAt = T0, CompletedAt = T0.AddSeconds(12),
        };
        var run = new ReviewRun
        {
            Id = runId,
            Subject = new ReviewSubject { Host = ReviewHost.Local, Repo = "acme/widgets", CreatedAt = T0 },
            Status = ReviewRunStatus.Closed,
            Stage = ReviewStage.Done,
            StartedAt = T0,
            UpdatedAt = T0.AddMinutes(1),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "manual", StartedAt = T0 }],
            Nodes = [node],
        };
        return (run, node);
    }
}
