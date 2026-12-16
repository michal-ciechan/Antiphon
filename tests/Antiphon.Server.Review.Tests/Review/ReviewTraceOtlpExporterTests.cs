using System.Buffers.Binary;
using System.Net;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #125: the OTLP trace exporter. Settings are off by default and a bad endpoint, protocol or headers value is refused
/// without repeating it; a node completion is exported as exactly the mapper's spans for that execution (content stripped unless
/// asked for), as OTLP/JSON or protobuf; retries follow the backoff and <c>Retry-After</c>; off makes no request; and a failing
/// receiver never throws, never retries forever and leaves the run untouched. No network: a fake handler answers.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceOtlpExporterTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddMinutes(30);
    private const string Endpoint = "http://collector:4318";
    private const string Secret = "s3cr3t-value";

    // ---- settings ----

    [Test]
    public void Defaults_are_off_json_without_content_and_valid()
    {
        var settings = new ReviewTraceOtlpSettings();

        settings.Enabled.ShouldBeFalse();
        settings.NormalizedProtocol.ShouldBe(ReviewTraceOtlpSettings.HttpJson);
        settings.IncludeContent.ShouldBeFalse();
        settings.IncludeSessions.ShouldBeFalse();
        settings.ReconcileOnFinish.ShouldBeFalse();
        Validate(settings).Succeeded.ShouldBeTrue();
    }

    [Test]
    public void Enabled_needs_an_endpoint()
    {
        var result = Validate(new ReviewTraceOtlpSettings { Enabled = true });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Review:Trace:Otlp:Endpoint is required");
    }

    [Test]
    [Arguments("ftp://collector/" + Secret)]
    [Arguments("http://user:" + Secret + "@collector:4318")]
    [Arguments("http://collector:4318/?token=" + Secret)]
    [Arguments("http://collector:4318/#" + Secret)]
    [Arguments("not a url " + Secret)]
    public void A_bad_endpoint_stops_startup_without_repeating_it(string endpoint)
    {
        var result = Validate(new ReviewTraceOtlpSettings { Enabled = true, Endpoint = endpoint });

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Review:Trace:Otlp:Endpoint");
        result.FailureMessage.ShouldNotContain(Secret);
    }

    [Test]
    public void Grpc_and_unknown_protocols_are_refused_and_protobuf_is_accepted()
    {
        var grpc = Validate(new ReviewTraceOtlpSettings { Enabled = true, Endpoint = Endpoint, Protocol = "grpc" });
        grpc.Failed.ShouldBeTrue();
        grpc.FailureMessage.ShouldContain("grpc is not supported");

        var unknown = Validate(new ReviewTraceOtlpSettings { Enabled = true, Endpoint = Endpoint, Protocol = "zipkin-" + Secret });
        unknown.Failed.ShouldBeTrue();
        unknown.FailureMessage.ShouldContain("must be http/json or http/protobuf");
        unknown.FailureMessage.ShouldNotContain(Secret);

        Validate(new ReviewTraceOtlpSettings { Enabled = true, Endpoint = Endpoint, Protocol = " HTTP/Protobuf " }).Succeeded.ShouldBeTrue();
    }

    [Test]
    public void Headers_come_from_a_config_key_and_a_bad_value_is_never_repeated()
    {
        var missing = Validate(new ReviewTraceOtlpSettings { Enabled = true, Endpoint = Endpoint, HeadersConfigKey = "Review:Secrets:OtlpHeaders" });
        missing.Failed.ShouldBeTrue();
        missing.FailureMessage.ShouldContain("Review:Secrets:OtlpHeaders");

        var malformed = Enabled();
        malformed.HeadersConfigKey = "Review:Secrets:OtlpHeaders";
        malformed.ResolvedHeaders = "Authorization Basic " + Secret;
        var bad = Validate(malformed);
        bad.Failed.ShouldBeTrue();
        bad.FailureMessage.ShouldNotContain(Secret);

        var good = Enabled();
        good.HeadersConfigKey = "Review:Secrets:OtlpHeaders";
        good.ResolvedHeaders = "Authorization=Basic%20" + Secret + ", x-team = review";
        Validate(good).Succeeded.ShouldBeTrue();
        ReviewTraceOtlpSettings.TryParseHeaders(good.ResolvedHeaders, out var headers).ShouldBeTrue();
        headers.ShouldBe(new KeyValuePair<string, string>[] { new("Authorization", "Basic " + Secret), new("x-team", "review") });
    }

    [Test]
    [Arguments("http://collector:4318", "http://collector:4318/v1/traces")]
    [Arguments("http://phoenix:6006/", "http://phoenix:6006/v1/traces")]
    [Arguments("https://cloud.langfuse.com/api/public/otel", "https://cloud.langfuse.com/api/public/otel/v1/traces")]
    public void The_traces_path_is_appended_to_the_endpoint(string endpoint, string expected) =>
        new ReviewTraceOtlpSettings { Endpoint = endpoint }.TracesUri()!.AbsoluteUri.ShouldBe(expected);

    [Test]
    [Arguments("ftp://collector")]
    [Arguments("http://user:pw@collector")]
    public void A_bad_endpoint_has_no_traces_uri(string endpoint) =>
        new ReviewTraceOtlpSettings { Endpoint = endpoint }.TracesUri().ShouldBeNull();

    [Test]
    public void Backoff_doubles_up_to_the_cap_and_uses_a_retry_after_that_fits()
    {
        var settings = new ReviewTraceOtlpSettings { InitialBackoffMilliseconds = 100, MaxBackoffSeconds = 1 };
        var cap = TimeSpan.FromSeconds(1);

        ReviewTraceOtlpExporter.Backoff(1, settings, cap, null).ShouldBe(TimeSpan.FromMilliseconds(100));
        ReviewTraceOtlpExporter.Backoff(2, settings, cap, null).ShouldBe(TimeSpan.FromMilliseconds(200));
        ReviewTraceOtlpExporter.Backoff(3, settings, cap, null).ShouldBe(TimeSpan.FromMilliseconds(400));
        ReviewTraceOtlpExporter.Backoff(6, settings, cap, null).ShouldBe(cap);
        ReviewTraceOtlpExporter.Backoff(1, settings, cap, TimeSpan.FromMilliseconds(700)).ShouldBe(TimeSpan.FromMilliseconds(700));
        ReviewTraceOtlpExporter.Backoff(1, settings, cap, TimeSpan.FromMinutes(5)).ShouldBe(TimeSpan.FromMilliseconds(100),
            "a hint past the cap is ignored");
    }

    // ---- payload ----

    [Test]
    public void A_node_span_set_is_its_execution_and_what_hangs_under_it_but_not_another_execution()
    {
        var (run, nodes) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);

        var prompt = ReviewTraceOtlpPayload.ForNode(trace, nodes.Prompt.Id);
        prompt.Select(s => s.SpanId).ShouldBe([
            ReviewTraceIds.Node(run.Id, nodes.Prompt.Id), ReviewTraceIds.Call(run.Id, nodes.Prompt.Id, 0), ReviewTraceIds.Call(run.Id, nodes.Prompt.Id, 1),
        ]);
        prompt.ShouldBe(trace.Spans.Where(s => prompt.Any(p => p.SpanId == s.SpanId)).ToList(), "the mapper's own span objects, in trace order");

        ReviewTraceOtlpPayload.ForNode(trace, nodes.FanOut.Id).Select(s => s.SpanId)
            .ShouldBe([ReviewTraceIds.Node(run.Id, nodes.FanOut.Id)], "a fan-out's items are their own executions");
        ReviewTraceOtlpPayload.ForNode(trace, Guid.NewGuid()).ShouldBeEmpty();
    }

    [Test]
    public void Without_content_drops_free_text_and_keeps_the_rest()
    {
        var (run, nodes) = SampleRun();
        nodes.Intake.Status = ReviewNodeStatus.Failed;
        nodes.Intake.Summary = "token rejected\nmore";
        nodes.Intake.Warnings = ["a warning"];
        var span = ReviewTraceOtlpPayload.ForNode(ReviewTraceMapper.Map(run, Now), nodes.Intake.Id).Single();

        span.Attributes.ShouldContain(a => a.Key == "antiphon.summary");
        span.StatusMessage.ShouldNotBeNull();
        var stripped = ReviewTraceOtlpPayload.WithoutContent(span);

        stripped.Attributes.ShouldNotContain(a => a.Key == "antiphon.summary");
        stripped.StatusMessage.ShouldBeNull();
        stripped.StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        stripped.Events.Single(e => e.Name == "antiphon.warning").Attributes.ShouldBeEmpty();
        stripped.Attributes.Count.ShouldBe(span.Attributes.Count - 1);
        stripped.SpanId.ShouldBe(span.SpanId);
    }

    // ---- exporter ----

    [Test]
    public async Task Off_reads_nothing_and_makes_no_request()
    {
        var (run, _) = SampleRun();
        var harness = new Harness(run, new ReviewTraceOtlpSettings { Enabled = false, Endpoint = Endpoint });

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        result.ShouldBe(ReviewTraceOtlpPassResult.Empty);
        harness.Handler.Requests.ShouldBeEmpty();
        harness.Feed.Reads.ShouldBe(0);
    }

    /// <summary>
    /// CARD-2493: Review:Trace:Otlp is live. An exporter started while it is off keeps its loop, reads Enabled and PollSeconds every
    /// tick, and exports on the next tick once Enabled is turned on, with no restart.
    /// </summary>
    [Test]
    public async Task C2493_an_exporter_started_off_exports_on_the_next_tick_once_enabled()
    {
        var (run, _) = SampleRun();
        var settings = Enabled();
        settings.Enabled = false;
        settings.PollSeconds = 5;
        settings.StartupLookbackMinutes = 60;
        var harness = new Harness(run, settings);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));

        await harness.Exporter.StartAsync(stop.Token);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50));
                harness.Clock.Advance(TimeSpan.FromSeconds(5));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            harness.Handler.Requests.ShouldBeEmpty("while Review:Trace:Otlp:Enabled is off nothing is read or sent");
            harness.Feed.Reads.ShouldBe(0);

            settings.Enabled = true;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (harness.Handler.Requests.Count == 0 && DateTime.UtcNow < deadline)
            {
                harness.Clock.Advance(TimeSpan.FromSeconds(5));
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
            harness.Handler.Requests.ShouldNotBeEmpty("the next tick after Enabled is turned on exports the completed node");
        }
        finally
        {
            await harness.Exporter.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task A_completed_node_is_posted_as_the_mappers_spans_for_it_without_content_by_default()
    {
        var (run, nodes) = SampleRun();
        var harness = new Harness(run, Enabled());

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        var request = harness.Handler.Requests.ShouldHaveSingleItem();
        request.Uri.ShouldBe(new Uri("http://collector:4318/v1/traces"));
        request.ContentType.ShouldBe("application/json");
        var trace = ReviewTraceMapper.Map(run, Now, Providers());
        var expected = trace with { Spans = ReviewTraceOtlpPayload.ForNode(trace, nodes.Prompt.Id).Select(ReviewTraceOtlpPayload.WithoutContent).ToList() };
        request.Text.ShouldBe(ReviewTraceWriter.ToOtlpJson(expected));
        request.Text.ShouldNotContain("summarise done");
        result.ShouldBe(new ReviewTraceOtlpPassResult(1, 0, 1, 3, 0));

        (await harness.Exporter.PassAsync(CancellationToken.None)).ShouldBe(ReviewTraceOtlpPassResult.Empty, "a sent completion is not sent again");
        harness.Handler.Requests.Count.ShouldBe(1);
    }

    [Test]
    public async Task With_content_the_body_is_the_mapper_output_unchanged()
    {
        var (run, nodes) = SampleRun();
        var settings = Enabled();
        settings.IncludeContent = true;
        var harness = new Harness(run, settings);

        await harness.Exporter.PassAsync(CancellationToken.None);

        var trace = ReviewTraceMapper.Map(run, Now, Providers());
        harness.Handler.Requests.Single().Text.ShouldBe(ReviewTraceWriter.ToOtlpJson(trace with { Spans = ReviewTraceOtlpPayload.ForNode(trace, nodes.Prompt.Id) }));
        harness.Handler.Requests.Single().Text.ShouldContain("summarise done");
    }

    [Test]
    public async Task Headers_are_sent_on_the_request()
    {
        var (run, _) = SampleRun();
        var settings = Enabled();
        settings.HeadersConfigKey = "Review:Secrets:OtlpHeaders";
        settings.ResolvedHeaders = "Authorization=Basic%20" + Secret + ",x-team=review";
        var harness = new Harness(run, settings);

        await harness.Exporter.PassAsync(CancellationToken.None);

        var request = harness.Handler.Requests.Single();
        request.Headers["Authorization"].ShouldBe("Basic " + Secret);
        request.Headers["x-team"].ShouldBe("review");
    }

    [Test]
    public async Task A_large_set_is_split_into_requests_of_at_most_the_batch_limit()
    {
        var (run, _) = SampleRun();
        var settings = Enabled();
        settings.MaxSpansPerRequest = 2;
        var harness = new Harness(run, settings);

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        harness.Handler.Requests.Count.ShouldBe(2);
        result.ShouldBe(new ReviewTraceOtlpPassResult(1, 0, 2, 3, 0));
    }

    [Test]
    public async Task A_scan_stops_at_its_node_limit_and_the_next_scan_continues()
    {
        var (run, nodes) = SampleRun();
        nodes.Intake.CompletedAt = Now.AddSeconds(-90);
        var settings = Enabled();
        settings.MaxNodesPerPass = 1;
        var harness = new Harness(run, settings);

        (await harness.Exporter.PassAsync(CancellationToken.None)).Nodes.ShouldBe(1);
        (await harness.Exporter.PassAsync(CancellationToken.None)).Nodes.ShouldBe(1);
        (await harness.Exporter.PassAsync(CancellationToken.None)).ShouldBe(ReviewTraceOtlpPassResult.Empty);

        harness.Handler.Requests.Count.ShouldBe(2);
        harness.Handler.Requests[0].Text.ShouldContain(ReviewTraceIds.Node(run.Id, nodes.Intake.Id));
        harness.Handler.Requests[1].Text.ShouldContain(ReviewTraceIds.Node(run.Id, nodes.Prompt.Id));
        harness.Handler.Requests[1].Text.ShouldNotContain(ReviewTraceIds.Node(run.Id, nodes.Intake.Id));
    }

    [Test]
    public async Task Protobuf_carries_the_same_spans()
    {
        var (run, nodes) = SampleRun();
        var settings = Enabled();
        settings.Protocol = ReviewTraceOtlpSettings.HttpProtobuf;
        var harness = new Harness(run, settings);

        await harness.Exporter.PassAsync(CancellationToken.None);

        var request = harness.Handler.Requests.Single();
        request.ContentType.ShouldBe("application/x-protobuf");
        var trace = ReviewTraceMapper.Map(run, Now, Providers());
        var expected = ReviewTraceOtlpPayload.ForNode(trace, nodes.Prompt.Id).Select(ReviewTraceOtlpPayload.WithoutContent).ToList();

        var resourceSpans = Fields(request.Body).Single(f => f.Field == 1).Bytes;
        var scopeSpans = Fields(resourceSpans).Single(f => f.Field == 2).Bytes;
        var spans = Fields(scopeSpans).Where(f => f.Field == 2).Select(f => Fields(f.Bytes)).ToList();
        spans.Count.ShouldBe(expected.Count);
        for (var index = 0; index < spans.Count; index++)
        {
            var span = spans[index];
            Convert.ToHexString(span.Single(f => f.Field == 1).Bytes).ToLowerInvariant().ShouldBe(trace.TraceId);
            Convert.ToHexString(span.Single(f => f.Field == 2).Bytes).ToLowerInvariant().ShouldBe(expected[index].SpanId);
            Convert.ToHexString(span.Single(f => f.Field == 4).Bytes).ToLowerInvariant().ShouldBe(expected[index].ParentSpanId);
            Encoding.UTF8.GetString(span.Single(f => f.Field == 5).Bytes).ShouldBe(expected[index].Name);
            span.Single(f => f.Field == 6).Number.ShouldBe((ulong)expected[index].Kind);
            span.Single(f => f.Field == 7).Number.ShouldBe((ulong)((expected[index].Start - DateTime.UnixEpoch).Ticks * 100));
            span.Count(f => f.Field == 9).ShouldBe(expected[index].Attributes.Count);
        }
        // An int attribute is a varint AnyValue.int_value (field 3) under KeyValue.value (field 2).
        var inputTokens = spans[2].Where(f => f.Field == 9).Select(f => Fields(f.Bytes))
            .Single(kv => Encoding.UTF8.GetString(kv.Single(f => f.Field == 1).Bytes) == "gen_ai.usage.input_tokens");
        Fields(inputTokens.Single(f => f.Field == 2).Bytes).Single(f => f.Field == 3).Number.ShouldBe(300UL);
    }

    [Test]
    public async Task A_finished_run_adds_its_root_iteration_and_never_completed_executions()
    {
        var (run, nodes) = SampleRun();
        nodes.Prompt.CompletedAt = T0.AddMinutes(13); // outside the scan window: only the finish is new
        run.Status = ReviewRunStatus.Closed;
        run.UpdatedAt = Now.AddMinutes(-1);
        var harness = new Harness(run, Enabled());

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        var trace = ReviewTraceMapper.Map(run, Now, Providers());
        var expected = ReviewTraceOtlpPayload.ForRunFinish(trace, run).Select(ReviewTraceOtlpPayload.WithoutContent).ToList();
        expected.Select(s => s.SpanId).ShouldBe([ReviewTraceIds.Run(run.Id), ReviewTraceIds.Iteration(run.Id, 1), ReviewTraceIds.Node(run.Id, nodes.Verify.Id)]);
        harness.Handler.Requests.Single().Text.ShouldBe(ReviewTraceWriter.ToOtlpJson(trace with { Spans = expected }));
        result.ShouldBe(new ReviewTraceOtlpPassResult(0, 1, 1, 3, 0));
    }

    [Test]
    public async Task Retryable_answers_are_retried_with_backoff_and_retry_after()
    {
        var (run, _) = SampleRun();
        var harness = new Harness(run, Enabled(), Answer(HttpStatusCode.ServiceUnavailable), Answer(HttpStatusCode.TooManyRequests, retryAfter: 2),
            _ => throw new HttpRequestException("connection refused"), Answer(HttpStatusCode.OK));

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        harness.Handler.Requests.Count.ShouldBe(4);
        harness.Handler.Requests.Select(r => r.Text).Distinct().Count().ShouldBe(1, "every attempt sends the same body");
        harness.Delays.ShouldBe([TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(400)]);
        result.ShouldBe(new ReviewTraceOtlpPassResult(1, 0, 1, 3, 0));
    }

    [Test]
    public async Task Exhausted_retries_drop_the_spans_once_and_do_not_retry_forever()
    {
        var (run, _) = SampleRun();
        var settings = Enabled();
        settings.MaxAttempts = 3;
        var harness = new Harness(run, settings, Answer(HttpStatusCode.ServiceUnavailable));

        var result = await harness.Exporter.PassAsync(CancellationToken.None);
        var again = await harness.Exporter.PassAsync(CancellationToken.None);

        harness.Handler.Requests.Count.ShouldBe(3);
        harness.Delays.ShouldBe([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)]);
        result.ShouldBe(new ReviewTraceOtlpPassResult(1, 0, 1, 0, 3));
        again.ShouldBe(ReviewTraceOtlpPassResult.Empty);
    }

    [Test]
    public async Task A_rejecting_status_is_not_retried()
    {
        var (run, _) = SampleRun();
        var harness = new Harness(run, Enabled(), Answer(HttpStatusCode.BadRequest));

        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        harness.Handler.Requests.Count.ShouldBe(1);
        harness.Delays.ShouldBeEmpty();
        result.SpansDropped.ShouldBe(3);
    }

    [Test]
    public async Task A_failing_receiver_never_throws_never_logs_the_endpoint_or_headers_and_leaves_the_run_untouched()
    {
        var (run, nodes) = SampleRun();
        var settings = Enabled();
        settings.Endpoint = "http://collector-" + Secret + ":4318";
        settings.HeadersConfigKey = "Review:Secrets:OtlpHeaders";
        settings.ResolvedHeaders = "Authorization=Bearer%20header-" + Secret;
        settings.MaxAttempts = 2;
        var before = Snapshot(run);
        var harness = new Harness(run, settings, _ => throw new HttpRequestException("refused by collector-" + Secret),
            _ => throw new InvalidOperationException("handler bug"));

        // A pass that threw would fail the test here: the exporter must swallow a failing receiver.
        var result = await harness.Exporter.PassAsync(CancellationToken.None);

        result.SpansSent.ShouldBe(0);
        result.SpansDropped.ShouldBe(3);
        Snapshot(run).ShouldBe(before, "the exporter only reads review state");
        nodes.Prompt.Status.ShouldBe(ReviewNodeStatus.Succeeded);
        harness.Logs.ShouldNotBeEmpty();
        harness.Logs.ShouldAllBe(line => !line.Contains(Secret));
    }

    // ---- helpers ----

    private static ReviewTraceOtlpSettings Enabled() => new()
    {
        Enabled = true, Endpoint = Endpoint, StartupLookbackMinutes = 0, InitialBackoffMilliseconds = 100, MaxBackoffSeconds = 30,
    };

    private static ValidateOptionsResult Validate(ReviewTraceOtlpSettings settings) =>
        new ReviewTraceOtlpSettingsValidator().Validate(null, settings);

    private static readonly ReviewDecisionSettings DecisionSettings = new();
    private static readonly ReviewCompletionSettings CompletionSettings = new();

    private static ReviewTraceProviderCatalog Providers() => ReviewTraceProviderCatalog.From(DecisionSettings, CompletionSettings);

    private static string Snapshot(ReviewRun run) =>
        $"{run.Status}|{run.Stage}|{run.UpdatedAt:O}|{run.CostUsd}|" +
        string.Join(";", run.Nodes.Select(n => $"{n.Id}:{n.Status}:{n.CompletedAt:O}:{n.Outcome}:{n.Summary}"));

    private static Func<HttpRequestMessage, HttpResponseMessage> Answer(HttpStatusCode status, int? retryAfter = null) => _ =>
    {
        var response = new HttpResponseMessage(status);
        if (retryAfter is { } seconds)
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    };

    private sealed class Harness
    {
        public Harness(ReviewRun run, ReviewTraceOtlpSettings settings, params Func<HttpRequestMessage, HttpResponseMessage>[] answers)
        {
            var store = new InMemoryReviewStore();
            store.Runs.Add(run);
            Feed = new StoreFeed(store);
            Handler = new RecordingHandler(answers.Length == 0 ? [Answer(HttpStatusCode.OK)] : answers);
            var services = new ServiceCollection();
            services.AddSingleton<IReviewStore>(store);
            services.AddSingleton<IReviewTraceExportFeed>(Feed);
            var logger = new ListLogger(Logs);
            Exporter = new ReviewTraceOtlpExporter(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                new HandlerFactory(Handler), Options.Create(settings), Options.Create(DecisionSettings), Options.Create(CompletionSettings),
                Clock, logger)
            {
                Delay = (delay, _) =>
                {
                    Delays.Add(delay);
                    return Task.CompletedTask;
                },
            };
        }

        public ReviewTraceOtlpExporter Exporter { get; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Now));
        public StoreFeed Feed { get; }
        public RecordingHandler Handler { get; }
        public List<TimeSpan> Delays { get; } = [];
        public List<string> Logs { get; } = [];
    }

    /// <summary>The feed's contract over the in-memory store: completions after the cutoff, oldest first.</summary>
    private sealed class StoreFeed(InMemoryReviewStore store) : IReviewTraceExportFeed
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<ReviewTraceNodeCompletion>> CompletedNodesAsync(DateTime after, int take, CancellationToken ct)
        {
            Reads++;
            IReadOnlyList<ReviewTraceNodeCompletion> rows = store.Runs
                .Where(run => run.UpdatedAt > after || run.Status is not (ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.Failed))
                .SelectMany(run => run.Nodes)
                .Where(node => node.CompletedAt > after)
                .OrderBy(node => node.CompletedAt).ThenBy(node => node.Sequence)
                .Take(take)
                .Select(node => new ReviewTraceNodeCompletion(node.RunId, node.Id, node.CompletedAt!.Value))
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<ReviewTraceRunCompletion>> FinishedRunsAsync(DateTime after, int take, CancellationToken ct)
        {
            Reads++;
            IReadOnlyList<ReviewTraceRunCompletion> rows = store.Runs
                .Where(run => run.Status is ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.Failed && run.UpdatedAt > after)
                .OrderBy(run => run.UpdatedAt)
                .Take(take)
                .Select(run => new ReviewTraceRunCompletion(run.Id, run.UpdatedAt))
                .ToList();
            return Task.FromResult(rows);
        }
    }

    private sealed record RecordedRequest(Uri Uri, string? ContentType, byte[] Body, Dictionary<string, string> Headers)
    {
        public string Text => Encoding.UTF8.GetString(Body);
    }

    /// <summary>Answers in order (the last answer repeats) and records each request with its body.</summary>
    private sealed class RecordingHandler(IReadOnlyList<Func<HttpRequestMessage, HttpResponseMessage>> answers) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.RequestUri!, request.Content?.Headers.ContentType?.MediaType, body,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase)));
            return answers[Math.Min(Requests.Count - 1, answers.Count - 1)](request);
        }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ListLogger(List<string> lines) : ILogger<ReviewTraceOtlpExporter>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }

    /// <summary>A minimal protobuf field reader: (field, wire type, varint or fixed64 value, length-delimited bytes).</summary>
    private static List<(int Field, int Wire, ulong Number, byte[] Bytes)> Fields(byte[] data)
    {
        var fields = new List<(int, int, ulong, byte[])>();
        var index = 0;
        while (index < data.Length)
        {
            var tag = Varint(data, ref index);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    fields.Add((field, wire, Varint(data, ref index), []));
                    break;
                case 1:
                    fields.Add((field, wire, BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(index, 8)), []));
                    index += 8;
                    break;
                case 2:
                    var length = (int)Varint(data, ref index);
                    fields.Add((field, wire, 0, data[index..(index + length)]));
                    index += length;
                    break;
                default:
                    throw new InvalidDataException($"wire type {wire}");
            }
        }
        return fields;
    }

    private static ulong Varint(byte[] data, ref int index)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var b = data[index++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
                return value;
        }
    }

    private sealed record SampleNodes(
        ReviewNodeExecution Intake,
        ReviewNodeExecution FanOut,
        ReviewNodeExecution Reviewer,
        ReviewNodeExecution Prompt,
        ReviewNodeExecution Verify);

    /// <summary>
    /// A running run in which only the Prompt node completed inside the scan window (a minute before now; the window is the two
    /// minutes of overlap before now, with no startup lookback); the rest completed earlier, and Verify is still running.
    /// </summary>
    private static (ReviewRun Run, SampleNodes Nodes) SampleRun()
    {
        var runId = Guid.NewGuid();
        var intake = Node(runId, "intake", ReviewNodeKind.Code, 1, 0, 1);
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 2, 2, 10);
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, 3, 2, 9, "security");
        reviewer.Provider = "claude";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 1));
        var prompt = Node(runId, "summarise", ReviewNodeKind.Prompt, 4, 10, 29);
        prompt.InputTokens = 500;
        prompt.OutputTokens = 50;
        prompt.OutputJson = ReviewWalk.ToJson(new PromptOutput(new Dictionary<string, string> { ["title"] = "ok" },
        [
            new PromptAttempt("haiku", "timeout", "haiku", 200, 0, 0m, "actual", 1000),
            new PromptAttempt("sonnet", "ok", "sonnet", 300, 50, 0.02m, "actual", 2000),
        ]));
        var verify = Node(runId, "verify", ReviewNodeKind.Completion, 5, 29, null);
        verify.Status = ReviewNodeStatus.Running;

        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = "https://github.example/api/v3/|1",
            PrNumber = 7, Title = "change", AuthorLogin = "octocat", BaseSha = "base", HeadSha = "head", CreatedAt = T0,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Verify,
            StartedAt = T0, UpdatedAt = T0.AddMinutes(29), CostUsd = 0.02m,
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [intake, fanOut, reviewer, prompt, verify],
        };
        return (run, new SampleNodes(intake, fanOut, reviewer, prompt, verify));
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, int startMinute, int? endMinute,
        string? item = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, Summary = $"{nodeId} done",
        StartedAt = T0.AddMinutes(startMinute), CompletedAt = endMinute is { } end ? T0.AddMinutes(end) : null,
    };
}
