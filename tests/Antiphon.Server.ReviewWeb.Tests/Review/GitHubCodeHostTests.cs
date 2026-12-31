using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub REST request and response mapping (design 8.3) over a fake handler: no network.</summary>
[Category("Unit")]
public partial class GitHubCodeHostTests
{
    private static readonly CodeHostTarget Target = new("ghe", ReviewHost.GitHub, "acme/widgets", 42);

    /// <summary>The target with the repository identity captured at intake: every write needs one (GH-56 D-3).</summary>
    private static readonly CodeHostTarget Bound = Target with { Repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501) };

    private const string PullRequest = """
        { "number": 42, "state": "closed", "merged": true, "draft": false,
          "title": "Release the lock after the save", "body": "Fixes the stuck lease.",
          "html_url": "https://ghe.example/acme/widgets/pull/42",
          "user": { "login": "dana" },
          "base": { "ref": "main", "sha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
          "head": { "ref": "fix/lock", "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" } }
        """;

    // These listeners observe the process-wide meter. Isolate their exact counts from other fake GitHub calls.
    [Test, NotInParallel]
    public async Task C2574_intake_and_nested_owner_reads_have_distinct_callers_and_share_revalidation(CancellationToken ct)
    {
        using var metrics = new HttpMeasurements();
        const string files = """[{"filename":"private-path.cs","status":"modified"}]""";
        const string owners = "* @acme/payments";
        var handler = new FakeHandler(request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/v3/repos/acme/widgets/pulls/42":
                    if (request.Headers.IfNoneMatch.Count > 0)
                    {
                        request.Headers.IfNoneMatch.Single().Tag.ShouldBe("\"private-version\"");
                        return new HttpResponseMessage(HttpStatusCode.NotModified);
                    }
                    var response = Json(HttpStatusCode.OK, PullRequest);
                    response.Headers.ETag = new("\"private-version\"");
                    return response;
                case "/api/v3/repos/acme/widgets/pulls/42/files": return Json(HttpStatusCode.OK, files);
                case "/api/v3/repos/acme/widgets/contents/.github/CODEOWNERS": return Json(HttpStatusCode.OK, owners);
                default: throw new InvalidOperationException("Unexpected intake request");
            }
        });
        var host = Host(handler);
        var snapshot = await new ReviewIntake(Router(host)).ReadAsync(ReviewHost.GitHub, Target.Repo, 42, null, null, ct);
        snapshot.Owners!.Teams.ShouldContain("@acme/payments");
        (await host.GetPullRequestAsync(Target, ct)).ShouldBe(snapshot.PullRequest);

        const string pull = "/repositories/{id}/pulls/{number}";
        metrics.Check("GET", pull, "200", [Encoding.UTF8.GetByteCount(PullRequest)], caller: "intake");
        metrics.Check("GET", pull + "/files", "200", [files.Length], caller: "intake");
        metrics.Check("GET", "/repositories/{id}/contents/{path}", "200", [owners.Length], caller: "owners");
        metrics.Check("GET", pull, "304", [0], caller: "other");
        metrics.CheckTotal(4);
    }

    [Test, NotInParallel]
    public async Task C2574_fix_check_and_checks_read_attribute_the_actual_operation_even_on_failure(CancellationToken ct)
    {
        using var metrics = new HttpMeasurements();
        var host = Host(new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repositories/501/issues/comments" => Json(HttpStatusCode.OK, "[]"),
            "/api/v3/repositories/501/issues/42/comments" => Json(HttpStatusCode.OK, "[]"),
            "/api/v3/repositories/501/commits/private-head/check-runs" => Json(HttpStatusCode.Forbidden, "{}"),
            _ => throw new InvalidOperationException("Unexpected verification request"),
        }));
        var finding = new ReviewFinding { Key = "F1", CreatedAt = DateTime.UnixEpoch, Status = ReviewFindingStatus.Open };
        var verifier = new ReviewFixVerifier(null, new ReviewFixVerifySettings(), () => DateTime.UnixEpoch);
        var result = await verifier.VerifyAsync(host, Bound, new FixVerifyScope("base", null, "head", "head", _ => null),
            [finding], _ => throw new InvalidOperationException("No change to locate"), (_, _) => { }, null, ct);
        result.Report.Verdicts.Single().Verdict.ShouldBe("untouched");
        var checks = await ReviewChecksWait.ReadAsync(host, Bound, "main", "private-head", ct);
        checks.Read.ShouldBeNull();
        checks.Problem.ShouldNotBeNull();
        (await host.ListConversationCommentsAsync(Bound, DateTime.UnixEpoch, ct)).ShouldBeEmpty();

        // GitHub #321: the fix check reads the PR's own comments.
        const string comments = "/repositories/{id}/issues/comments";
        metrics.Check("GET", "/repositories/{id}/issues/{number}/comments", "200", [2], caller: "fix-check");
        metrics.Check("GET", "/repositories/{id}/commits/{sha}/check-runs", "403", [2], caller: "checks");
        metrics.Check("GET", comments, "200", [2], caller: "other");
        metrics.CheckTotal(3);
    }

    [Test, NotInParallel]
    public async Task C2574_overlapping_deliveries_correlate_thread_sync_and_writes_only_in_safe_logs(CancellationToken ct)
    {
        using var metrics = new HttpMeasurements();
        var log = new CallLog();
        using var services = new ServiceCollection().AddSingleton<ILogger<GitHubCodeHost>>(log).BuildServiceProvider();
        var sent = new List<long>();
        var handler = new FakeHandler(request =>
        {
            if (request.Content is not null)
                sent.Add(request.Content.ReadAsStream().Length);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/repositories/501/pulls/42/reviews" => Json(HttpStatusCode.Created, "{}"),
                "/api/graphql" => Json(HttpStatusCode.ServiceUnavailable, "{}"),
                "/api/v3/user" => throw new HttpRequestException("private-error"),
                "/api/v3/repos/acme/widgets/pulls/42" => Json(HttpStatusCode.OK, PullRequest),
                _ => throw new InvalidOperationException("Unexpected trigger request"),
            };
        });
        var host = WithLog(services, handler);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), Status = ReviewRunStatus.AwaitingFixes,
            Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = Target.Repo, PrNumber = 42 },
        };
        // The failed posting-login read ends sync before the first store operation.
        var service = new ReviewService(new ReviewServiceStore(null!), null!, null!, null!, new ReviewViewer("ops", null, []),
            null!, Options.Create(new ReviewSettings()), TimeProvider.System, null!, null!, null!, Router(host), null!, null!,
            credentialResolver: null!, publications: null!);
        var delivery = Guid.NewGuid();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actions = new TriggerActions(async (action, token) =>
        {
            if (action.EventType == "push")
            {
                await resume.Task.WaitAsync(token);
                (await service.SyncThreadsAsync(run, DateTime.UnixEpoch, token)).ShouldBeNull();
            }
            await host.ApproveAsync(Bound, "private-sha", "private-body", token);
        });
        var dispatcher = new ReviewTriggerDispatcher(actions,
            new ReviewTriggerHealth(Options.Create(new ReviewTriggerSettings()), Options.Create(new ReviewPollingSettings()), TimeProvider.System),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        var push = new ReviewTriggerAction(ReviewTriggerKind.BaseMoved, "push", Target.Repo, 501, null, "private-branch",
            "private-reason", "private-key", DeliveryId: delivery.ToString());
        var first = dispatcher.HandleAsync(push, ct);
        first.IsCompleted.ShouldBeFalse();
        var second = await dispatcher.HandleAsync(push with
            { EventType = "private-event", DeliveryId = "private-id", DedupeKey = "private-second" }, ct);
        resume.SetResult();
        (await first).ShouldBeTrue();
        second.ShouldBeTrue();
        await host.GetPullRequestAsync(Target, ct);

        log.Entries.Count.ShouldBe(5);
        log.Entries.Select(e => e["Caller"]).ShouldBe(new object?[] { "trigger", "thread-sync", "thread-sync", "trigger", "other" });
        log.Entries.Select(e => e["RunId"]).ShouldBe(new object?[] { null, run.Id, run.Id, null, null });
        log.Entries.Select(e => e["EventType"]).ShouldBe(new object?[] { "other", "push", "push", "push", null });
        log.Entries.Select(e => e["DeliveryId"]).ShouldBe(new object?[] { null, delivery, delivery, delivery, null });
        log.Entries.Select(e => e["Status"]).ShouldBe(new object?[] { "201", "503", "error", "201", "200" });
        log.Entries[1]["Route"].ShouldBe("/graphql");
        log.Entries[1]["RequestBytes"].ShouldBe(sent[1]);
        log.Entries[1]["ResponseBytes"].ShouldBe(2L);
        var values = string.Join(" ", log.Entries.SelectMany(e => e.Values));
        values.ShouldNotContain("private-");
        values.ShouldNotContain("acme");
        values.ShouldNotContain("tok-ghe");
        metrics.Check("POST", "/repositories/{id}/pulls/{number}/reviews", "201", [2, 2], [sent[0], sent[2]], caller: "trigger");
        metrics.Check("POST", "/graphql", "503", [2], [sent[1]], caller: "thread-sync");
        metrics.Check("GET", "/user", "error", [0], caller: "thread-sync");
        metrics.Check("GET", "/repositories/{id}/pulls/{number}", "200", [Encoding.UTF8.GetByteCount(PullRequest)]);
        metrics.CheckTotal(5);
    }

    [Test, NotInParallel]
    public async Task C2574_log_failure_preserves_http_results_exceptions_and_measurements(CancellationToken ct)
    {
        using var metrics = new HttpMeasurements();
        var log = new CallLog { Throw = true };
        using var services = new ServiceCollection().AddSingleton<ILogger<GitHubCodeHost>>(log).BuildServiceProvider();
        long sent = 0;
        var handler = new FakeHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                throw new HttpRequestException("offline");
            sent = request.Content!.ReadAsStream().Length;
            return Json(HttpStatusCode.Created, "{}");
        });
        var host = WithLog(services, handler);
        await host.ApproveAsync(Bound, "head", "approved", ct);
        var error = await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Target, ct));
        error.Kind.ShouldBe(CodeHostFailureKind.Unavailable);
        error.Message.ShouldContain("offline");
        handler.Requests.Count.ShouldBe(2);
        log.Entries.Count.ShouldBe(2);
        metrics.Check("POST", "/repositories/{id}/pulls/{number}/reviews", "201", [2], [sent]);
        metrics.Check("GET", "/repositories/{id}/pulls/{number}", "error", [0]);
        metrics.CheckTotal(2);
    }

    private static CodeHostRouter Router(GitHubCodeHost host)
    {
        var settings = Settings();
        settings.Repos.Add(new ReviewCodeHostRepo { Repo = Target.Repo, Host = Target.HostId });
        return new CodeHostRouter([host], Options.Create(settings));
    }

    private static GitHubCodeHost WithLog(IServiceProvider services, FakeHandler handler) =>
        ActivatorUtilities.CreateInstance<GitHubCodeHost>(services, new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache());

    private sealed class TriggerActions(Func<ReviewTriggerAction, CancellationToken, Task> apply) : IReviewTriggerActions
    {
        public Task<ReviewTriggerRoute?> RouteAsync(ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            Task.FromResult<ReviewTriggerRoute?>(new(new ReviewPollingRepo { Repo = Target.Repo }, Bound.Repository!.Key, true, []));
        public Task ApplyAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent? evt, CancellationToken ct) =>
            apply(action, ct);
        public Task<ReviewPollingRepoPassDto> PollFallbackAsync(ReviewPollingRepo repo, CancellationToken ct) => throw new NotSupportedException();
        public Task PollAllAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CallLog : ILogger<GitHubCodeHost>
    {
        public bool Throw { get; init; }
        public List<Dictionary<string, object?>> Entries { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Entries.Add(((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(p => p.Key, p => p.Value));
            if (Throw)
                throw new InvalidOperationException("broken logger");
        }
    }

    /// <summary>GitHub #321: a run's refresh lists its own PR's conversation comments (issues/{n}/comments), not the repository's.</summary>
    [Test]
    public async Task C321_a_prs_comments_are_listed_from_its_own_issue_not_the_repository()
    {
        var paths = new List<string>();
        var host = Host(new FakeHandler(request =>
        {
            lock (paths)
                paths.Add(request.RequestUri!.PathAndQuery);
            return Json(HttpStatusCode.OK, """
                [{"id":7,"html_url":"https://ghe.example/acme/widgets/pull/42#issuecomment-7","user":{"login":"dana"},
                  "author_association":"MEMBER","body":"done","created_at":"2026-12-17T09:00:00Z"}]
                """);
        }));

        var comments = await host.ListPrConversationCommentsAsync(Bound, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), default);

        var comment = comments.ShouldHaveSingleItem();
        (comment.PrNumber, comment.AuthorLogin, comment.Body).ShouldBe((42, "dana", "done"));
        paths.ShouldBe(["/api/v3/repositories/501/issues/42/comments?since=2026-12-01T00:00:00Z&per_page=100&page=1"],
            "one page: it held fewer than a full page");
        await Should.ThrowAsync<CodeHostException>(() => host.ListPrConversationCommentsAsync(Bound with { PrNumber = null }, DateTime.UnixEpoch, default));
    }

    [Test, NotInParallel]
    public async Task C2574_comment_pages_share_one_route_and_include_body_read_time_and_bytes()
    {
        using var metrics = new HttpMeasurements();
        var clock = new FakeTimeProvider();
        var page = "[" + string.Join(',', Enumerable.Repeat("""{"body":"café"}""", 100)) + "]";
        var handler = new FakeHandler(request =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(25));
            var full = request.RequestUri!.AbsolutePath == "/api/v3/repositories/501/issues/comments"
                && request.RequestUri.Query.EndsWith("&page=1", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new PageContent(full ? page : "[]", clock) };
        });
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider();
        var host = ActivatorUtilities.CreateInstance<GitHubCodeHost>(services,
            new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache());

        await host.ListConversationCommentsAsync(Bound, DateTime.UnixEpoch, default);
        await host.ListConversationCommentsAsync(Target, DateTime.UnixEpoch.AddDays(1), default);

        handler.Requests.Count.ShouldBe(3);
        const string route = "/repositories/{id}/issues/comments";
        metrics.Check("GET", route, "200", [Encoding.UTF8.GetByteCount(page), 2, 2], seconds: [0.15, 0.15, 0.15]);
        metrics.CheckTotal(3);
    }

    [Test, NotInParallel]
    public async Task C2574_revalidation_and_failures_each_count_once_without_charging_the_cached_body()
    {
        using var metrics = new HttpMeasurements();
        using var cancel = new CancellationTokenSource();
        var calls = 0;
        var host = Host(new FakeHandler(request =>
        {
            switch (++calls)
            {
                case 1:
                    var ok = Json(HttpStatusCode.OK, PullRequest);
                    ok.Headers.ETag = new("\"version\"");
                    return ok;
                case 2:
                    request.Headers.IfNoneMatch.Single().Tag.ShouldBe("\"version\"");
                    var unchanged = new HttpResponseMessage(HttpStatusCode.NotModified);
                    unchanged.Content.Headers.ContentLength = Encoding.UTF8.GetByteCount(PullRequest);
                    return unchanged;
                case 3: return Json(HttpStatusCode.NotFound, "{}");
                case 4: throw new HttpRequestException("offline");
                default:
                    cancel.Cancel();
                    throw new TaskCanceledException();
            }
        }));

        var pr = await host.GetPullRequestAsync(Target, default);
        (await host.GetPullRequestAsync(Target, default)).ShouldBe(pr);
        (await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, default)))
            .Kind.ShouldBe(CodeHostFailureKind.NotFound);
        (await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, default)))
            .Kind.ShouldBe(CodeHostFailureKind.Unavailable);
        await Should.ThrowAsync<TaskCanceledException>(() => host.GetPullRequestAsync(Bound, cancel.Token));

        calls.ShouldBe(5);
        const string route = "/repositories/{id}/pulls/{number}";
        metrics.Check("GET", route, "200", [Encoding.UTF8.GetByteCount(PullRequest)]);
        metrics.Check("GET", route, "304", [0]);
        metrics.Check("GET", route, "404", [2]);
        metrics.Check("GET", route, "error", [0, 0]);
        metrics.CheckTotal(5);
    }

    [Test, NotInParallel]
    public Task C2574_listener_failure_preserves_successful_approval() =>
        WithThrowingListenerAsync(request =>
        {
            request.Method.ShouldBe(HttpMethod.Post);
            request.RequestUri!.AbsolutePath.ShouldBe("/api/v3/repositories/501/pulls/42/reviews");
            return Json(HttpStatusCode.Created, "{}");
        }, host => host.ApproveAsync(Bound, "head", "approved", default));

    [Test, NotInParallel]
    public async Task C2574_listener_failure_preserves_caller_cancellation()
    {
        using var cancel = new CancellationTokenSource();
        await WithThrowingListenerAsync(_ =>
        {
            cancel.Cancel();
            throw new TaskCanceledException();
        }, host => Should.ThrowAsync<TaskCanceledException>(() => host.GetPullRequestAsync(Bound, cancel.Token)));
    }

    [Test, NotInParallel]
    public Task C2574_listener_failure_preserves_transport_failure() =>
        WithThrowingListenerAsync(_ => throw new HttpRequestException("offline"), async host =>
        {
            var error = await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, default));
            error.Kind.ShouldBe(CodeHostFailureKind.Unavailable);
            error.Message.ShouldContain("offline");
        });

    [Test, NotInParallel]
    public Task C2574_listener_failure_preserves_not_found() =>
        WithThrowingListenerAsync(_ => Json(HttpStatusCode.NotFound, "{}"), async host =>
        {
            var error = await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, default));
            error.Kind.ShouldBe(CodeHostFailureKind.NotFound);
            error.StatusCode.ShouldBe(404);
        });

    private static async Task WithThrowingListenerAsync(Func<HttpRequestMessage, HttpResponseMessage> respond,
        Func<GitHubCodeHost, Task> check)
    {
        var handler = new FakeHandler(respond);
        var callbacks = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "Antiphon.Review.CodeHost" && instrument.Name == "review.code_host.http.calls")
                owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            callbacks++;
            throw new InvalidOperationException("broken listener");
        });
        listener.Start();
        try
        {
            await check(Host(handler));
        }
        finally
        {
            handler.Requests.Count.ShouldBe(1);
            callbacks.ShouldBe(1);
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task C2574_clock_failure_preserves_successful_body_read(int failAt)
    {
        var clock = new ThrowingClock(failAt);
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, PullRequest));
        var host = new GitHubCodeHost(new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache(), time: clock);

        (await host.GetPullRequestAsync(Bound, default)).HeadSha.ShouldBe(new string('b', 40));
        handler.Requests.Count.ShouldBe(1);
        clock.Reads.ShouldBe(failAt);
    }

    private sealed class ThrowingClock(int failAt) : TimeProvider
    {
        public int Reads { get; private set; }
        public override long GetTimestamp() =>
            ++Reads == failAt ? throw new InvalidOperationException("broken clock") : base.GetTimestamp();
    }

    [Test, NotInParallel]
    public async Task C2574_uncached_304_reports_zero_downloaded_bytes_and_remains_unavailable()
    {
        using var metrics = new HttpMeasurements();
        var handler = new FakeHandler(request =>
        {
            request.Headers.IfNoneMatch.ShouldBeEmpty();
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Content.Headers.ContentLength = 12345;
            return response;
        });
        var error = await Should.ThrowAsync<CodeHostException>(() => Host(handler).GetPullRequestAsync(Bound, default));

        handler.Requests.Count.ShouldBe(1);
        error.Kind.ShouldBe(CodeHostFailureKind.Unavailable);
        error.StatusCode.ShouldBe(304);
        metrics.Check("GET", "/repositories/{id}/pulls/{number}", "304", [0]);
        metrics.CheckTotal(1);
    }

    [Test, NotInParallel]
    public async Task C2574_writes_and_graphql_measure_both_payloads_under_distinct_fixed_routes()
    {
        using var metrics = new HttpMeasurements();
        const string resolved = """{"data":{"resolveReviewThread":{"thread":{"isResolved":true}}}}""";
        var sent = new List<long>();
        var handler = new FakeHandler(request =>
        {
            sent.Add(request.Content!.ReadAsStream().Length);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/repositories/501/pulls/42/reviews" => Json(HttpStatusCode.Created, "{}"),
                "/api/graphql" => Json(HttpStatusCode.OK, resolved),
                _ => throw new InvalidOperationException("Unexpected POST"),
            };
        });
        var host = Host(handler);

        await host.ApproveAsync(Bound, "private-sha", "private body", default);
        await host.ResolveThreadAsync(Bound, "private-thread", default);

        sent.Count.ShouldBe(2);
        metrics.Check("POST", "/repositories/{id}/pulls/{number}/reviews", "201", [2], [sent[0]]);
        metrics.Check("POST", "/graphql", "200", [Encoding.UTF8.GetByteCount(resolved)], [sent[1]]);
        metrics.CheckTotal(2);
    }

    [Test, NotInParallel]
    public async Task C2574_prometheus_exports_grouped_code_host_metrics_without_private_paths(CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.AddAntiphonOpenTelemetry();
        await using var app = builder.Build();
        app.MapAntiphonMetrics();
        await app.StartAsync(ct);
        var clock = new FakeTimeProvider();
        var sampleNumber = 0;
        var host = ActivatorUtilities.CreateInstance<GitHubCodeHost>(app.Services,
            new HttpClient(new FakeHandler(_ =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(125 * ++sampleNumber));
                return Json(HttpStatusCode.OK, "contents");
            })), Options.Create(Settings()), new CodeHostResponseCache(), clock);
        for (var i = 0; i < 20; i++)
            (await host.ReadFileAsync(Target, "private-ref", "private-dir/private-file", ct)).ShouldBe("contents");
        using var run = CodeHostCallContext.Refresh(Guid.NewGuid());
        await ReviewCodeOwners.ResolveAsync(new CodeHostBinding(host, Target), Target.Repo, "private-ref", [], new ReviewOwnerSettings(), ct);

        using var client = app.GetTestClient();
        var scrape = await client.GetStringAsync("/metrics", ct);
        scrape.ShouldContain("review_code_host_http_calls");
        scrape.ShouldContain("review_code_host_http_duration");
        scrape.ShouldContain("review_code_host_http_response_size");
        scrape.ShouldContain("route=\"/repositories/{id}/contents/{path}\"");
        scrape.ShouldContain("caller=\"owners\"");
        scrape.ShouldContain("caller=\"other\"");
        foreach (var (statistic, seconds) in new[] { ("p50", "1.3125"), ("p95", "2.375"), ("max", "2.5") })
        {
            var sample = scrape.Split('\n').Where(line =>
                line.StartsWith("review_code_host_http_recent_duration", StringComparison.Ordinal) &&
                line.Contains($"statistic=\"{statistic}\"") && line.Contains("caller=\"other\"")).ShouldHaveSingleItem();
            sample.ShouldContain("method=\"GET\"");
            sample.ShouldContain("route=\"/repositories/{id}/contents/{path}\"");
            sample.Split(' ')[1].ShouldBe(seconds);
        }
        scrape.ShouldNotContain(CodeHostCallContext.Current.RunId!.Value.ToString());
        scrape.ShouldNotContain("private-");
        scrape.ShouldNotContain("acme");
        scrape.ShouldNotContain("tok-ghe");
    }

    private sealed class PageContent(string page, FakeTimeProvider clock) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            clock.Advance(TimeSpan.FromMilliseconds(125));
            return stream.WriteAsync(Encoding.UTF8.GetBytes(page)).AsTask();
        }
    }

    private sealed class HttpMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value, string Labels)> _samples = [];

        public HttpMeasurements()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Antiphon.Review.CodeHost")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Record(i, value, tags));
            _listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Record(i, value, tags));
            _listener.Start();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
            _samples.Add((instrument.Name, value,
                string.Join(',', tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Key}={t.Value}"))));

        public void Check(string method, string route, string status, long[] received, long[]? sent = null, double[]? seconds = null,
            string caller = "other")
        {
            var labels = $"caller={caller},method={method},route={route},status={status}";
            double[] Values(string name) => _samples.Where(s => s.Labels == labels && s.Name == "review.code_host.http." + name)
                .Select(s => s.Value).ToArray();

            Values("calls").ShouldBe(Enumerable.Repeat(1d, received.Length).ToArray(), labels);
            Values("response.size").ShouldBe(received.Select(v => (double)v).ToArray(), labels);
            Values("request.size").ShouldBe((sent ?? new long[received.Length]).Select(v => (double)v).ToArray(), labels);
            var elapsed = Values("duration");
            elapsed.Length.ShouldBe(received.Length);
            elapsed.ShouldAllBe(v => v >= 0 && double.IsFinite(v));
            if (seconds is not null)
                elapsed.ShouldBe(seconds);
        }

        public void CheckTotal(int calls) => _samples.Count.ShouldBe(4 * calls);
        public void Dispose() => _listener.Dispose();
    }

    /// <summary>GitHub #232: a package repo's tags (with their commits, paged) and its published releases, drafts left out.</summary>
    [Test]
    public async Task C232_tags_page_through_with_their_commits_and_releases_leave_out_drafts()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(0, 100).Select(i => "{\"name\":\"v1." + i + ".0\",\"commit\":{\"sha\":\"s" + i + "\"}}")) + "]";
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/identity/tags?per_page=100&page=1" => Json(HttpStatusCode.OK, firstPage),
            "/api/v3/repos/acme/identity/tags?per_page=100&page=2" => Json(HttpStatusCode.OK, """[{"name":"v0.9.0","commit":{"sha":"old"}}]"""),
            "/api/v3/repos/acme/identity/releases?per_page=30" => Json(HttpStatusCode.OK, """
                [{"tag_name":"v1.7.0","name":"1.7.0","body":"Let signed tokens through.","draft":false,"published_at":"2026-08-01T10:00:00Z"},
                 {"tag_name":"v1.8.0","name":"next","body":"wip","draft":true}]
                """),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);
        var repo = Target with { Repo = "acme/identity", PrNumber = null };

        var tags = await host.ListTagsAsync(repo, CancellationToken.None);
        var releases = await host.ListReleasesAsync(repo, CancellationToken.None);

        tags!.Count.ShouldBe(101, "a full page asks for the next one");
        (tags[0], tags[^1]).ShouldBe((new CodeHostTag("v1.0.0", "s0"), new CodeHostTag("v0.9.0", "old")));
        releases.ShouldBe([new CodeHostRelease("v1.7.0", "1.7.0", "Let signed tokens through.", new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc))]);
    }

    [Test]
    public async Task Review_requests_keep_the_requested_target_and_timeline_actor_across_pages()
    {
        const string pr = """
            {"number":42,"requested_reviewers":[{"login":"robot"}],"requested_teams":[{"slug":"reviewers"}]}
            """;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repositories/501/issues/42/timeline?per_page=100&page=1" =>
                Json(HttpStatusCode.OK, "[" + string.Join(",", Enumerable.Repeat("""{"event":"commented"}""", 100)) + "]"),
            "/api/v3/repositories/501/issues/42/timeline?per_page=100&page=2" => Json(HttpStatusCode.OK, """
                [{"event":"review_request_removed","actor":{"login":"lee"},"requested_reviewer":{"login":"robot"},"created_at":"2026-12-15T09:00:00Z"},
                 {"event":"review_requested","actor":{"login":"lee"},"requested_reviewer":{"login":"robot"},"created_at":"2026-12-15T10:00:00Z"},
                 {"event":"ready_for_review","actor":{"login":"dana"},"created_at":"2026-12-15T10:59:58Z"},
                 {"event":"ready_for_review","actor":null,"created_at":"2026-12-15T10:59:59Z"},
                 {"event":"review_requested","actor":{"login":"jo"},"requested_team":{"slug":"reviewers"},"created_at":"2026-12-15T11:00:00Z"}]
                """),
            var other => throw new InvalidOperationException(other),
        });
        ICodeHost host = Host(handler);
        var requests = await host.ListReviewRequestsAsync(Bound, default);
        var at = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        requests.ShouldBe([new(new("robot"), "lee", at), new(new(null, "reviewers"), "jo", at.AddHours(1))]);
        (await host.ListReadyForReviewAsync(Bound, default)).ShouldBe([new("dana", at.AddMinutes(59).AddSeconds(58))]);
        using var doc = System.Text.Json.JsonDocument.Parse(pr);
        GitHubCodeHost.ParseOpenPullRequest(doc.RootElement).RequestedReviewers.ShouldBe([new("robot"), new(null, "reviewers")]);
    }

    [Test]
    public async Task Template_evidence_reads_repository_metadata_and_pinned_check_results()
    {
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets" => Json(HttpStatusCode.OK, """{"default_branch":"trunk"}"""),
            "/api/v3/repos/acme/widgets/languages" => Json(HttpStatusCode.OK, """{"C#":123}"""),
            "/api/v3/repos/acme/widgets/commits/pinned/check-runs?per_page=100" => Json(HttpStatusCode.OK,
                """{"check_runs":[{"name":"unit","status":"completed","conclusion":"failure"}]}"""),
            "/api/v3/repos/acme/widgets/commits/pinned/status?per_page=100" => Json(HttpStatusCode.OK,
                """{"state":"failure","statuses":[{"context":"build","state":"success"}]}"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);
        var ct = CancellationToken.None;

        (await host.ReadTemplateEvidenceAsync(Target, CodeHostTemplateEvidence.DefaultBranch, "pinned", ct))!.Single().ShouldBe("trunk");
        (await host.ReadTemplateEvidenceAsync(Target, CodeHostTemplateEvidence.Languages, "pinned", ct))!.Single().ShouldBe("C#: 123");
        var checks = await host.ReadTemplateEvidenceAsync(Target, CodeHostTemplateEvidence.Checks, "pinned", ct);
        checks.ShouldNotBeNull();
        checks.ShouldContain("unit: completed failure");
        checks.ShouldContain("build: success");
    }

    /// <summary>
    /// GitHub #282: the checks on a head (check runs over statuses of the same name) and the base branch's required checks from its
    /// protection and its rulesets; a 403 on both leaves them unknown, a 404 on the protection is none only when GitHub says the branch is
    /// not protected (CARD-2534).
    /// </summary>
    [Test]
    public async Task C282_checks_read_check_runs_and_statuses_and_the_branch_required_checks()
    {
        var protection = HttpStatusCode.OK;
        var protectionMessage = "x";
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK, """
                {"check_runs":[
                  {"name":"build","status":"completed","conclusion":"success","html_url":"https://ci.example/build"},
                  {"name":"lint","status":"completed","conclusion":"failure","html_url":"https://ci.example/lint"},
                  {"name":"docs","status":"completed","conclusion":"skipped"},
                  {"name":"e2e","status":"in_progress","conclusion":null,"details_url":"https://ci.example/e2e"}]}
                """),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """
                {"state":"failure","statuses":[
                  {"context":"lint","state":"success"},
                  {"context":"deploy/preview","state":"pending","target_url":"https://deploy.example/1"},
                  {"context":"legacy-ci","state":"error"}]}
                """),
            "/api/v3/repos/acme/widgets/branches/release/v2/protection/required_status_checks" => protection == HttpStatusCode.OK
                ? Json(HttpStatusCode.OK, """{"contexts":["build","legacy-ci"],"checks":[{"context":"build","app_id":null}]}""")
                : Json(protection, $$"""{"message":"{{protectionMessage}}"}"""),
            "/api/v3/repos/acme/widgets/branches/release/v2" => Json(HttpStatusCode.Forbidden, "{}"),
            "/api/v3/repos/acme/widgets/rules/branches/release/v2?per_page=100" => protection == HttpStatusCode.Forbidden
                ? Json(HttpStatusCode.Forbidden, """{"message":"x"}""")
                : Json(HttpStatusCode.OK, """
                    [{"type":"pull_request"},{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"e2e"}]}}]
                    """),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler, AskProtectionEachTime);

        var read = await host.GetChecksAsync(Target, "release/v2", "head1", CancellationToken.None);

        read.ShouldNotBeNull();
        read.Checks.ShouldBe(
        [
            new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build", "success"),
            new CodeHostCheck("lint", CodeHostCheckState.Failed, "https://ci.example/lint", "failure"),
            new CodeHostCheck("docs", CodeHostCheckState.Passed, null, "skipped"),
            new CodeHostCheck("e2e", CodeHostCheckState.Pending, "https://ci.example/e2e", "in_progress"),
            new CodeHostCheck("deploy/preview", CodeHostCheckState.Pending, "https://deploy.example/1", "pending"),
            new CodeHostCheck("legacy-ci", CodeHostCheckState.Failed, null, "error"),
        ], "the check run named lint wins over the status of the same name");
        read.Required.ShouldBe(["build", "e2e", "legacy-ci"]);

        read.RequiredIncomplete.ShouldBeNull();

        protection = HttpStatusCode.NotFound;
        protectionMessage = "Branch not protected";
        var unprotected = await host.GetChecksAsync(Target, "release/v2", "head1", CancellationToken.None);
        unprotected!.Required.ShouldBe(["e2e"], "no protection: the rulesets only");
        unprotected.RequiredIncomplete.ShouldBeNull("GitHub says the branch is not protected");
        protectionMessage = "Required status checks not enabled";
        (await host.GetChecksAsync(Target, "release/v2", "head1", CancellationToken.None))!.RequiredIncomplete.ShouldBeNull("protected, no required checks");
        handler.Requests.ShouldNotContain(r => r.Uri.EndsWith("/branches/release/v2"), "success and both explicit 404s need no fallback");
        protection = HttpStatusCode.Forbidden;
        var neither = await host.GetChecksAsync(Target, "release/v2", "head1", CancellationToken.None);
        neither!.Required.ShouldBeNull("neither could be read");
        neither.RequiredIncomplete.ShouldNotBeNull();
    }

    /// <summary>
    /// CARD-2534: a check read GitHub refuses (403) or hides (404) is a failure, never "no checks"; a protection 403, or a 404 GitHub does
    /// not explain as an unprotected branch, leaves the required list incomplete when branch metadata is also unavailable.
    /// </summary>
    [Test]
    public async Task C2534_unreadable_checks_throw_and_an_unproven_protection_leaves_the_required_list_incomplete()
    {
        var runs = HttpStatusCode.Forbidden;
        var statuses = HttpStatusCode.OK;
        var protection = HttpStatusCode.Forbidden;
        var protectionMessage = "Resource not accessible by integration";
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => runs == HttpStatusCode.OK
                ? Json(HttpStatusCode.OK, """{"check_runs":[{"name":"build","status":"completed","conclusion":"failure"}]}""")
                : Json(runs, """{"message":"Resource not accessible by integration"}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => statuses == HttpStatusCode.OK
                ? Json(HttpStatusCode.OK, """{"state":"pending","statuses":[]}""")
                : Json(statuses, """{"message":"Resource not accessible by integration"}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(protection, $$"""{"message":"{{protectionMessage}}"}"""),
            "/api/v3/repos/acme/widgets/branches/main" => Json(HttpStatusCode.NotFound, "{}"),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler, AskProtectionEachTime);

        (await Should.ThrowAsync<CodeHostException>(() => host.GetChecksAsync(Target, "main", "head1", CancellationToken.None)))
            .StatusCode.ShouldBe(403, "check-runs 403 is not read as no checks");
        runs = HttpStatusCode.NotFound;
        (await Should.ThrowAsync<CodeHostException>(() => host.GetChecksAsync(Target, "main", "head1", CancellationToken.None))).StatusCode.ShouldBe(404);
        runs = HttpStatusCode.OK;
        statuses = HttpStatusCode.Forbidden;
        (await Should.ThrowAsync<CodeHostException>(() => host.GetChecksAsync(Target, "main", "head1", CancellationToken.None)))
            .StatusCode.ShouldBe(403, "a failed build already read is not discarded as no checks");
        statuses = HttpStatusCode.OK;

        var forbidden = await host.GetChecksAsync(Target, "main", "head1", CancellationToken.None);
        forbidden!.Required.ShouldBe([], "the rulesets were read");
        forbidden.RequiredIncomplete.ShouldNotBeNull("protection 403: classic-protection checks are invisible");
        forbidden.RequiredIncomplete.ShouldContain("HTTP 403");
        ReviewChecksWait.Evaluate(forbidden, ReviewChecksWait.For(new())).Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending,
            "the failed build may be required: never passed");
        // Review 40574444 D-1: RequiredChecks naming only ignored checks does not declare the list.
        ReviewChecksWait.Evaluate(forbidden, ReviewChecksWait.For(new() { RequiredChecks = ["antiphon/review"] })).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Pending, "antiphon/review is never awaited: the required list is still unknown");
        ReviewChecksWait.Evaluate(forbidden, ReviewChecksWait.For(new() { RequiredChecks = ["codecov/patch"], IgnoreChecks = ["codecov/*"] })).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Pending, "codecov/patch is ignored: the required list is still unknown");

        protection = HttpStatusCode.NotFound;
        protectionMessage = "Not Found";
        var hidden = await host.GetChecksAsync(Target, "main", "head1", CancellationToken.None);
        hidden!.RequiredIncomplete.ShouldNotBeNull("a bare 404 may hide a permission problem");
        hidden.RequiredIncomplete.ShouldContain("HTTP 404");
        handler.Requests.Count(r => r.Uri.EndsWith("/branches/main")).ShouldBe(2, "both permission failures try the branch once");
    }

    [Test]
    [Arguments(HttpStatusCode.Forbidden, """{"contexts":["build"]}""")]
    [Arguments(HttpStatusCode.NotFound, """{"checks":[{"context":"build","app_id":9}]}""")]
    public async Task C2557_hidden_protection_recovers_branch_checks_and_unions_rulesets(HttpStatusCode status, string required)
    {
        var handler = BranchHandler(status, ProtectedBranch(required));
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        read!.Required.ShouldBe(["build", "lint"]);
        read.RequiredIncomplete.ShouldBeNull();
        handler.Requests.Count(r => r.Uri.EndsWith("/branches/release/v2")).ShouldBe(1);
    }

    [Test]
    public async Task C2557_overlapping_branch_formats_and_rulesets_keep_every_distinct_context()
    {
        var handler = BranchHandler(HttpStatusCode.Forbidden, ProtectedBranch(
            """{"contexts":["build","lint"],"checks":[{"context":"build"},{"context":"deploy"}]}"""));
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        read!.Required.ShouldBe(["build", "deploy", "lint"]);
        read.RequiredIncomplete.ShouldBeNull();
    }

    [Test]
    public async Task C2557_an_authentication_failure_does_not_trigger_branch_recovery()
    {
        var handler = BranchHandler(HttpStatusCode.Unauthorized, ProtectedBranch("""{"contexts":["build"]}"""));
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        handler.Requests.ShouldNotContain(r => r.Uri.EndsWith("/branches/release/v2"));
        read!.RequiredIncomplete.ShouldContain("HTTP 401");
    }

    [Test]
    [Arguments(HttpStatusCode.Forbidden)]
    [Arguments(HttpStatusCode.NotFound)]
    public async Task C2557_recovered_names_survive_unavailable_rulesets(HttpStatusCode rules)
    {
        var handler = BranchHandler(HttpStatusCode.Forbidden, ProtectedBranch("""{"contexts":["build"]}"""), rules);
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        read!.Required.ShouldBe(["build"]);
        var state = ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new()));
        if (rules == HttpStatusCode.Forbidden)
        {
            read.RequiredIncomplete.ShouldBe("the rulesets of release/v2 could not be read: HTTP 403");
            state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending);
            state.Summary.ShouldContain("rulesets");
        }
        else
        {
            read.RequiredIncomplete.ShouldBeNull("older GitHub Enterprise without rulesets");
            state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed);
        }
    }

    [Test]
    [Arguments("not JSON")]
    [Arguments("[]")]
    [Arguments("""{"protection":{"required_status_checks":{"contexts":["build"]}}}""")]
    [Arguments("""{"protected":"true","protection":{"required_status_checks":{"contexts":["build"]}}}""")]
    [Arguments("""{"protected":true}""")]
    [Arguments("""{"protected":true,"protection":null}""")]
    [Arguments("""{"protected":true,"protection":{}}""")]
    public async Task C2557_unconfirmed_branch_protection_keeps_the_wait_unknown(string branch) =>
        await AssertUnknownBranchAsync(branch);

    [Test]
    [Arguments("null")]
    [Arguments("{}")]
    [Arguments("""{"contexts":"build","checks":[{"context":"lint"}]}""")]
    [Arguments("""{"contexts":["build"],"checks":{}}""")]
    [Arguments("""{"contexts":["build",null]}""")]
    [Arguments("""{"contexts":["build"," "]}""")]
    [Arguments("""{"checks":[{"context":"build"},42]}""")]
    [Arguments("""{"contexts":["build"],"checks":[{}]}""")]
    [Arguments("""{"checks":[{"context":""}]}""")]
    public async Task C2557_partial_or_empty_branch_checks_cannot_prove_the_required_list(string required) =>
        await AssertUnknownBranchAsync(ProtectedBranch(required));

    /// <summary>
    /// GitHub #306: the branch summary also shows that classic protection requires no check: an unprotected branch, or a protected one
    /// whose required status checks are off or listed empty. The protection's list is then empty and complete, the ruleset's check is
    /// awaited, and a green build approves with no RequiredChecks or WaitForChecks: off row.
    /// </summary>
    [Test]
    [Arguments("""{"protected":false}""")]
    [Arguments("""{"protected":false,"protection":{"required_status_checks":{"contexts":["build"]}}}""")]
    [Arguments("""{"protected":true,"protection":{"required_status_checks":{"enforcement_level":"off","contexts":["build"]}}}""")]
    [Arguments("""{"protected":true,"protection":{"required_status_checks":{"enforcement_level":"off"}}}""")]
    [Arguments("""{"protected":true,"protection":{"required_status_checks":{"contexts":[],"checks":[]}}}""")]
    [Arguments("""{"protected":true,"protection":{"required_status_checks":{"enforcement_level":"everyone","contexts":[]}}}""")]
    public async Task C306_a_branch_summary_showing_no_protection_required_check_completes_the_list(string branch)
    {
        var handler = BranchHandler(HttpStatusCode.NotFound, branch);
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        read!.Required.ShouldBe(["lint"], "the ruleset's check; the protection requires none");
        read.RequiredIncomplete.ShouldBeNull();
        ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new())).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed);
        handler.Requests.Count(r => r.Uri.EndsWith("/branches/release/v2")).ShouldBe(1);
    }

    private static async Task AssertUnknownBranchAsync(string branch)
    {
        var handler = BranchHandler(HttpStatusCode.NotFound, branch);
        var read = await Host(handler).GetChecksAsync(Bound, "release/v2", "head1", default);

        read!.Required.ShouldBe(["lint"], "only the ruleset is reliable");
        read.RequiredIncomplete.ShouldBe("the branch protection of release/v2 could not be read: HTTP 404");
        var state = ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new()));
        state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending);
        state.Summary.ShouldStartWith("CI unknown:");
        handler.Requests.Count(r => r.Uri.EndsWith("/branches/release/v2")).ShouldBe(1);
    }

    private static string ProtectedBranch(string required) =>
        """{"protected":true,"protection":{"required_status_checks":""" + required + "}}";

    private static FakeHandler BranchHandler(HttpStatusCode protection, string branch, HttpStatusCode rules = HttpStatusCode.OK) =>
        new(request =>
        {
            request.Method.ShouldBe(HttpMethod.Get);
            return request.RequestUri!.PathAndQuery switch
            {
                "/api/v3/repositories/501/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK, """{"check_runs":[]}"""),
                "/api/v3/repositories/501/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK,
                    """{"statuses":[{"context":"build","state":"success"},{"context":"lint","state":"success"}]}"""),
                "/api/v3/repositories/501/branches/release/v2/protection/required_status_checks" => Json(protection, """{"message":"Not Found"}"""),
                "/api/v3/repositories/501/branches/release/v2" => Json(HttpStatusCode.OK, branch),
                "/api/v3/repositories/501/rules/branches/release/v2?per_page=100" => Json(rules,
                    """[{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"lint"}]}}]"""),
                var other => throw new InvalidOperationException($"Unexpected request {other}"),
            };
        });

    /// <summary>
    /// GitHub #299: a token without admin gets 404 on the protection endpoint even on a protected branch (classic protection, no ruleset).
    /// The branch itself, read with read access, names the protection's required status checks, so the list is complete again: bot
    /// approval waits for them. An unprotected branch, or protection with <c>enforcement_level: off</c>, requires none; a branch that does
    /// not say, or that cannot be read, leaves the list incomplete as before.
    /// </summary>
    [Test]
    public async Task C299_a_protection_404_reads_the_required_checks_from_the_branch()
    {
        var branch = """
            {"name":"master","protected":true,"protection":{"enabled":true,"required_status_checks":{"enforcement_level":"everyone",
              "contexts":["widgets Build & Package (widgets)"],"checks":[{"context":"widgets Build & Package (widgets)","app_id":null},{"context":"lint"}]}}}
            """;
        var branchStatus = HttpStatusCode.OK;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK,
                """{"check_runs":[{"name":"widgets Build & Package (widgets)","status":"in_progress","conclusion":null}]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """{"state":"pending","statuses":[]}"""),
            "/api/v3/repos/acme/widgets/branches/master/protection/required_status_checks" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            "/api/v3/repos/acme/widgets/branches/master" => Json(branchStatus, branch),
            "/api/v3/repos/acme/widgets/rules/branches/master?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);

        var read = await host.GetChecksAsync(Target, "master", "head1", CancellationToken.None);
        read!.Required.ShouldBe(["lint", "widgets Build & Package (widgets)"]);
        read.RequiredIncomplete.ShouldBeNull("the branch named its protection's required checks");
        ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new())).Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending,
            "the required build is still running: no approval yet");

        branch = """{"name":"master","protected":false}""";
        var unprotected = await host.GetChecksAsync(Target, "master", "head1", CancellationToken.None);
        unprotected!.Required.ShouldBe([], "an unprotected branch requires nothing");
        unprotected.RequiredIncomplete.ShouldBeNull();

        branch = """{"name":"master","protected":true,"protection":{"enabled":true,"required_status_checks":{"enforcement_level":"off","contexts":["x"]}}}""";
        (await host.GetChecksAsync(Target, "master", "head1", CancellationToken.None))!.Required.ShouldBe([], "enforcement off: none required");

        branch = """{"name":"master","protected":true}""";
        var silent = await host.GetChecksAsync(Target, "master", "head1", CancellationToken.None);
        silent!.RequiredIncomplete.ShouldBe("the branch protection of master could not be read: HTTP 404", "the branch does not say");

        branchStatus = HttpStatusCode.NotFound;
        (await host.GetChecksAsync(Target, "master", "head1", CancellationToken.None))!.RequiredIncomplete.ShouldNotBeNull("the branch could not be read");
    }

    /// <summary>
    /// GitHub #306 (the #299 follow-up): a ruleset-only branch, read with a token without Administration: read. The protection endpoint
    /// answers 404, the branch says protected with its classic required status checks off, and the ruleset names the required check: the
    /// list is the ruleset's and complete, so no hand-written RequiredChecks row is needed.
    /// </summary>
    [Test]
    public async Task C306_a_ruleset_only_branch_behind_a_protection_404_has_a_complete_required_list_from_the_ruleset()
    {
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK,
                """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """{"state":"success","statuses":[]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            "/api/v3/repos/acme/widgets/branches/main" => Json(HttpStatusCode.OK,
                """{"name":"main","protected":true,"protection":{"enabled":false,"required_status_checks":{"enforcement_level":"off","contexts":[],"checks":[]}}}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK,
                """[{"type":"required_status_checks","parameters":{"required_status_checks":[{"context":"build"}]}}]"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var read = await Host(handler).GetChecksAsync(Target, "main", "head1", CancellationToken.None);
        read!.Required.ShouldBe(["build"]);
        read.RequiredIncomplete.ShouldBeNull("the branch read stands in for the refused protection read");
        ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new())).Verdict.ShouldBe(ReviewChecksWait.Verdict.Passed, "the required build passed");
    }

    /// <summary>
    /// GitHub #296: when GitHub refuses a pull request's diff, the run can rebuild it from <c>pulls/{n}/files</c>: each file's patch
    /// becomes a section, and a changed file GitHub sent no patch for (too large) is named as missing; a binary file (no lines) is not.
    /// </summary>
    [Test]
    public async Task GH296_the_patch_diff_rebuilds_each_file_from_its_patch_and_names_the_changed_files_without_one()
    {
        const string page = """
            [ { "filename": "src/Lease.cs", "status": "modified", "additions": 1, "deletions": 1, "patch": "@@ -1 +1 @@\n-old\n+new" },
              { "filename": "src/Huge.cs", "status": "added", "additions": 90000, "deletions": 0 },
              { "filename": "img/logo.png", "status": "added", "additions": 0, "deletions": 0 } ]
            """;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/pulls/42/files?per_page=100&page=1" => Json(HttpStatusCode.OK, page),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var patched = await Host(handler).GetPatchDiffAsync(Target, new CodeHostRange(new string('a', 40), new string('b', 40)), CancellationToken.None);

        patched.ShouldNotBeNull().Diff.ShouldBe("diff --git a/src/Lease.cs b/src/Lease.cs\n--- a/src/Lease.cs\n+++ b/src/Lease.cs\n@@ -1 +1 @@\n-old\n+new\n");
        patched.Missing.ShouldBe(["src/Huge.cs"]);
        handler.Requests.ShouldHaveSingleItem().Accept.ShouldBe(GitHubCodeHost.JsonMediaType);
    }

    /// <summary>
    /// CARD-2534 (Review 40574444 D-3, PC-4): the protection is readable but the rulesets answer 403 (no permission, or a secondary rate
    /// limit GitHub sends without <c>x-ratelimit-remaining: 0</c>): the checks only a ruleset requires are invisible, so the list is
    /// incomplete, naming the rulesets, and a passing protection-required build does not pass the wait.
    /// </summary>
    [Test]
    public async Task C2534_a_ruleset_403_with_a_readable_protection_leaves_the_required_list_incomplete()
    {
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK,
                """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """{"state":"success","statuses":[]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.OK,
                """{"contexts":["build"],"checks":[{"context":"build","app_id":null}]}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.Forbidden,
                """{"message":"You have exceeded a secondary rate limit."}"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var read = await Host(handler).GetChecksAsync(Target, "main", "head1", CancellationToken.None);

        read!.Required.ShouldBe(["build"], "the protection was read");
        read.RequiredIncomplete.ShouldBe("the rulesets of main could not be read: HTTP 403");
        var state = ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new()));
        state.Verdict.ShouldBe(ReviewChecksWait.Verdict.Pending, "a ruleset may require a check that has not reported: never passed");
        state.Summary.ShouldStartWith("CI unknown: cannot read the required checks (the rulesets of main could not be read: HTTP 403)");
        ReviewChecksWait.Evaluate(read, ReviewChecksWait.For(new() { RequiredChecks = ["build"] })).Verdict
            .ShouldBe(ReviewChecksWait.Verdict.Passed, "a declared RequiredChecks list is the required list");
    }

    [Test]
    public async Task Pull_request_and_paged_files_map_from_rest_with_the_token_and_enterprise_base_url()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(0, 100).Select(i =>
            $$"""{ "filename": "src/f{{i}}.cs", "status": "modified", "additions": 1, "deletions": 0 }""")) + "]";
        const string secondPage = """
            [ { "filename": "src/New.cs", "status": "renamed", "previous_filename": "src/Old.cs", "additions": 3, "deletions": 2 },
              { "filename": "docs/gone.md", "status": "removed", "additions": 0, "deletions": 9 } ]
            """;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/pulls/42" => Json(HttpStatusCode.OK, PullRequest),
            "/api/v3/repos/acme/widgets/pulls/42/files?per_page=100&page=1" => Json(HttpStatusCode.OK, firstPage),
            "/api/v3/repos/acme/widgets/pulls/42/files?per_page=100&page=2" => Json(HttpStatusCode.OK, secondPage),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);

        var pr = await host.GetPullRequestAsync(Target, CancellationToken.None);
        var files = await host.ListChangedFilesAsync(Target, new CodeHostRange(pr.BaseSha, pr.HeadSha), CancellationToken.None);

        var first = handler.Requests[0];
        first.Uri.ShouldBe("https://ghe.example/api/v3/repos/acme/widgets/pulls/42");
        first.Authorization.ShouldBe("Bearer tok-ghe");
        first.Accept.ShouldBe(GitHubCodeHost.JsonMediaType);
        first.ApiVersion.ShouldBe(GitHubCodeHost.ApiVersion);
        handler.Requests.Count.ShouldBe(3, "one PR read and two file pages; the short second page ends the listing");

        pr.Number.ShouldBe(42);
        pr.Title.ShouldBe("Release the lock after the save");
        pr.Description.ShouldBe("Fixes the stuck lease.");
        pr.AuthorLogin.ShouldBe("dana");
        pr.BaseRef.ShouldBe("main");
        pr.HeadRef.ShouldBe("fix/lock");
        pr.BaseSha.ShouldBe(new string('a', 40));
        pr.HeadSha.ShouldBe(new string('b', 40));
        pr.Url.ShouldBe("https://ghe.example/acme/widgets/pull/42");
        pr.State.ShouldBe(CodeHostPullRequestState.Merged);

        files.Count.ShouldBe(102);
        var renamed = files.Single(f => f.Path == "src/New.cs");
        renamed.Status.ShouldBe(CodeHostFileStatus.Renamed);
        renamed.PreviousPath.ShouldBe("src/Old.cs");
        (renamed.Additions, renamed.Deletions).ShouldBe((3, 2));
        files.Single(f => f.Path == "docs/gone.md").Status.ShouldBe(CodeHostFileStatus.Deleted);
    }

    [Test]
    public async Task A_304_reuses_the_cached_body_a_recheck_diffs_by_compare_and_errors_map_to_failure_kinds()
    {
        var calls = 0;
        var handler = new FakeHandler(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            if (path == "/api/v3/repos/acme/widgets/pulls/42")
            {
                calls++;
                if (r.Headers.TryGetValues("If-None-Match", out var tags) && tags.Single() == "\"pr-v1\"")
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                var ok = Json(HttpStatusCode.OK, PullRequest);
                ok.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"pr-v1\"");
                return ok;
            }

            return path switch
            {
                "/api/v3/repos/acme/widgets/compare/cccc...dddd" => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("diff --git a/x b/x\n", Encoding.UTF8, "text/plain") },
                "/api/v3/repos/acme/widgets/pulls/404" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
                "/api/v3/repos/acme/widgets/pulls/401" => Json(HttpStatusCode.Unauthorized, """{"message":"Bad credentials"}"""),
                "/api/v3/repos/acme/widgets/pulls/403" => Limited(),
                var other => throw new InvalidOperationException($"Unexpected request {other}"),
            };
        });
        var host = Host(handler);

        var fresh = await host.GetPullRequestAsync(Target, CancellationToken.None);
        var revalidated = await host.GetPullRequestAsync(Target, CancellationToken.None);
        calls.ShouldBe(2);
        revalidated.ShouldBe(fresh, "the 304 answers from the cached body");

        var diff = await host.GetDiffAsync(Target, new CodeHostRange("aaaa", "dddd", SinceSha: "cccc"), CancellationToken.None);
        diff.ShouldStartWith("diff --git");
        handler.Requests.Last().Accept.ShouldBe(GitHubCodeHost.DiffMediaType);

        (await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Target with { PrNumber = 404 }, CancellationToken.None)))
            .Kind.ShouldBe(CodeHostFailureKind.NotFound);
        var rejected = await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Target with { PrNumber = 401 }, CancellationToken.None));
        rejected.Kind.ShouldBe(CodeHostFailureKind.Rejected);
        rejected.Message.ShouldContain("Bad credentials");
        rejected.Message.ShouldNotContain("tok-ghe");
        (await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Target with { PrNumber = 403 }, CancellationToken.None)))
            .Kind.ShouldBe(CodeHostFailureKind.RateLimited);
    }

    [Test]
    public async Task An_app_host_signs_a_jwt_finds_the_installation_and_reuses_the_installation_token()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var tokenPosts = 0;
        string? jwt = null;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/installation" => Json(HttpStatusCode.OK, """{ "id": 7 }"""),
            "/api/v3/app/installations/7/access_tokens" when r.Method == HttpMethod.Post => Token(r),
            "/api/v3/repos/acme/widgets/pulls/42" => Json(HttpStatusCode.OK, PullRequest),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        HttpResponseMessage Token(HttpRequestMessage r)
        {
            tokenPosts++;
            jwt = r.Headers.Authorization!.Parameter;
            return Json(HttpStatusCode.Created, $$"""{ "token": "ghs_inst", "expires_at": "{{DateTimeOffset.UtcNow.AddHours(1):O}}" }""");
        }

        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost
        {
            Kind = ReviewHost.GitHub,
            BaseUrl = "https://ghe.example/api/v3/",
            Token = "pat-unused",
            App = new ReviewGitHubApp { AppId = "Iv23app", PrivateKey = rsa.ExportRSAPrivateKeyPem() },
        };
        var host = new GitHubCodeHost(new HttpClient(handler), Options.Create(settings), new CodeHostResponseCache(), new GitHubAppTokens());

        await host.GetPullRequestAsync(Target, CancellationToken.None);
        await host.GetPullRequestAsync(Target, CancellationToken.None);

        tokenPosts.ShouldBe(1, "the installation token is cached until near its expiry");
        handler.Requests.Where(q => q.Uri.EndsWith("/pulls/42")).ShouldAllBe(q => q.Authorization == "Bearer ghs_inst");
        var parts = jwt!.Split('.');
        parts.Length.ShouldBe(3);
        var payload = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(Pad(parts[1]))).RootElement;
        payload.GetProperty("iss").GetString().ShouldBe("Iv23app");
        (payload.GetProperty("exp").GetInt64() - payload.GetProperty("iat").GetInt64()).ShouldBeLessThanOrEqualTo(600, "GitHub refuses an app JWT valid for more than ten minutes");
        rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Convert.FromBase64String(Pad(parts[2])),
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1).ShouldBeTrue();

        static string Pad(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return s + new string('=', (4 - s.Length % 4) % 4);
        }
    }

    [Test]
    public async Task Polling_lists_page_open_prs_keep_only_pr_comments_and_post_on_the_conversation()
    {
        var firstPage = "[" + string.Join(",", Enumerable.Range(1, 100).Select(i =>
            $$"""{ "number": {{i}}, "title": "PR {{i}}", "draft": false, "user": { "login": "dana" }, "base": { "ref": "main" }, "head": { "sha": "h{{i}}" }, "labels": [] }""")) + "]";
        const string secondPage = """
            [ { "number": 101, "title": "Spike the lease timeout", "draft": true, "user": { "login": "lee" },
                "base": { "ref": "release/1.0", "sha": "bbbb" }, "head": { "ref": "spike", "sha": "cccc" },
                "labels": [ { "name": "antiphon:skip" }, { "name": "area/api" } ], "updated_at": "2026-11-23T11:30:00Z" } ]
            """;
        const string comments = """
            [ { "id": 9001, "html_url": "https://ghe.example/acme/widgets/pull/42#issuecomment-9001",
                "issue_url": "https://ghe.example/api/v3/repos/acme/widgets/issues/42", "user": { "login": "lee" },
                "author_association": "COLLABORATOR", "body": "/antiphon review focus on X", "created_at": "2026-11-23T10:05:00Z" },
              { "id": 9002, "html_url": "https://ghe.example/acme/widgets/issues/7#issuecomment-9002",
                "issue_url": "https://ghe.example/api/v3/repos/acme/widgets/issues/7", "user": { "login": "mallory" },
                "author_association": "NONE", "body": "/antiphon recheck", "created_at": "2026-11-23T10:06:00Z" },
              { "id": 9003, "html_url": "https://ghe.example/acme/widgets/issues/43#issuecomment-9003",
                "pull_request_url": "https://ghe.example/api/v3/repos/acme/widgets/pulls/43",
                "issue_url": "https://ghe.example/api/v3/repos/acme/widgets/issues/43", "user": { "login": "dana" },
                "author_association": "OWNER", "body": "Thanks!", "created_at": "2026-11-23T10:07:00Z" } ]
            """;
        var posted = new List<(string Path, string Body)>();
        var handler = new FakeHandler(r =>
        {
            var path = r.RequestUri!.PathAndQuery;
            if (r.Method == HttpMethod.Post)
                posted.Add((path, r.Content!.ReadAsStringAsync().GetAwaiter().GetResult()));
            return path switch
            {
                "/api/v3/repos/acme/widgets/pulls?state=open&per_page=100&page=1" => Json(HttpStatusCode.OK, firstPage),
                "/api/v3/repos/acme/widgets/pulls?state=open&per_page=100&page=2" => Json(HttpStatusCode.OK, secondPage),
                "/api/v3/repos/acme/widgets/issues/comments?since=2026-11-23T10:00:00Z&per_page=100&page=1" => Json(HttpStatusCode.OK, comments),
                "/api/v3/repositories/501/issues/42/comments" => Json(HttpStatusCode.Created,
                    """{ "id": 9100, "html_url": "https://ghe.example/acme/widgets/pull/42#issuecomment-9100" }"""),
                "/api/v3/repositories/501/issues/comments/9001/reactions" => Json(HttpStatusCode.Created, """{ "id": 1, "content": "eyes" }"""),
                var other => throw new InvalidOperationException($"Unexpected request {r.Method} {other}"),
            };
        });
        var host = Host(handler);
        var repo = Target with { PrNumber = null };

        var prs = await host.ListOpenPullRequestsAsync(repo, CancellationToken.None);
        var listed = await host.ListConversationCommentsAsync(repo, new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        var reply = await host.PostConversationCommentAsync(Bound, "Round 2 queued.", CancellationToken.None);
        await host.AddCommentReactionAsync(Bound, "9001", "eyes", CancellationToken.None);

        (host.Capabilities.CanListPullRequests, host.Capabilities.CanPostConversation).ShouldBe((true, true));
        prs.Count.ShouldBe(101, "a full first page asks for the second");
        prs[0].ShouldBe(prs[0] with { Number = 1, Title = "PR 1", AuthorLogin = "dana", IsDraft = false, BaseRef = "main", HeadSha = "h1" });
        prs[0].Labels.ShouldBeEmpty();
        var spike = prs.Single(p => p.Number == 101);
        (spike.Title, spike.AuthorLogin, spike.IsDraft, spike.BaseRef, spike.HeadSha).ShouldBe(("Spike the lease timeout", "lee", true, "release/1.0", "cccc"));
        spike.Labels.ShouldBe(["antiphon:skip", "area/api"]);
        spike.UpdatedAt.ShouldBe(new DateTime(2026, 11, 23, 11, 30, 0, DateTimeKind.Utc));

        listed.Select(c => c.Id).ShouldBe(["9001", "9003"], "9002 is on an issue, not a PR");
        var command = listed[0];
        (command.PrNumber, command.AuthorLogin, command.AuthorAssociation, command.Body).ShouldBe((42, "lee", "COLLABORATOR", "/antiphon review focus on X"));
        command.CreatedAt.ShouldBe(new DateTime(2026, 11, 23, 10, 5, 0, DateTimeKind.Utc));
        listed[1].PrNumber.ShouldBe(43, "the PR number of a comment whose html_url names the issue comes from pull_request_url");

        reply.CommentId.ShouldBe("9100");
        posted.Count.ShouldBe(2);
        posted[0].Path.ShouldBe("/api/v3/repositories/501/issues/42/comments");
        System.Text.Json.JsonDocument.Parse(posted[0].Body).RootElement.GetProperty("body").GetString().ShouldBe("Round 2 queued.");
        System.Text.Json.JsonDocument.Parse(posted[1].Body).RootElement.GetProperty("content").GetString().ShouldBe("eyes");
        handler.Requests.ShouldAllBe(q => q.Authorization == "Bearer tok-ghe");
    }

    [Test]
    public async Task A_merge_is_pinned_to_the_approved_head_and_a_moved_head_is_refused()
    {
        var head = new string('b', 40);
        string? body = null;
        var handler = new FakeHandler(r =>
        {
            r.Method.ShouldBe(HttpMethod.Put);
            r.RequestUri!.PathAndQuery.ShouldBe("/api/v3/repositories/501/pulls/42/merge");
            body = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("sha").GetString() == head
                ? Json(HttpStatusCode.OK, """{ "sha": "cccccccccccccccccccccccccccccccccccccccc", "merged": true, "message": "Pull Request successfully merged" }""")
                : Json(HttpStatusCode.Conflict, """{ "message": "Head branch was modified. Review and try the merge again." }""");
        });
        var host = Host(handler);
        host.Capabilities.CanMerge.ShouldBeTrue();

        var merged = await host.MergeAsync(Bound, head, "rebase", CancellationToken.None);

        merged.ShouldBe(new CodeHostMerge(true, new string('c', 40), "Pull Request successfully merged"));
        using (var sent = System.Text.Json.JsonDocument.Parse(body!))
        {
            sent.RootElement.GetProperty("sha").GetString().ShouldBe(head);
            sent.RootElement.GetProperty("merge_method").GetString().ShouldBe("rebase");
            sent.RootElement.TryGetProperty("commit_message", out _).ShouldBeFalse();
        }

        var refused = await Should.ThrowAsync<CodeHostException>(() => host.MergeAsync(Bound, new string('d', 40), "rebase", CancellationToken.None));
        refused.StatusCode.ShouldBe(409);
        refused.Message.ShouldContain("Head branch was modified");
        handler.Requests.Count.ShouldBe(2, "a 409 is not retried; only 405 (mergeability not computed yet) is");

        // GitHub #68: a merge with its commit's title and message (the layer re-merge's justification).
        (await ((ICodeHost)host).MergeAsync(Bound, head, "squash", new CodeHostMergeCommit("Title (#42)", "Why.\n\nDetails."), CancellationToken.None))
            .Merged.ShouldBeTrue();
        using (var sent = System.Text.Json.JsonDocument.Parse(body!))
        {
            (sent.RootElement.GetProperty("commit_title").GetString(), sent.RootElement.GetProperty("commit_message").GetString())
                .ShouldBe(("Title (#42)", "Why.\n\nDetails."));
        }
    }

    [Test]
    public async Task Collaborator_grants_require_the_authenticated_issuer_and_account_id()
    {
        var first = new Uri("https://first.example/api/v3/");
        var second = new Uri("https://second.example/api/v3/");
        var firstAccount = new GitHubSignInUser(81, "reviewer", null, first);
        var secondAccount = new GitHubSignInUser(82, "reviewer", null, second);
        var firstRepo = Target with { HostId = "first" };
        var secondRepo = Target with { HostId = "second" };
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["first"] = new ReviewCodeHost { BaseUrl = first.AbsoluteUri, Token = "fixture-first" };
        settings.Hosts["second"] = new ReviewCodeHost { BaseUrl = second.AbsoluteUri, Token = "fixture-second" };
        var handler = new FakeHandler(request => Json(HttpStatusCode.OK, (request.RequestUri!.Host, request.RequestUri.AbsolutePath) switch
        {
            ("first.example", "/api/v3/repos/acme/widgets" or "/api/v3/repos/acme/renamed") => """{"id":501}""",
            ("second.example", "/api/v3/repos/acme/widgets") => """{"id":501}""",
            ("first.example", "/api/v3/repositories/501/collaborators/reviewer/permission") =>
                """{"permission":"write","user":{"id":81,"login":"reviewer"}}""",
            ("second.example", "/api/v3/repositories/501/collaborators/reviewer/permission") =>
                """{"permission":"read","user":{"id":82,"login":"reviewer"}}""",
            _ => throw new InvalidOperationException("Unexpected repository or issuer."),
        }));
        using var http = new HttpClient(handler);
        var host = new GitHubCodeHost(http, Options.Create(settings), new CodeHostResponseCache());

        var firstGrant = await host.GetRepoPermissionAsync(firstRepo, firstAccount, default);
        firstGrant.ShouldBe(new ReviewRepositoryPermission(new CodeHostRepositoryIdentity(first, 501), "write"));
        var secondGrant = await host.GetRepoPermissionAsync(secondRepo, secondAccount, default);
        secondGrant.ShouldBe(new ReviewRepositoryPermission(new CodeHostRepositoryIdentity(second, 501), "read"));
        (await host.GetRepoPermissionAsync(firstRepo, secondAccount, default)).ShouldBeNull();
        (await host.GetRepoPermissionAsync(secondRepo, firstAccount, default)).ShouldBeNull();
        handler.Requests.Count.ShouldBe(4);

        (await host.GetRepoPermissionAsync(firstRepo with { Repo = "acme/renamed" }, firstAccount, default)).ShouldBe(firstGrant);
        (await host.GetRepoPermissionAsync(firstRepo, firstAccount with { Id = 99 }, default)).ShouldBeNull();
    }

    [Test]
    public async Task A_login_permission_prefers_the_role_name_and_is_null_for_an_unknown_login()
    {
        // GitHub #96 (CARD-2196): GitHub's legacy "permission" folds maintain into write and triage into read; role_name keeps them.
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repos/acme/widgets" => Json(HttpStatusCode.OK, """{"id":501}"""),
            "/api/v3/repositories/501/collaborators/keeper/permission" =>
                Json(HttpStatusCode.OK, """{"permission":"write","role_name":"maintain","user":{"login":"keeper"}}"""),
            "/api/v3/repositories/501/collaborators/sorter/permission" =>
                Json(HttpStatusCode.OK, """{"permission":"read","role_name":"triage","user":{"login":"sorter"}}"""),
            "/api/v3/repositories/501/collaborators/custom/permission" =>
                Json(HttpStatusCode.OK, """{"permission":"write","role_name":"release-manager","user":{"login":"custom"}}"""),
            "/api/v3/repositories/501/collaborators/ghost/permission" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);

        (await host.GetLoginPermissionAsync(Target, "keeper", default)).ShouldBe("maintain");
        (await host.GetLoginPermissionAsync(Target, "sorter", default)).ShouldBe("triage");
        (await host.GetLoginPermissionAsync(Target, "custom", default)).ShouldBe("write", "a custom role falls back to the base permission");
        (await host.GetLoginPermissionAsync(Target, "ghost", default)).ShouldBeNull("a 404 is no permission, not an error");
    }

    /// <summary>
    /// GitHub #356: GitHub answers a status write from an account with read access with 404. The host reads the reviewer account's
    /// permission once and, below write, remembers that statuses cannot be posted there; with write (or an unknown permission) it
    /// remembers nothing and each write is tried as before.
    /// </summary>
    [Test]
    [Arguments("read", true)]
    [Arguments("triage", true)]
    [Arguments("write", false)]
    [Arguments(null, false)]
    public async Task A_status_write_refused_for_a_read_only_reviewer_is_remembered_for_the_repository(string? permission, bool remembered)
    {
        var repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501);
        var target = Target with { Repository = repository };
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repositories/501/statuses/fixture-head" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            "/api/v3/user" => Json(HttpStatusCode.OK, """{"login":"review-bot"}"""),
            "/api/v3/repos/acme/widgets" or "/api/v3/repositories/501" => Json(HttpStatusCode.OK, """{"id":501}"""),
            "/api/v3/repositories/501/collaborators/review-bot/permission" => permission is null
                ? Json(HttpStatusCode.NotFound, """{"message":"Not Found"}""")
                : Json(HttpStatusCode.OK, $$$"""{"permission":"{{{permission}}}","user":{"login":"review-bot"}}"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);
        (await host.StatusWritesRefusedAsync(target, default)).ShouldBeNull("nothing was refused yet");

        var refused = await Should.ThrowAsync<CodeHostException>(() => host.SetCommitStatusAsync(target, "fixture-head",
            new CodeHostCommitStatus("antiphon/review", CodeHostStatusState.Pending, "Reviewing", TargetUrl: null), default));
        refused.StatusCode.ShouldBe(404, "the refusal itself still reaches the caller");

        var reason = await host.StatusWritesRefusedAsync(target, default);
        if (remembered)
        {
            reason.ShouldNotBeNull();
            reason.ShouldContain($"review-bot has {permission} access to acme/widgets");
            reason.ShouldContain("grant it write access");
        }
        else
            reason.ShouldBeNull();
        handler.Requests.Count(r => r.Uri.Contains("/permission", StringComparison.Ordinal)).ShouldBe(1, "the permission is read once");
        (await host.StatusWritesRefusedAsync(target with { Repo = "acme/other" }, default)).ShouldBeNull("another repository is unaffected");
    }

    /// <summary>GitHub #357: a 422's <c>errors</c> entries are kept in the failure text, not just GitHub's top-level message.</summary>
    [Test]
    public void A_422_failure_text_names_the_errors_GitHub_returned()
    {
        GitHubCodeHost.ErrorText("""{"message":"Unprocessable Entity","errors":[{"resource":"PullRequestReviewComment","field":"line","code":"invalid","message":"Line could not be resolved"},"Pull request review thread path is invalid"],"documentation_url":"https://docs.github.com"}""")
            .ShouldBe("Unprocessable Entity (PullRequestReviewComment line invalid: Line could not be resolved; Pull request review thread path is invalid)");
        GitHubCodeHost.ErrorText("""{"message":"Not Found"}""").ShouldBe("Not Found");
        GitHubCodeHost.ErrorText("""{"message":"Validation Failed","errors":[]}""").ShouldBe("Validation Failed");
        var many = "{\"message\":\"Unprocessable Entity\",\"errors\":[" + string.Join(",", Enumerable.Repeat("\"" + new string('x', 100) + "\"", 10)) + "]}";
        GitHubCodeHost.ErrorText(many).Length.ShouldBe(600, "capped");
    }

    [Test]
    public async Task A_status_refusal_is_not_remembered_when_StatusRefusedHours_is_zero()
    {
        var repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501);
        var target = Target with { Repository = repository };
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repositories/501/statuses/fixture-head" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler, new ReviewCodeHostCallSettings { StatusRefusedHours = 0 });

        await Should.ThrowAsync<CodeHostException>(() => host.SetCommitStatusAsync(target, "fixture-head",
            new CodeHostCommitStatus("antiphon/review", CodeHostStatusState.Pending, "Reviewing", TargetUrl: null), default));
        (await host.StatusWritesRefusedAsync(target, default)).ShouldBeNull();
        handler.Requests.Count.ShouldBe(1, "no permission read");
    }

    [Test]
    public async Task A_stored_repository_identity_pins_the_provider_target_after_a_rename()
    {
        var repository = new CodeHostRepositoryIdentity(new Uri("https://ghe.example/api/v3/"), 501);
        var target = Target with { Repo = "acme/old-widgets", Repository = repository };
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repositories/501/pulls/42" => Json(HttpStatusCode.OK,
                PullRequest.Replace("\"base\": {", "\"base\": { \"repo\": { \"id\": 501 }, ", StringComparison.Ordinal)),
            "/api/v3/repositories/501/statuses/fixture-head" => Json(HttpStatusCode.Created, "{}"),
            _ => throw new InvalidOperationException("The request was not pinned to its repository."),
        });
        var host = Host(handler);

        (await host.GetPullRequestAsync(target, default)).Repository.ShouldBe(repository);
        await host.SetCommitStatusAsync(target, "fixture-head",
            new CodeHostCommitStatus("fixture", CodeHostStatusState.Success, "Reviewed", TargetUrl: null), default);
        var otherIssuer = repository with { Issuer = new Uri("https://other.example/api/v3/") };
        await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(target with { Repository = otherIssuer }, default));
        handler.Requests.Count.ShouldBe(2);
    }

    /// <summary>
    /// GH-56 S1 (D-3): a target with no repository identity captured at intake (a run from before
    /// 2026-11-29) is addressed only by its mutable slug, so every write is refused before any request.
    /// </summary>
    [Test]
    public async Task Write_without_captured_repository_identity_sends_nothing()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, "{}"));
        var host = Host(handler);
        var head = new string('b', 40);
        var writes = new (string Name, Func<Task> Write)[]
        {
            ("post review", () => host.PostReviewAsync(Target, new CodeHostReview(head, "summary", []), default)),
            ("resolve thread", () => host.ResolveThreadAsync(Target, "PRRT_fixture", default)),
            ("reply to thread", () => host.ReplyToThreadAsync(Target, "5001", "reply", default)),
            ("commit status", () => host.SetCommitStatusAsync(Target, head,
                new CodeHostCommitStatus("fixture", CodeHostStatusState.Pending, "pending", TargetUrl: null), default)),
            ("approve", () => host.ApproveAsync(Target, head, "approved", default)),
            ("update branch", () => host.UpdateBranchAsync(Target, head, default)),
            ("merge", () => host.MergeAsync(Target, head, "rebase", default)),
            ("conversation comment", () => host.PostConversationCommentAsync(Target, "reply", default)),
            ("reaction", () => host.AddCommentReactionAsync(Target, "9001", "eyes", default)),
        };

        foreach (var (name, write) in writes)
        {
            var refused = await Should.ThrowAsync<CodeHostException>(write, $"{name} without a captured repository identity");
            refused.Kind.ShouldBe(CodeHostFailureKind.Rejected, name);
        }

        handler.Requests.ShouldBeEmpty("a write with no captured repository identity never reaches GitHub");
    }

    [Test]
    public async Task The_posting_login_is_the_configured_one_else_the_app_bot_else_the_token_owner_looked_up_once()
    {
        // CARD-2219: the thread sync tells Antiphon's own threads by this login.
        var tokenHandler = new FakeHandler(r => r.RequestUri!.PathAndQuery == "/api/v3/user"
            ? Json(HttpStatusCode.OK, """{ "login": "review-machine" }""")
            : throw new InvalidOperationException($"Unexpected request {r.RequestUri}"));
        var tokenHost = Host(tokenHandler);
        (await tokenHost.GetPostingLoginAsync(Bound, CancellationToken.None)).ShouldBe("review-machine");
        (await tokenHost.GetPostingLoginAsync(Bound, CancellationToken.None)).ShouldBe("review-machine");
        tokenHandler.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer tok-ghe");

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var appHandler = new FakeHandler(r => r.RequestUri!.PathAndQuery == "/api/v3/app"
            ? Json(HttpStatusCode.OK, """{ "id": 9, "slug": "acme-reviewer" }""")
            : throw new InvalidOperationException($"Unexpected request {r.RequestUri}"));
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost
        {
            Kind = ReviewHost.GitHub,
            BaseUrl = "https://ghe.example/api/v3/",
            App = new ReviewGitHubApp { AppId = "Iv23app", PrivateKey = rsa.ExportRSAPrivateKeyPem() },
        };
        var appHost = new GitHubCodeHost(new HttpClient(appHandler), Options.Create(settings), new CodeHostResponseCache(), new GitHubAppTokens());
        (await appHost.GetPostingLoginAsync(Bound, CancellationToken.None)).ShouldBe("acme-reviewer[bot]");

        settings.Hosts["ghe"].PostingLogin = " configured[bot] ";
        var configured = new GitHubCodeHost(new HttpClient(appHandler), Options.Create(settings), new CodeHostResponseCache(), new GitHubAppTokens());
        (await configured.GetPostingLoginAsync(Bound, CancellationToken.None)).ShouldBe("configured[bot]");
        appHandler.Requests.Count.ShouldBe(1, "a configured login needs no lookup");
    }

    [Test]
    public async Task C343_the_review_requirement_reads_the_review_decision_and_the_largest_required_approval_count()
    {
        // GitHub #343: the ruleset's pull_request rule names the count; branch protection needs admin to read, so its 403 is passed over.
        string? decision = "REVIEW_REQUIRED";
        var rules = """[ { "type": "deletion" }, { "type": "pull_request", "parameters": { "required_approving_review_count": 2, "require_code_owner_review": true } } ]""";
        var protection = Json(HttpStatusCode.Forbidden, """{"message":"Must have admin rights to Repository."}""");
        HttpResponseMessage Respond(HttpRequestMessage r) => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repositories/501/pulls/42" => Json(HttpStatusCode.OK,
                """{ "node_id": "PR_kw42", "html_url": "https://ghe.example/acme/widgets/pull/42" }"""),
            "/api/graphql" => Json(HttpStatusCode.OK, decision is null
                ? """{ "data": { "node": { "reviewDecision": null } } }"""
                : $$"""{ "data": { "node": { "reviewDecision": "{{decision}}" } } }"""),
            "/api/v3/repositories/501/rules/branches/release/1.2" => Json(HttpStatusCode.OK, rules),
            "/api/v3/repositories/501/branches/release/1.2/protection/required_pull_request_reviews" => protection,
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        };

        var host = Host(new FakeHandler(Respond));
        (await host.GetReviewRequirementAsync(Bound, "release/1.2", CancellationToken.None))
            .ShouldBe(new CodeHostReviewRequirement(2, true, false, "https://ghe.example/acme/widgets/pull/42"));

        // Branch protection readable and asking for more: its count wins; an APPROVED decision satisfies it.
        (decision, rules) = ("APPROVED", "[]");
        protection = Json(HttpStatusCode.OK, """{ "required_approving_review_count": 3, "require_code_owner_reviews": false }""");
        (await Host(new FakeHandler(Respond)).GetReviewRequirementAsync(Bound, "release/1.2", CancellationToken.None))
            .ShouldBe(new CodeHostReviewRequirement(3, false, true, "https://ghe.example/acme/widgets/pull/42"));

        // Nothing requires a review: no decision, no rule, no protection.
        decision = null;
        protection = Json(HttpStatusCode.NotFound, """{"message":"Branch not protected"}""");
        (await Host(new FakeHandler(Respond)).GetReviewRequirementAsync(Bound, "release/1.2", CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task The_bots_approval_at_the_head_is_found_and_others_are_not()
    {
        // GitHub #209: bot-approve and publish-dry-run skip a second approval of the same head.
        const string head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/user" => Json(HttpStatusCode.OK, """{ "login": "review-machine" }"""),
            "/api/v3/repositories/501/pulls/42/reviews?per_page=100&page=1" => Json(HttpStatusCode.OK, $$"""
                [ { "id": 1, "state": "APPROVED", "commit_id": "{{head}}", "user": { "login": "dana" } },
                  { "id": 2, "state": "COMMENTED", "commit_id": "{{head}}", "user": { "login": "review-machine" } },
                  { "id": 3, "state": "APPROVED", "commit_id": "cccccccccccccccccccccccccccccccccccccccc", "user": { "login": "review-machine" } },
                  { "id": 4, "state": "APPROVED", "commit_id": "{{head}}", "user": { "login": "Review-Machine" },
                    "html_url": "https://ghe.example/acme/widgets/pull/42#pullrequestreview-4" } ]
                """),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        var host = Host(handler);

        var found = await host.FindApprovalAsync(Bound, head, CancellationToken.None);
        found.ShouldNotBeNull();
        (found.ReviewId, found.Url).ShouldBe(("4", "https://ghe.example/acme/widgets/pull/42#pullrequestreview-4"));
        (await host.FindApprovalAsync(Bound, new string('e', 40), CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task C2609_incomplete_approval_history(CancellationToken ct)
    {
        var head = new string('b', 40);
        const string miss = """{"state":"COMMENTED"}""";
        var match = $$"""{"id":1000,"state":"APPROVED","commit_id":"{{head}}","user":{"login":"review-machine"} }""";
        var first99 = string.Join(",", Enumerable.Repeat(miss, 99));
        var full = $"[{first99},{miss}]";
        var posts = 0;

        GitHubCodeHost History(string lastPage, List<int> pages) => Host(new FakeHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/v3/user")
                return Json(HttpStatusCode.OK, """{"login":"review-machine"}""");
            if (uri.AbsolutePath == "/api/v3/repositories/501/pulls/42")
                return Json(HttpStatusCode.OK, PullRequest);
            uri.AbsolutePath.ShouldBe("/api/v3/repositories/501/pulls/42/reviews", "history-target");
            if (request.Method == HttpMethod.Post)
            {
                posts++;
                return Json(HttpStatusCode.OK, "{}");
            }
            request.Method.ShouldBe(HttpMethod.Get, "history-read");
            var query = QueryHelpers.ParseQuery(uri.Query);
            query["per_page"].ToString().ShouldBe("100", "history-size");
            var page = int.Parse(query["page"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            pages.Add(page);
            return Json(HttpStatusCode.OK, page == 10 ? lastPage : full);
        }));

        async Task<(CodeHostExistingApproval? Match, CodeHostException? Error)> LookupAsync(string lastPage)
        {
            var pages = new List<int>();
            var host = History(lastPage, pages);
            CodeHostExistingApproval? found = null;
            CodeHostException? error = null;
            try
            {
                found = await host.FindApprovalAsync(Bound, head, ct);
            }
            catch (CodeHostException ex)
            {
                error = ex;
            }
            pages.ShouldBe(Enumerable.Range(1, 10), "history-pages");
            posts.ShouldBe(0, "lookup-posts");
            return (found, error);
        }

        var hit = await LookupAsync($"[{first99},{match}]");
        (hit.Match?.ReviewId).ShouldBe("1000", "last-hit");
        hit.Error.ShouldBeNull("last-error");
        var shortPage = await LookupAsync($"[{first99}]");
        shortPage.Error.ShouldBeNull("short-miss");
        shortPage.Match.ShouldBeNull("short-result");
        var incomplete = await LookupAsync(full);
        (incomplete.Error?.Kind).ShouldBe(CodeHostFailureKind.TooLarge, "full-history");
        incomplete.Match.ShouldBeNull("full-result");

        // Even when the peer would accept the write, an inconclusive lookup must stop the gate from voting.
        var callerPages = new List<int>();
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton(Options.Create(new ReviewSettings()))
            .AddSingleton(Options.Create(new ReviewPolicySettings { GateApprovePostsReview = "review" }))
            .AddSingleton(Router(History(full, callerPages)))
            .BuildServiceProvider();
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub, Repo = Bound.Repo, PrNumber = Bound.PrNumber,
                ProviderRepositoryKey = Bound.Repository!.Key, HeadSha = head,
            },
        };
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration { HeadSha = head },
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        var result = await ReviewGateApprovalReview.PostAsync(walk, ReviewGateKind.ApprovalGate, "lee", "", [], ct);
        callerPages.ShouldBe(Enumerable.Range(1, 10), "unknown-pages");
        posts.ShouldBe(0, "unknown-posts");
        result.ShouldBe($"not posted: {incomplete.Error!.Message}", "unknown-result");
    }

    [Test]
    public async Task A_source_range_with_slashed_refs_is_compared_and_diffed_at_the_same_path()
    {
        // GitHub #95: RefTemplate release/{version} gives refs with a slash; the compare and the diff must name them alike.
        var paths = new List<string>();
        var handler = new FakeHandler(r =>
        {
            paths.Add(r.RequestUri!.AbsolutePath);
            return r.RequestUri.AbsolutePath == "/api/v3/repos/acme/orders/compare/release/1.2...release/1.3"
                ? Json(HttpStatusCode.OK, r.Headers.Accept.Single().MediaType == GitHubCodeHost.DiffMediaType
                    ? "diff --git a/src/A.cs b/src/A.cs\n"
                    : """{ "ahead_by": 2, "behind_by": 0, "merge_base_commit": { "sha": "m" }, "files": [] }""")
                : Json(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
        });
        var host = Host(handler);
        var source = new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/orders", null);

        var comparison = await host.CompareAsync(source, "release/1.2", "release/1.3", CancellationToken.None);
        var diff = await host.GetDiffAsync(source, new CodeHostRange("release/1.2", "release/1.3"), CancellationToken.None);

        comparison.AheadBy.ShouldBe(2);
        diff.ShouldStartWith("diff --git a/src/A.cs");
        paths.Distinct().ShouldHaveSingleItem().ShouldBe("/api/v3/repos/acme/orders/compare/release/1.2...release/1.3");
    }

    [Test]
    public async Task C259_a_pinned_range_on_a_pr_lists_files_and_diffs_by_compare_not_from_the_prs_current_head()
    {
        // GitHub #259: an eval case pinned to an older head of a merged PR; pulls/42 answers for the PR's final head, so a pinned range compares.
        var paths = new List<string>();
        var handler = new FakeHandler(r =>
        {
            paths.Add(r.RequestUri!.AbsolutePath);
            var diff = r.Headers.Accept.Single().MediaType == GitHubCodeHost.DiffMediaType;
            return r.RequestUri.AbsolutePath switch
            {
                "/api/v3/repos/acme/widgets/compare/base...first" => Json(HttpStatusCode.OK, diff
                    ? "diff --git a/src/First.cs b/src/First.cs\n"
                    : """{ "files": [ { "filename": "src/First.cs", "status": "modified", "additions": 1, "deletions": 0 } ] }"""),
                "/api/v3/repos/acme/widgets/pulls/42" => Json(HttpStatusCode.OK, "diff --git a/src/Final.cs b/src/Final.cs\n"),
                "/api/v3/repos/acme/widgets/pulls/42/files" => Json(HttpStatusCode.OK,
                    """[ { "filename": "src/Final.cs", "status": "modified", "additions": 3, "deletions": 1 } ]"""),
                _ => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            };
        });
        var host = Host(handler);
        var range = new CodeHostRange("base", "first");
        var pinned = Target with { PinnedRange = true };

        (await host.ListChangedFilesAsync(pinned, range, CancellationToken.None)).ShouldHaveSingleItem().Path.ShouldBe("src/First.cs");
        (await host.GetDiffAsync(pinned, range, CancellationToken.None)).ShouldStartWith("diff --git a/src/First.cs");
        paths.Distinct().ShouldHaveSingleItem().ShouldBe("/api/v3/repos/acme/widgets/compare/base...first");

        // Not pinned, the whole PR still reads its own endpoints (they page past compare's 300-file cap).
        (await host.ListChangedFilesAsync(Target, range, CancellationToken.None)).ShouldHaveSingleItem().Path.ShouldBe("src/Final.cs");
        (await host.GetDiffAsync(Target, range, CancellationToken.None)).ShouldStartWith("diff --git a/src/Final.cs");
    }

    [Test]
    [Timeout(20_000)]
    public Task ParseFile_reads_subproject_commit_lines(CancellationToken ct)
    {
        // CARD-2418 S4 (GitHub #95, D-4): a submodule's patch is a removed and an added "Subproject commit {40 hex}" line;
        // ParseFile keeps those two SHAs. The patch is pull request content, so anything else gives none.
        const string from = "0123456789abcdef0123456789abcdef01234567", to = "89abcdef0123456789abcdef0123456789abcdef";
        static CodeHostChangedFile Parse(string status, string? patch)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(patch is null
                ? new Dictionary<string, object?> { ["filename"] = "vendor/orders", ["status"] = status, ["additions"] = 1, ["deletions"] = 1 }
                : new Dictionary<string, object?> { ["filename"] = "vendor/orders", ["status"] = status, ["additions"] = 1, ["deletions"] = 1, ["patch"] = patch });
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return GitHubCodeHost.ParseFile(doc.RootElement);
        }

        var gitlink = Parse("modified", $"@@ -1 +1 @@\n-Subproject commit {from}\n+Subproject commit {to}");
        (gitlink.GitLinkFromSha, gitlink.GitLinkToSha).ShouldBe((from, to));
        gitlink.ShouldBe(new CodeHostChangedFile("vendor/orders", CodeHostFileStatus.Modified, 1, 1, null, from, to));
        var marked = Parse("modified", $"@@ -1 +1 @@\r\n-Subproject commit {from}\r\n\\ No newline at end of file\r\n+Subproject commit {to}\r\n");
        (marked.GitLinkFromSha, marked.GitLinkToSha).ShouldBe((from, to), "CRLF line ends and the no-newline marker are not content");

        string?[] notGitLinks =
        [
            null,
            "@@ -1,2 +1,2 @@\n-tag: 1.2.100\n+tag: 1.2.150\n replicas: 2",
            $"@@ -0,0 +1 @@\n+Subproject commit {to}",
            $"@@ -1 +1 @@\n-Subproject commit {from.ToUpperInvariant()}\n+Subproject commit {to}",
            $"@@ -1 +1 @@\n-Subproject commit {from}\n+Subproject commit {to}0",
            $"@@ -1 +1 @@\n-Subproject commit {from}\n+Subproject commit {to}\n+Subproject commit {from}",
            $"@@ -1,2 +1,2 @@\n-Subproject commit {from}\n+Subproject commit {to}\n+secret: x",
            $"@@ -1 +1 @@ {new string('x', 600)}\n-Subproject commit {from}\n+Subproject commit {to}",
        ];
        foreach (var patch in notGitLinks)
        {
            ct.ThrowIfCancellationRequested();
            var file = Parse("modified", patch);
            file.GitLinkFromSha.ShouldBeNull(patch ?? "no patch");
            file.GitLinkToSha.ShouldBeNull(patch ?? "no patch");
        }

        return Task.CompletedTask;
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_workflow_runs_page_maps_the_version_to_head_sha(CancellationToken ct)
    {
        // CARD-2418 S6 (GitHub #95, D-6): one GET of the workflow's newest 30 runs, with the host's token and timeout. The first run
        // whose display_title or name is the version, or whose head_branch is the version's ref, supplies head_sha. Nothing else
        // (no artifact, no log) is requested, and a head_sha that is not a full commit SHA is not one.
        const string byTitle = "1111111111111111111111111111111111111111", byName = "2222222222222222222222222222222222222222";
        const string byBranch = "3333333333333333333333333333333333333333", older = "4444444444444444444444444444444444444444";
        var page = $$"""
            {"total_count": 5, "workflow_runs": [
              {"display_title": "1.2.300", "name": "Release", "head_branch": "v1.2.300", "head_sha": "ABCDEF0123456789ABCDEF0123456789ABCDEF01"},
              {"display_title": "1.2.150", "name": "Release", "head_branch": "main", "head_sha": "{{byTitle}}"},
              {"display_title": "Bump things", "name": "1.2.140", "head_branch": "main", "head_sha": "{{byName}}"},
              {"display_title": "Bump", "name": "Release", "head_branch": "v1.2.130", "head_sha": "{{byBranch}}"},
              {"display_title": "1.2.150", "name": "Release", "head_branch": "main", "head_sha": "{{older}}"},
              {"display_title": 7, "name": null, "head_branch": ["v1.2.120"], "head_sha": "{{older}}"}
            ]}
            """;
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/orders/actions/workflows/release.yml/runs?per_page=30" => Json(HttpStatusCode.OK, page),
            "/api/v3/repos/acme/orders/actions/workflows/12345/runs?per_page=30" => Json(HttpStatusCode.OK, page),
            "/api/v3/repos/acme/orders/actions/workflows/gone.yml/runs?per_page=30" => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
            "/api/v3/repos/acme/orders/actions/workflows/odd.yml/runs?per_page=30" => Json(HttpStatusCode.OK, """[{"head_sha":"x"}]"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });
        ICodeHost host = Host(handler);
        var repo = Target with { Repo = "acme/orders", PrNumber = null };

        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.150", "v1.2.150", ct)).ShouldBe(byTitle,
            "the first run titled for the version; the later run with the same title is older");
        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.140", "v1.2.140", ct)).ShouldBe(byName);
        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.130", "v1.2.130", ct)).ShouldBe(byBranch, "the run on the version's ref branch");
        (await host.WorkflowHeadShaAsync(repo, "12345", "1.2.150", "v1.2.150", ct)).ShouldBe(byTitle, "a numeric workflow id is one path segment too");
        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.300", "v1.2.300", ct)).ShouldBeNull("an uppercase head_sha is not a commit SHA");
        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.120", "v1.2.120", ct)).ShouldBeNull("fields that are not strings match nothing");
        (await host.WorkflowHeadShaAsync(repo, "release.yml", "1.2.999", "v1.2.999", ct)).ShouldBeNull("no run on the page names the version");
        handler.Requests.Count.ShouldBe(7, "one request per lookup: one page, no paging, no artifact or log");
        handler.Requests.ShouldAllBe(q => q.Authorization == "Bearer tok-ghe");

        (await Should.ThrowAsync<CodeHostException>(() => host.WorkflowHeadShaAsync(repo, "gone.yml", "1.2.150", "v1.2.150", ct)))
            .Message.ShouldNotContain("tok-ghe");
        (await Should.ThrowAsync<CodeHostException>(() => host.WorkflowHeadShaAsync(repo, "odd.yml", "1.2.150", "v1.2.150", ct)))
            .Kind.ShouldBe(CodeHostFailureKind.Unavailable, "a runs page that is not an object is an unavailable host");
        var sent = handler.Requests.Count;
        foreach (var bad in new[] { "..", ".", "a/b", "release.yml?per_page=100", "release%2Eyml", "", new string('a', 300) })
        {
            (await Should.ThrowAsync<CodeHostException>(() => host.WorkflowHeadShaAsync(repo, bad, "1.2.150", "v1.2.150", ct)))
                .Kind.ShouldBe(CodeHostFailureKind.InvalidRequest, bad);
        }

        handler.Requests.Count.ShouldBe(sent, "a workflow that is not one file name or id is never requested");
    }

    /// <summary>
    /// GitHub #177 follow-up: a floating bundle <c>Ref</c> is resolved by comparing the ref with itself. GitHub lists no commits for
    /// <c>master...master</c>, so the head used to be the ref's name and runs were stamped <c>sha: master</c>; the head is the merge base
    /// (the tip) when nothing is ahead, and the last listed commit otherwise.
    /// </summary>
    [Test]
    public async Task A_ref_compared_with_itself_names_its_tip_commit_not_the_ref()
    {
        const string tip = "f00df00df00df00df00df00df00df00df00df00d";
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repos/acme/review-config/compare/master...master" => Json(HttpStatusCode.OK,
                $$"""{ "base_commit": { "sha": "{{tip}}" }, "merge_base_commit": { "sha": "{{tip}}" }, "ahead_by": 0, "behind_by": 0, "commits": [], "files": [] }"""),
            "/api/v3/repos/acme/review-config/compare/aaaa...master" => Json(HttpStatusCode.OK,
                $$"""{ "base_commit": { "sha": "aaaa" }, "merge_base_commit": { "sha": "aaaa" }, "ahead_by": 1, "behind_by": 0, "commits": [ { "sha": "{{tip}}" } ], "files": [] }"""),
            var other => Json(HttpStatusCode.NotFound, $$"""{"message":"Not Found {{other}}"}"""),
        });
        var host = Host(handler);
        var source = new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/review-config", null);

        var itself = await host.CompareAsync(source, "master", "master", CancellationToken.None);
        (itself.FromSha, itself.ToSha, itself.MergeBaseSha, itself.AheadBy).ShouldBe((tip, tip, tip, 0));
        (await host.CompareAsync(source, "aaaa", "master", CancellationToken.None)).ToSha.ShouldBe(tip, "the last commit ahead is the head");

        // The source resolution takes the commit even from a host that echoes the ref back as the head.
        Antiphon.Server.Application.Review.Checks.ReviewSources.CommitOf(new CodeHostComparison(tip, "master", tip, 0, 0, []), "master").ShouldBe(tip);
        Antiphon.Server.Application.Review.Checks.ReviewSources.CommitOf(new CodeHostComparison("master", "master", "", 0, 0, []), "master")
            .ShouldBeNull("no commit named: the caller reports the ref as unresolved");
        Antiphon.Server.Application.Review.Checks.ReviewSources.CommitOf(new CodeHostComparison("", "", "", 0, 0, []), "0123abc").ShouldBe("0123abc");
    }

    /// <summary>
    /// GitHub #80: code scanning reads the newest analysis for the head as JSON, then that analysis with the SARIF media type.
    /// </summary>
    [Test]
    public async Task GH80_Code_scanning_reads_the_newest_analysis_for_the_head_as_sarif()
    {
        const string sha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            $"/api/v3/repos/acme/widgets/code-scanning/analyses?sha={sha}&per_page=1" => Json(HttpStatusCode.OK, """[ { "id": 7031, "ref": "refs/heads/fix/lock" } ]"""),
            "/api/v3/repos/acme/widgets/code-scanning/analyses/7031" => Json(HttpStatusCode.OK, ReviewSarifTests.Sarif),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var sarif = await Host(handler).GetCodeScanningSarifAsync(Target, sha, CancellationToken.None);

        sarif.ShouldBe(ReviewSarifTests.Sarif);
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Accept.ShouldBe(GitHubCodeHost.JsonMediaType);
        handler.Requests[1].Uri.ShouldBe("https://ghe.example/api/v3/repos/acme/widgets/code-scanning/analyses/7031");
        handler.Requests[1].Accept.ShouldBe("application/sarif+json");
        handler.Requests.ShouldAllBe(r => r.Authorization == "Bearer tok-ghe");
    }

    /// <summary>
    /// GitHub #80: no analysis for the head, code scanning off (404), or not permitted (403) all read as "no SARIF" (null),
    /// with no analysis fetch after an empty or refused listing.
    /// </summary>
    [Test]
    [Arguments(HttpStatusCode.OK, "[]")]
    [Arguments(HttpStatusCode.OK, """{ "message": "not a list" }""")]
    [Arguments(HttpStatusCode.OK, """[ { "ref": "refs/heads/main" } ]""")]
    [Arguments(HttpStatusCode.NotFound, """{ "message": "no analysis found" }""")]
    [Arguments(HttpStatusCode.Forbidden, """{ "message": "Advanced Security must be enabled" }""")]
    public async Task GH80_Code_scanning_without_an_analysis_or_access_is_no_sarif(HttpStatusCode status, string listing)
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/api/v3/repos/acme/widgets/code-scanning/analyses"
            ? Json(status, listing)
            : throw new InvalidOperationException($"Unexpected request {r.RequestUri}"));

        (await Host(handler).GetCodeScanningSarifAsync(Target, "abc123", CancellationToken.None)).ShouldBeNull();

        handler.Requests.ShouldHaveSingleItem().Accept.ShouldBe(GitHubCodeHost.JsonMediaType);
    }

    /// <summary>GitHub #80: a listed analysis whose SARIF download is refused (403) or gone (404) is also no SARIF.</summary>
    [Test]
    [Arguments(HttpStatusCode.Forbidden)]
    [Arguments(HttpStatusCode.NotFound)]
    public async Task GH80_Code_scanning_with_a_refused_sarif_download_is_no_sarif(HttpStatusCode status)
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v3/repos/acme/widgets/code-scanning/analyses" => Json(HttpStatusCode.OK, """[ { "id": 12 } ]"""),
            "/api/v3/repos/acme/widgets/code-scanning/analyses/12" => Json(status, """{ "message": "refused" }"""),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        (await Host(handler).GetCodeScanningSarifAsync(Target, "abc123", CancellationToken.None)).ShouldBeNull();

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[1].Accept.ShouldBe("application/sarif+json");
    }

    [Test]
    public async Task Team_membership_requires_an_active_membership()
    {
        var handler = new FakeHandler(request =>
        {
            request.Method.ShouldBe(HttpMethod.Get);
            return request.RequestUri!.AbsolutePath switch
            {
                "/api/v3/orgs/acme/teams/payments/memberships/bob" => Json(HttpStatusCode.OK, """{"state":"active"}"""),
                "/api/v3/orgs/acme/teams/payments/memberships/alice" => Json(HttpStatusCode.OK, """{"state":"pending"}"""),
                "/api/v3/orgs/acme/teams/payments/memberships/ada" => Json(HttpStatusCode.NotFound, "{}"),
                var uri => throw new InvalidOperationException($"Unexpected request {uri}"),
            };
        });
        var host = Host(handler);
        host.Capabilities.CanReadTeamMembership.ShouldBeTrue();
        (await host.IsTeamMemberAsync(Target, "acme", "payments", "bob", default)).ShouldBeTrue();
        (await host.IsTeamMemberAsync(Target, "acme", "payments", "alice", default)).ShouldBeFalse();
        (await host.IsTeamMemberAsync(Target, "acme", "payments", "ada", default)).ShouldBeFalse();
    }

    /// <summary>
    /// GitHub #315: a deck screenshot is read as raw bytes from the contents API with the host's token; a missing file, or one over the
    /// cap, is null.
    /// </summary>
    [Test]
    public async Task C315_file_bytes_are_read_raw_with_the_token_and_a_missing_file_or_one_over_the_cap_is_null()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/contents/docs/before.png", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) },
            var p when p.EndsWith("/contents/docs/big.png", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) },
            _ => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
        });
        var stats = new CodeHostCallStats();
        var host = new GitHubCodeHost(new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache(), callStats: stats);

        (await host.ReadFileBytesAsync(Target, "abc123", "docs/before.png", 1000, default)).ShouldBe(png);
        handler.Requests[0].Uri.ShouldBe("https://ghe.example/api/v3/repos/acme/widgets/contents/docs/before.png?ref=abc123");
        handler.Requests[0].Accept.ShouldBe(GitHubCodeHost.RawMediaType);
        handler.Requests[0].Authorization.ShouldNotBeNull().ShouldContain("tok-ghe");
        (await host.ReadFileBytesAsync(Target, "abc123", "docs/big.png", 32, default)).ShouldBeNull();
        (await host.ReadFileBytesAsync(Target, "abc123", "docs/missing.png", 1000, default)).ShouldBeNull();

        var report = stats.Read(null, null, null);
        report.ByEndpoint.ShouldHaveSingleItem().Key.ShouldBe("GET /repositories/{id}/contents/{path}");
        report.Recent.Select(call => call.Status).ToArray().ShouldBe(new[] { "404", "200", "200" });
        report.Recent[2].ResponseBytes.ShouldBe(png.LongLength);
    }

    /// <summary>
    /// CARD-2308 (V-5): a bounded text read refuses a body over the cap before buffering it: a declared length over 3 bytes per
    /// character reads none of the body, an undeclared one stops past that budget, a body within the bytes but over the characters is
    /// over, and a 404 is missing.
    /// </summary>
    [Test]
    public async Task C2308_a_bounded_read_refuses_a_body_over_the_cap_before_buffering_it()
    {
        var declared = new CountingStream(new byte[1000], seekable: true);
        var chunked = new CountingStream(new byte[1000], seekable: false);
        var handler = new FakeHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/contents/small.yaml", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("a: 1\n") },
            var p when p.EndsWith("/contents/declared.yaml", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(declared) },
            var p when p.EndsWith("/contents/chunked.yaml", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(chunked) },
            var p when p.EndsWith("/contents/wide.yaml", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abcdefgh") },
            _ => Json(HttpStatusCode.NotFound, """{"message":"Not Found"}"""),
        });
        ICodeHost host = Host(handler);

        (await host.ReadBoundedFileAsync(Target, "abc123", "small.yaml", 10, default)).ShouldBe(new CodeHostBoundedFile("a: 1\n", false));
        handler.Requests[0].Accept.ShouldBe(GitHubCodeHost.RawMediaType);
        (await host.ReadBoundedFileAsync(Target, "abc123", "declared.yaml", 10, default)).ShouldBe(CodeHostBoundedFile.Over);
        declared.BytesRead.ShouldBe(0, "a Content-Length over 30 bytes is refused before the body is read");
        (await host.ReadBoundedFileAsync(Target, "abc123", "chunked.yaml", 10, default)).ShouldBe(CodeHostBoundedFile.Over);
        chunked.BytesRead.ShouldBeLessThanOrEqualTo(31, "an undeclared body is read no further than one byte past 30");
        (await host.ReadBoundedFileAsync(Target, "abc123", "wide.yaml", 4, default)).ShouldBe(CodeHostBoundedFile.Over);
        (await host.ReadBoundedFileAsync(Target, "abc123", "missing.yaml", 10, default)).ShouldBe(CodeHostBoundedFile.Missing);
    }

    /// <summary>
    /// CARD-2308 (V-6, Review e01fa2a7 D-1): a bounded read is conditional through the response cache, so re-reading an unchanged file
    /// costs a 304. An in-cap 200 is kept, the repeat sends its ETag and is answered from the cache, still under the caller's cap (a
    /// smaller cap on the cached text is over); an over-cap 200 is not kept, so its repeat is unconditional.
    /// </summary>
    [Test]
    public async Task C2308_a_bounded_read_is_conditional_and_a_304_is_answered_from_the_cache_under_the_cap()
    {
        var sent = new List<(string Path, string? IfNoneMatch)>();
        var handler = new FakeHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var tag = request.Headers.IfNoneMatch.SingleOrDefault()?.Tag;
            sent.Add((path[(path.LastIndexOf('/') + 1)..], tag));
            var (etag, body) = path.EndsWith("/contents/wide.yaml", StringComparison.Ordinal) ? ("\"wide-v1\"", "abcdefgh") : ("\"small-v1\"", "a: 1\n");
            if (tag == etag)
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            ok.Headers.ETag = new(etag);
            return ok;
        });
        ICodeHost host = Host(handler);

        (await host.ReadBoundedFileAsync(Target, "abc123", "small.yaml", 10, default)).ShouldBe(new CodeHostBoundedFile("a: 1\n", false));
        (await host.ReadBoundedFileAsync(Target, "abc123", "small.yaml", 10, default)).ShouldBe(new CodeHostBoundedFile("a: 1\n", false));
        (await host.ReadBoundedFileAsync(Target, "abc123", "small.yaml", 2, default)).ShouldBe(CodeHostBoundedFile.Over);
        (await host.ReadBoundedFileAsync(Target, "abc123", "wide.yaml", 4, default)).ShouldBe(CodeHostBoundedFile.Over);
        (await host.ReadBoundedFileAsync(Target, "abc123", "wide.yaml", 4, default)).ShouldBe(CodeHostBoundedFile.Over);

        sent.ShouldBe([
            ("small.yaml", null),
            ("small.yaml", "\"small-v1\""),
            ("small.yaml", "\"small-v1\""),
            ("wide.yaml", null),
            ("wide.yaml", null),
        ]);
    }

    /// <summary>CARD-2308: a body stream that counts the bytes handed out; a seekable one gives its content a declared length.</summary>
    private sealed class CountingStream(byte[] data, bool seekable) : Stream
    {
        private int _position;

        public int BytesRead => _position;

        public override bool CanRead => true;
        public override bool CanSeek => seekable;
        public override bool CanWrite => false;
        public override long Length => seekable ? data.Length : throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, data.Length - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }

    /// <summary>
    /// CARD-2536 (R-4(c), D-4): check runs are read in pages of 100 while a page is full and <c>total_count</c> is not reached, so a failed
    /// run on page 2 is seen; a head still full after 10 pages fails the read (Unavailable), never a partial list read as complete.
    /// </summary>
    [Test]
    public async Task C2536_check_runs_past_the_first_page_are_read_and_a_head_past_the_page_cap_fails_closed()
    {
        const string runs = "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100";
        var firstPage = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"name":"run-{{i:000}}","status":"completed","conclusion":"success"}"""));
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            runs => Json(HttpStatusCode.OK, $$"""{"total_count":101,"check_runs":[{{firstPage}}]}"""),
            runs + "&page=2" => Json(HttpStatusCode.OK, """{"total_count":101,"check_runs":[{"name":"lint","status":"completed","conclusion":"failure"}]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """{"state":"success","statuses":[]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.OK, """{"contexts":["lint"],"checks":[]}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var read = await Host(handler, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None);

        read.ShouldNotBeNull();
        read.Checks.ShouldContain(new CodeHostCheck("lint", CodeHostCheckState.Failed, null, "failure"), "the failed run on page 2 is read");
        read.Checks.Count.ShouldBe(101);
        handler.Requests.Count(r => r.Uri.Contains("/check-runs")).ShouldBe(2);

        var endless = new FakeHandler(r =>
        {
            var query = r.RequestUri!.PathAndQuery;
            if (!query.StartsWith(runs, StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected request {query}");
            var page = query.Length == runs.Length ? 1 : int.Parse(query[(runs.Length + "&page=".Length)..], System.Globalization.CultureInfo.InvariantCulture);
            var full = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"name":"p{{page}}-{{i}}","status":"completed","conclusion":"success"}"""));
            return Json(HttpStatusCode.OK, $$"""{"total_count":5000,"check_runs":[{{full}}]}""");
        });

        var capped = await Should.ThrowAsync<CodeHostException>(() => Host(endless, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None));
        capped.Kind.ShouldBe(CodeHostFailureKind.Unavailable, "a head past the page cap is unreadable, never a partial read");
        endless.Requests.Count(r => r.Uri.Contains("/check-runs")).ShouldBe(10, "the read stops at the 10-page cap");
    }

    /// <summary>
    /// CARD-2625 (V-1): the combined commit status is read in pages of 100 while a page is full and <c>total_count</c> is not reached,
    /// so a failed status on page 2 is seen, never hidden behind a truncated list.
    /// </summary>
    [Test]
    public async Task C2625_statuses_past_the_first_page_are_read_so_a_failed_status_on_page_2_is_seen()
    {
        const string statuses = "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100";
        var firstPage = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"context":"ctx-{{i:000}}","state":"success"}"""));
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK, """{"total_count":0,"check_runs":[]}"""),
            statuses => Json(HttpStatusCode.OK, $$"""{"state":"failure","total_count":101,"statuses":[{{firstPage}}]}"""),
            statuses + "&page=2" => Json(HttpStatusCode.OK, """{"state":"failure","total_count":101,"statuses":[{"context":"legacy-ci","state":"error"}]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.OK, """{"contexts":["legacy-ci"],"checks":[]}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var read = await Host(handler, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None);

        read.ShouldNotBeNull();
        read.Checks.ShouldContain(new CodeHostCheck("legacy-ci", CodeHostCheckState.Failed, null, "error"), "the failed status on page 2 is read");
        read.Checks.Count.ShouldBe(101);
        handler.Requests.Count(r => r.Uri.Contains("/status?")).ShouldBe(2);
    }

    /// <summary>
    /// CARD-2625 (V-2): a head whose status pages are still full after 10 pages fails the read (Unavailable), never a partial status
    /// list read as complete.
    /// </summary>
    [Test]
    public async Task C2625_a_head_past_the_status_page_cap_fails_closed_never_a_partial_list()
    {
        const string statuses = "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100";
        var handler = new FakeHandler(r =>
        {
            var query = r.RequestUri!.PathAndQuery;
            switch (query)
            {
                case "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100":
                    return Json(HttpStatusCode.OK, """{"total_count":1,"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}""");
                case "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks":
                    return Json(HttpStatusCode.OK, """{"contexts":["build"],"checks":[]}""");
                case "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100":
                    return Json(HttpStatusCode.OK, "[]");
            }
            if (!query.StartsWith(statuses, StringComparison.Ordinal))
                throw new InvalidOperationException($"Unexpected request {query}");
            var page = query.Length == statuses.Length ? 1 : int.Parse(query[(statuses.Length + "&page=".Length)..], System.Globalization.CultureInfo.InvariantCulture);
            var full = string.Join(",", Enumerable.Range(0, 100).Select(i => $$"""{"context":"p{{page}}-{{i}}","state":"success"}"""));
            return Json(HttpStatusCode.OK, $$"""{"state":"success","total_count":5000,"statuses":[{{full}}]}""");
        });

        var capped = await Should.ThrowAsync<CodeHostException>(() => Host(handler, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None));
        capped.Kind.ShouldBe(CodeHostFailureKind.Unavailable, "a head past the status page cap is unreadable, never a partial read");
        handler.Requests.Count(r => r.Uri.Contains("/status?")).ShouldBe(10, "the read stops at the 10-page cap");
    }

    /// <summary>
    /// CARD-2625 (V-3, Review 9cb760fa D-1): a short status page that lists fewer statuses than <c>total_count</c> (a server capping
    /// <c>per_page</c>, or a page cut short) fails the read (Unavailable), never a truncated list read as complete.
    /// </summary>
    [Test]
    public async Task C2625_short_status_page_below_total_count_fails_closed()
    {
        var shortPage = string.Join(",", Enumerable.Range(0, 30).Select(i => $$"""{"context":"ctx-{{i:000}}","state":"success"}"""));
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" => Json(HttpStatusCode.OK, """{"total_count":0,"check_runs":[]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" =>
                Json(HttpStatusCode.OK, $$"""{"state":"failure","total_count":101,"statuses":[{{shortPage}}]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.OK, """{"contexts":[],"checks":[]}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var refused = await Should.ThrowAsync<CodeHostException>(() => Host(handler, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None));
        refused.Kind.ShouldBe(CodeHostFailureKind.Unavailable, "a short status page below total_count is unreadable, never a complete list");
    }

    /// <summary>
    /// CARD-2625 (V-4, Review 9cb760fa non-blocking 1): the check-runs read shares the rule: a short page below <c>total_count</c> fails
    /// the read (Unavailable).
    /// </summary>
    [Test]
    public async Task C2625_short_check_runs_page_below_total_count_fails_closed()
    {
        var shortPage = string.Join(",", Enumerable.Range(0, 30).Select(i => $$"""{"name":"run-{{i:000}}","status":"completed","conclusion":"success"}"""));
        var handler = new FakeHandler(r => r.RequestUri!.PathAndQuery switch
        {
            "/api/v3/repos/acme/widgets/commits/head1/check-runs?per_page=100" =>
                Json(HttpStatusCode.OK, $$"""{"total_count":101,"check_runs":[{{shortPage}}]}"""),
            "/api/v3/repos/acme/widgets/commits/head1/status?per_page=100" => Json(HttpStatusCode.OK, """{"state":"success","statuses":[]}"""),
            "/api/v3/repos/acme/widgets/branches/main/protection/required_status_checks" => Json(HttpStatusCode.OK, """{"contexts":[],"checks":[]}"""),
            "/api/v3/repos/acme/widgets/rules/branches/main?per_page=100" => Json(HttpStatusCode.OK, "[]"),
            var other => throw new InvalidOperationException($"Unexpected request {other}"),
        });

        var refused = await Should.ThrowAsync<CodeHostException>(() => Host(handler, AskProtectionEachTime).GetChecksAsync(Target, "main", "head1", CancellationToken.None));
        refused.Kind.ShouldBe(CodeHostFailureKind.Unavailable, "a short check-runs page below total_count is unreadable, never a complete list");
    }

    private static GitHubCodeHost Host(FakeHandler handler, ReviewCodeHostCallSettings? calls = null) =>
        new(new HttpClient(handler), Options.Create(Settings()), new CodeHostResponseCache(),
            callSettings: calls is null ? null : Options.Create(calls));

    /// <summary>
    /// GitHub #324 remembers an unreadable or absent branch protection for a day. Tests that change the protection's answer between
    /// reads of one host turn that off, so each read asks again.
    /// </summary>
    private static readonly ReviewCodeHostCallSettings AskProtectionEachTime = new() { ProtectionUnreadableHours = 0 };

    private static ReviewCodeHostSettings Settings()
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        return settings;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Limited()
    {
        var response = Json(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""");
        response.Headers.Add("x-ratelimit-remaining", "0");
        return response;
    }

    private sealed record SentRequest(string Uri, string? Authorization, string? Accept, string? ApiVersion);

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new SentRequest(
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Headers.Accept.SingleOrDefault()?.MediaType,
                request.Headers.TryGetValues("X-GitHub-Api-Version", out var version) ? version.Single() : null));
            var response = respond(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }
}
