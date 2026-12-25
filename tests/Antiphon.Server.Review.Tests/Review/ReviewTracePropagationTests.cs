using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #129: reviewer trace propagation. <c>TRACEPARENT</c> is W3C-shaped and names the same trace and
/// <c>invoke_agent</c> span the GitHub #112 export writes; Claude Code's own trace export is set only with
/// <c>CliTelemetry</c> and an endpoint, with content flags cleared unless <c>IncludeContent</c>; Codex gets
/// <c>TRACEPARENT</c> alone; off, the one-shot launch (argv and environment) and the delegate create request are exactly
/// what they were; and the settings validator refuses a bad endpoint. No process starts.
/// </summary>
[Category("Unit")]
public sealed class ReviewTracePropagationTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Regex W3cTraceParent = new("^00-[0-9a-f]{32}-[0-9a-f]{16}-01$", RegexOptions.CultureInvariant);
    private const string Endpoint = "http://collector:4318";

    [Test]
    public void Traceparent_is_a_sampled_w3c_version_00_value()
    {
        var value = ReviewTraceIds.TraceParent(Guid.NewGuid(), Guid.NewGuid());

        W3cTraceParent.IsMatch(value).ShouldBeTrue(value);
        value.Split('-')[1].ShouldNotBe(new string('0', 32));
        value.Split('-')[2].ShouldNotBe(new string('0', 16));
    }

    [Test]
    public void Traceparent_names_the_exported_trace_and_reviewer_invoke_agent_span()
    {
        var (run, fanOut, reviewer, prompt) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, T0.AddMinutes(30));
        var reviewerSpan = SpanOf(trace, reviewer);
        reviewerSpan.Name.ShouldBe("invoke_agent security");

        ReviewTraceIds.TraceParent(run.Id, reviewer.Id).ShouldBe($"00-{trace.TraceId}-{reviewerSpan.SpanId}-01");
        ReviewTracePropagation.ForReviewer(new ReviewTracePropagationSettings { Enabled = true }, run.Id, reviewer.Id, claudeCode: true)!
            [ReviewTracePropagation.TraceParent].ShouldBe($"00-{trace.TraceId}-{reviewerSpan.SpanId}-01");

        // The shared id function is the one the export uses for every level.
        ReviewTraceIds.TraceId(run.Id).ShouldBe(trace.TraceId);
        ReviewTraceIds.Run(run.Id).ShouldBe(trace.Spans[0].SpanId);
        ReviewTraceIds.Iteration(run.Id, 1).ShouldBe(trace.Spans.Single(s => s.Name == "iteration 1 (opened)").SpanId);
        ReviewTraceIds.Node(run.Id, fanOut.Id).ShouldBe(SpanOf(trace, fanOut).SpanId);
        ReviewTraceIds.Node(run.Id, reviewer.Id).ShouldBe(reviewerSpan.SpanId);
        var promptSpan = SpanOf(trace, prompt);
        trace.Spans.Where(s => s.ParentSpanId == promptSpan.SpanId).Select(s => s.SpanId)
            .ShouldBe([ReviewTraceIds.Call(run.Id, prompt.Id, 0), ReviewTraceIds.Call(run.Id, prompt.Id, 1)]);
    }

    [Test]
    public void Off_or_without_a_node_there_is_no_environment()
    {
        var runId = Guid.NewGuid();
        var node = Guid.NewGuid();
        var offButConfigured = new ReviewTracePropagationSettings { Enabled = false, OtlpEndpoint = Endpoint, CliTelemetry = true, IncludeContent = true };

        ReviewTracePropagation.ForReviewer(null, runId, node, claudeCode: true).ShouldBeNull();
        ReviewTracePropagation.ForReviewer(new ReviewTracePropagationSettings(), runId, node, claudeCode: true).ShouldBeNull();
        ReviewTracePropagation.ForReviewer(offButConfigured, runId, node, claudeCode: true).ShouldBeNull();
        ReviewTracePropagation.ForReviewer(new ReviewTracePropagationSettings { Enabled = true }, runId, null, claudeCode: true).ShouldBeNull();
        ReviewTracePropagation.ForDelegate(offButConfigured, runId, node, claudeCode: true).ShouldBeNull();
    }

    [Test]
    public void Enabled_without_cli_telemetry_sets_only_traceparent()
    {
        var runId = Guid.NewGuid();
        var node = Guid.NewGuid();
        var settings = new ReviewTracePropagationSettings { Enabled = true, OtlpEndpoint = Endpoint };

        var environment = ReviewTracePropagation.ForReviewer(settings, runId, node, claudeCode: true)!;

        environment.Keys.ShouldBe([ReviewTracePropagation.TraceParent]);
        environment[ReviewTracePropagation.TraceParent].ShouldBe(ReviewTraceIds.TraceParent(runId, node));
    }

    [Test]
    public void Cli_telemetry_points_claude_code_at_the_endpoint_with_content_cleared_unless_included()
    {
        var runId = Guid.NewGuid();
        var node = Guid.NewGuid();
        var settings = new ReviewTracePropagationSettings { Enabled = true, OtlpEndpoint = " " + Endpoint + " ", CliTelemetry = true };

        var environment = ReviewTracePropagation.ForReviewer(settings, runId, node, claudeCode: true)!;

        environment.Keys.Order(StringComparer.Ordinal)
            .ShouldBe(ReviewTracePropagation.ClaudeCodeTelemetryVariables.Append(ReviewTracePropagation.TraceParent).Order(StringComparer.Ordinal));
        environment["CLAUDE_CODE_ENABLE_TELEMETRY"].ShouldBe("1");
        environment["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA"].ShouldBe("1");
        environment["OTEL_TRACES_EXPORTER"].ShouldBe("otlp");
        environment["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe(Endpoint);
        environment["OTEL_EXPORTER_OTLP_PROTOCOL"].ShouldBe("http/json");
        environment["OTEL_EXPORTER_OTLP_HEADERS"].ShouldBeNull("an inherited collector credential is removed");
        environment["OTEL_EXPORTER_OTLP_LOGS_HEADERS"].ShouldBeNull("a per-signal credential is removed too");
        environment["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"].ShouldBeNull("a per-signal endpoint cannot redirect the export");
        environment["OTEL_METRICS_EXPORTER"].ShouldBe("none", "only traces are exported");
        environment["OTEL_LOGS_EXPORTER"].ShouldBe("none", "only traces are exported");
        environment["OTEL_LOG_USER_PROMPTS"].ShouldBeNull();
        environment["OTEL_LOG_TOOL_DETAILS"].ShouldBeNull();

        settings.IncludeContent = true;
        var withContent = ReviewTracePropagation.ForReviewer(settings, runId, node, claudeCode: true)!;
        withContent["OTEL_LOG_USER_PROMPTS"].ShouldBe("1");
        withContent["OTEL_LOG_TOOL_DETAILS"].ShouldBe("1");

        // Codex takes its trace exporter only from config.toml, which Antiphon does not write.
        ReviewTracePropagation.ForReviewer(settings, runId, node, claudeCode: false)!.Keys.ShouldBe([ReviewTracePropagation.TraceParent]);

        // A delegate's overlay cannot hold null: an unset variable is sent empty, which OpenTelemetry reads as unset.
        settings.IncludeContent = false;
        var overlay = ReviewTracePropagation.ForDelegate(settings, runId, node, claudeCode: true)!;
        overlay["OTEL_EXPORTER_OTLP_HEADERS"].ShouldBe("");
        overlay["OTEL_LOG_USER_PROMPTS"].ShouldBe("");
        overlay[ReviewTracePropagation.TraceParent].ShouldBe(ReviewTraceIds.TraceParent(runId, node));
    }

    [Test]
    public void Request_variables_go_under_the_profile_environment_and_none_leaves_it_untouched()
    {
        var plain = new ClaudeCliRequest("p", "sonnet", ["Read"], "dir", TimeSpan.FromMinutes(1));
        ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, plain).ShouldBeSameAs(CliProfileAdapters.ClaudeCode.Environment);
        ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, plain with { LaunchEnvironment = new Dictionary<string, string?>() })
            .ShouldBeSameAs(CliProfileAdapters.ClaudeCode.Environment);

        var traced = plain with
        {
            LaunchEnvironment = new Dictionary<string, string?> { ["TRACEPARENT"] = "00-x-y-01", ["CLAUDECODE"] = "1" },
        };
        var merged = ClaudeCliProcess.LaunchEnvironment(CliProfileAdapters.ClaudeCode, traced);
        merged["TRACEPARENT"].ShouldBe("00-x-y-01");
        merged["CLAUDECODE"].ShouldBeNull("the profile's nesting-marker removal wins");
        foreach (var marker in ClaudeCliProcess.NestingMarkers)
            merged[marker].ShouldBeNull();
        CliProfileAdapters.ClaudeCode.Arguments(traced).ShouldBe(CliProfileAdapters.ClaudeCode.Arguments(plain));
    }

    [Test]
    public async Task One_shot_reviewer_launch_is_unchanged_when_off_and_carries_traceparent_when_on()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-review-trace-tests", Guid.NewGuid().ToString("N"));
        var nodeId = Guid.NewGuid();
        try
        {
            var absent = await LaunchAsync(null, root, nodeId);
            var defaults = await LaunchAsync(new ReviewTracePropagationSettings(), root, nodeId);
            var offButConfigured = await LaunchAsync(new ReviewTracePropagationSettings
            {
                Enabled = false, OtlpEndpoint = Endpoint, CliTelemetry = true, IncludeContent = true,
            }, root, nodeId);
            var on = await LaunchAsync(new ReviewTracePropagationSettings { Enabled = true, OtlpEndpoint = Endpoint, CliTelemetry = true }, root, nodeId);

            var adapter = CliProfileAdapters.ClaudeCode;
            var baseline = adapter.Arguments(absent);
            var affinity = absent.CustomHeaders.ShouldNotBeNull().ShouldHaveSingleItem();
            affinity.Key.ShouldBe(ReviewReviewerSettings.DefaultCacheAffinityHeader, "Review:Reviewers:CacheAffinity defaults to pack");
            foreach (var off in new[] { absent, defaults, offButConfigured })
            {
                off.LaunchEnvironment.ShouldBeNull();
                off.CustomHeaders.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(affinity, "the cache affinity header does not depend on trace propagation");
                ClaudeCliProcess.LaunchEnvironment(adapter, off with { CustomHeaders = null })
                    .ShouldBeSameAs(adapter.Environment, "off launches with the profile's environment alone");
                // The default cache affinity header is the only addition: one ANTHROPIC_CUSTOM_HEADERS line.
                var launched = ClaudeCliProcess.LaunchEnvironment(adapter, off, null, _ => null);
                launched.Where(e => e.Key != ClaudeCliProcess.CustomHeadersVariable).ToList()
                    .ShouldBe(adapter.Environment.ToList(), ignoreOrder: true);
                launched[ClaudeCliProcess.CustomHeadersVariable].ShouldBe($"{affinity.Key}: {affinity.Value}");
                adapter.Arguments(off).ShouldBe(baseline);
                adapter.Stdin(off).ShouldBe(adapter.Stdin(absent));
            }

            adapter.Arguments(on).ShouldBe(baseline, "propagation never changes the argv");
            adapter.Stdin(on).ShouldBe(adapter.Stdin(absent));
            var environment = ClaudeCliProcess.LaunchEnvironment(adapter, on);
            environment[ReviewTracePropagation.TraceParent].ShouldBe(ReviewTraceIds.TraceParent(RunId, nodeId));
            environment["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe(Endpoint);
            foreach (var marker in ClaudeCliProcess.NestingMarkers)
                environment[marker].ShouldBeNull();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Delegate_create_request_is_unchanged_when_off_and_adds_traceparent_to_the_overlay_when_on()
    {
        var nodeId = Guid.NewGuid();
        var options = new ReviewAgentSettings();
        var small = Request("## Diff\n+ x", nodeId);
        var large = Request(new string('x', 20_000), nodeId);
        var off = new ReviewTracePropagationSettings { Enabled = false, OtlpEndpoint = Endpoint, CliTelemetry = true };

        // Off, the create request serializes byte for byte as it does without propagation settings.
        foreach (var request in new[] { small, large })
        {
            var before = JsonSerializer.Serialize(DelegationReviewAgentRunner.BuildCreateRequest(request, options));
            JsonSerializer.Serialize(DelegationReviewAgentRunner.BuildCreateRequest(request, options, off)).ShouldBe(before);
            JsonSerializer.Serialize(DelegationReviewAgentRunner.BuildCreateRequest(request, options, new ReviewTracePropagationSettings())).ShouldBe(before);
        }
        DelegationReviewAgentRunner.BuildCreateRequest(small, options, off).LaunchEnvOverride.ShouldBeNull();
        DelegationReviewAgentRunner.BuildCreateRequest(large, options, off).LaunchEnvOverride!
            .ShouldBe(new Dictionary<string, string> { ["REVIEW_PACK_ACCESS"] = "task-token" });

        var on = new ReviewTracePropagationSettings { Enabled = true };
        var traced = DelegationReviewAgentRunner.BuildCreateRequest(large, options, on);
        traced.LaunchEnvOverride!["REVIEW_PACK_ACCESS"].ShouldBe("task-token");
        traced.LaunchEnvOverride![ReviewTracePropagation.TraceParent].ShouldBe(ReviewTraceIds.TraceParent(RunId, nodeId));
        traced.Goal.ShouldBe(DelegationReviewAgentRunner.BuildCreateRequest(large, options).Goal);
        DelegationReviewAgentRunner.BuildCreateRequest(small, options, on).LaunchEnvOverride!.Keys.ShouldBe([ReviewTracePropagation.TraceParent]);

        var codexSeat = new ReviewAgentSettings { Kind = AgentKind.Codex };
        var telemetry = new ReviewTracePropagationSettings { Enabled = true, OtlpEndpoint = Endpoint, CliTelemetry = true };
        DelegationReviewAgentRunner.BuildCreateRequest(small, codexSeat, telemetry).LaunchEnvOverride!.Keys.ShouldBe([ReviewTracePropagation.TraceParent]);
        DelegationReviewAgentRunner.BuildCreateRequest(small, options, telemetry).LaunchEnvOverride!["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe(Endpoint);
    }

    [Test]
    [Arguments(null, false, true)]
    [Arguments(Endpoint, true, true)]
    [Arguments("https://collector.example:4318/", true, true)]
    [Arguments("collector:4318", false, false)]
    [Arguments("/v1/traces", false, false)]
    [Arguments("ftp://collector:4318", false, false)]
    [Arguments("http://user:secret@collector:4318", false, false)]
    [Arguments("https://collector:4318/v1?api_key=secret", false, false)]
    [Arguments("grpc://collector:4317?token=secret", false, false)]
    [Arguments("Authorization=Bearer secret", false, false)]
    [Arguments(null, true, false)]
    public void Validator_accepts_only_an_absolute_http_endpoint_without_user_information(string? endpoint, bool cliTelemetry, bool valid)
    {
        var result = new ReviewTracePropagationSettingsValidator().Validate(null,
            new ReviewTracePropagationSettings { Enabled = true, OtlpEndpoint = endpoint, CliTelemetry = cliTelemetry });

        result.Succeeded.ShouldBe(valid, result.FailureMessage);
        if (!valid)
        {
            result.FailureMessage.ShouldContain(ReviewTracePropagationSettings.SectionName);
            result.FailureMessage.ShouldNotContain("secret");
        }
    }

    [Test]
    public void Default_settings_are_off_and_valid()
    {
        var settings = new ReviewTracePropagationSettings();

        settings.Enabled.ShouldBeFalse();
        settings.OtlpEndpoint.ShouldBeNull();
        settings.CliTelemetry.ShouldBeFalse();
        settings.IncludeContent.ShouldBeFalse();
        new ReviewTracePropagationSettingsValidator().Validate(null, settings).Succeeded.ShouldBeTrue();
    }

    private static readonly Guid RunId = Guid.Parse("6f1d3c52-0a5b-4c8e-9d61-2f7a0e4b9c13");

    private static ReviewAgentRequest Request(string pack, Guid nodeId) => new(
        RunId, 1, 1, "correctness", pack, "abcdef0123456789", ["SEED-0001"], "acme/widgets", 7, new string('b', 40), 1,
        NodeExecutionId: nodeId, NodeStartedAt: T0);

    /// <summary>Runs one one-shot reviewer to completion over a recording CLI and returns the request it launched.</summary>
    private static async Task<ClaudeCliRequest> LaunchAsync(ReviewTracePropagationSettings? propagation, string root, Guid nodeId)
    {
        var cli = new RecordingCli();
        using var runner = new CliReviewAgentRunner(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings()), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root, artifacts: null,
            propagation: propagation is null ? null : Options.Create(propagation));
        var started = await runner.RunAsync(Request("## Diff\n+ x", nodeId), CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        return cli.Requests.ShouldHaveSingleItem();
    }

    private static (ReviewRun Run, ReviewNodeExecution FanOut, ReviewNodeExecution Reviewer, ReviewNodeExecution Prompt) SampleRun()
    {
        var runId = Guid.NewGuid();
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 1, null);
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, 2, "security");
        reviewer.Transport = ReviewTransport.OneShot;
        var prompt = Node(runId, "summarise", ReviewNodeKind.Prompt, 3, null);
        prompt.OutputJson = ReviewWalk.ToJson(new PromptOutput(
            new Dictionary<string, string> { ["title"] = "ok" },
            [
                new PromptAttempt("haiku", "timeout", "haiku", 200, 0, 0m, "actual", 1000),
                new PromptAttempt("sonnet", "ok", "sonnet", 300, 50, 0.02m, "actual", 2000),
            ]));
        var run = new ReviewRun
        {
            Id = runId, Status = ReviewRunStatus.Running, Stage = ReviewStage.Review, StartedAt = T0, UpdatedAt = T0.AddMinutes(5),
            Subject = new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", PrNumber = 7, Title = "change", AuthorLogin = "octocat",
                BaseSha = "base", HeadSha = "head", CreatedAt = T0,
            },
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [fanOut, reviewer, prompt],
        };
        return (run, fanOut, reviewer, prompt);
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, string? item) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, StartedAt = T0.AddMinutes(sequence), CompletedAt = T0.AddMinutes(sequence + 1),
    };

    private static ReviewTraceSpan SpanOf(ReviewTrace trace, ReviewNodeExecution node) =>
        trace.Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.execution_id" && (string)a.Value == node.Id.ToString()));

    private sealed class RecordingCli : IClaudeCli
    {
        public List<ClaudeCliRequest> Requests { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request);
            return Task.FromResult(new ClaudeCliResult("@abf 1 review-findings/1.0\n=== end", "claude-sonnet", 10, 5, 0m));
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no checkout is configured in these tests");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
