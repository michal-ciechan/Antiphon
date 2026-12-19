using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class GitHubCodeHostTests
{
    private const string ReportPath = "/api/review-stats/code-host";
    private const string ReconcilePath = "/api/review-stats/reconcile";
    private const string PullEndpoint = "GET /repositories/{id}/pulls/{number}";

    [Test, NotInParallel]
    public async Task C2574_operator_report_groups_sends_and_pages_safe_correlation(CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Configuration[ObservabilityComposition.PrometheusKey] = "false";
        builder.AddAntiphonOpenTelemetry();
        // Share the gate's settings with the viewer and read scope as this server switches sign-in modes.
        builder.Services.AddSingleton(sp => Options.Create(sp.GetRequiredService<IOptionsMonitor<ReviewSettings>>().CurrentValue));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped(sp => ReviewViewer.Resolve(sp.GetRequiredService<IOptions<ReviewSettings>>().Value,
            null, "ops", sp.GetRequiredService<IHttpContextAccessor>().HttpContext!.User));
        builder.Services.AddScoped(sp => new ReviewReadScope(null!, sp.GetRequiredService<IOptions<ReviewSettings>>(), null!));
        builder.Services.AddScoped<ReviewStatsQuery>();
        builder.Services.AddScoped<ReviewStatsService>();
        // GitHub #324: a poller with no trigger policy, so a reconcile pass has nothing to read.
        builder.Services.AddSingleton(sp => new ReviewPoller(sp.GetRequiredService<IServiceScopeFactory>(), new ReviewPollingState(),
            Options.Create(new ReviewPollingSettings()), TimeProvider.System, NullLogger<ReviewPoller>.Instance));
        await using var app = builder.Build();
        app.UseMiddleware<ExceptionMiddleware>();
        var login = "";
        app.Use(async (context, next) =>
        {
            if (login.Length > 0)
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, login), new Claim(ReviewViewer.AllReposClaim, "true")], ReviewViewer.AuthScheme));
            await next(context);
        });
        app.UseMiddleware<ReviewSignInGateMiddleware>();
        app.MapReviewStatsEndpoints();
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        var settings = app.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        settings.Auth.Mode.ShouldBe(ReviewAuthModes.None);
        settings.WorkflowEditors.ShouldBeEmpty();
        using (var unsigned = await client.GetAsync(ReportPath, ct))
        {
            unsigned.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await unsigned.Content.ReadAsByteArrayAsync(ct)).ShouldBeEmpty();
        }

        settings.Auth.Mode = ReviewAuthModes.GitHub;
        settings.WorkflowEditors = ["ops"];
        (await client.GetAsync(ReportPath, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        login = "reader";
        (await client.GetAsync(ReportPath, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync(ReconcilePath, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync(ReconcilePath, null, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        login = "ops";

        // GitHub #324: the last daily reconcile (none yet), a pass now, and that pass as the last.
        (await client.GetFromJsonAsync<JsonElement>(ReconcilePath, ct)).GetProperty("last").ValueKind.ShouldBe(JsonValueKind.Null);
        using (var pass = await client.PostAsync(ReconcilePath, null, ct))
        {
            pass.StatusCode.ShouldBe(HttpStatusCode.OK);
            var reconciled = await pass.Content.ReadFromJsonAsync<JsonElement>(ct);
            (reconciled.GetProperty("trigger").GetString(), reconciled.GetProperty("checked").GetInt32()).ShouldBe(("operator", 0));
        }
        (await client.GetFromJsonAsync<JsonElement>(ReconcilePath, ct)).GetProperty("last").GetProperty("trigger").GetString()
            .ShouldBe("operator");
        async Task<JsonElement> ReportAsync(string query = "")
        {
            using var response = await client.GetAsync(ReportPath + query, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.ShouldBeTrue();
            var text = await response.Content.ReadAsStringAsync(ct);
            foreach (var secret in new[] { "acme", "ghe.example", "tok-ghe", "private-", "lock after" })
                text.ShouldNotContain(secret);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        var empty = await ReportAsync();
        empty.GetProperty("observed").GetInt64().ShouldBe(0);
        empty.GetProperty("byCaller").GetArrayLength().ShouldBe(0);
        empty.GetProperty("recent").GetArrayLength().ShouldBe(0);

        var clock = new FakeTimeProvider();
        var sent = new List<long>();
        var calls = 0;
        var handler = new FakeHandler(request =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(++calls * 10));
            if (calls == 21)
                throw new HttpRequestException("private-failure");
            if (request.Content is not null)
            {
                sent.Add(request.Content.ReadAsStream().Length);
                return request.RequestUri!.AbsolutePath == "/api/graphql"
                    ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Json(HttpStatusCode.Created, "{}");
            }
            if (calls == 2)
            {
                request.Headers.IfNoneMatch.Single().Tag.ShouldBe("\"private-version\"");
                var unchanged = new HttpResponseMessage(HttpStatusCode.NotModified);
                unchanged.Content.Headers.ContentLength = 1000;
                return unchanged;
            }
            var ok = Json(HttpStatusCode.OK, PullRequest);
            ok.Headers.ETag = new("\"private-version\"");
            return ok;
        });
        // GitHub #324 would answer the refresh's repeated reads from its first; this report needs each read to reach the host.
        var host = ActivatorUtilities.CreateInstance<GitHubCodeHost>(app.Services, new HttpClient(handler),
            Options.Create(Settings()), new CodeHostResponseCache(), clock, Options.Create(new ReviewCodeHostCallSettings { ReadScopeSeconds = 0 }));
        var run = Guid.NewGuid();
        var delivery = Guid.NewGuid();
        var push = new ReviewTriggerAction(ReviewTriggerKind.BaseMoved, "push", Target.Repo, 501, null, "private-branch",
            "private-reason", "private-key", DeliveryId: delivery.ToString());
        using (CodeHostCallContext.Trigger(push, run))
        {
            using (CodeHostCallContext.Refresh(run))
                for (var i = 0; i < 20; i++)
                    await host.GetPullRequestAsync(i < 2 ? Target : Bound, ct);
            await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, ct));
            await host.ApproveAsync(Bound, "private-sha", "private-message", ct);
            await Should.ThrowAsync<CodeHostException>(() => host.ResolveThreadAsync(Bound, "private-thread", ct));
        }

        var report = await ReportAsync();
        report.GetProperty("observed").GetInt64().ShouldBe(23);
        var endpoints = report.GetProperty("byEndpoint").EnumerateArray().ToArray();
        var callers = report.GetProperty("byCaller").EnumerateArray().ToArray();
        var downloaded = Encoding.UTF8.GetByteCount(PullRequest) * 19;
        endpoints.Length.ShouldBe(3);
        callers.Length.ShouldBe(2);
        CheckGroup(endpoints[0], PullEndpoint, 21, 2310, 110, 200, 210, 0, downloaded);
        CheckGroup(endpoints[1], "POST /graphql", 1, 230, 230, 230, 230, sent[1], 2);
        CheckGroup(endpoints[2], "POST /repositories/{id}/pulls/{number}/reviews", 1, 220, 220, 220, 220, sent[0], 2);
        CheckGroup(callers[0], "refresh", 20, 2100, 105, 190, 200, 0, downloaded);
        CheckGroup(callers[1], "trigger", 3, 660, 220, 230, 230, sent.Sum(), 4);
        var recent = report.GetProperty("recent").EnumerateArray().ToArray();
        recent.Length.ShouldBe(23);
        recent.Select(c => c.GetProperty("status").GetString()).Take(3).ToArray().ShouldBe(new[] { "503", "201", "error" });
        recent[0].GetProperty("at").GetDateTimeOffset().ShouldBe(clock.GetUtcNow());
        recent[0].GetProperty("durationMs").GetDouble().ShouldBe(230);
        recent[0].GetProperty("requestBytes").GetInt64().ShouldBe(sent[1]);
        recent[0].GetProperty("responseBytes").GetInt64().ShouldBe(2);
        recent[^2].GetProperty("status").GetString().ShouldBe("304");
        recent[^2].GetProperty("responseBytes").GetInt64().ShouldBe(0);
        recent[^2].GetProperty("runId").GetGuid().ShouldBe(run);
        recent[^2].GetProperty("eventType").GetString().ShouldBe("push");
        recent[^2].GetProperty("deliveryId").GetGuid().ShouldBe(delivery);
        var filtered = await ReportAsync("?caller=trigger&endpoint=" + Uri.EscapeDataString(PullEndpoint));
        filtered.GetProperty("recent").EnumerateArray().Single().GetProperty("status").GetString().ShouldBe("error");
        filtered.GetProperty("byEndpoint").EnumerateArray().Single().GetProperty("count").GetInt32().ShouldBe(1);

        // A second adapter shares the instance window. The oldest sample is evicted even if it was that group's only send.
        var more = WithLog(app.Services, new FakeHandler(_ => Json(HttpStatusCode.OK, "data")));
        for (var i = 0; i < 8193; i++)
            await more.ReadFileAsync(Target, "private-ref", "private-file", ct);
        var latest = await ReportAsync();
        latest.GetProperty("observed").GetInt64().ShouldBe(8216);
        latest.GetProperty("retained").GetInt32().ShouldBe(8192);
        latest.GetProperty("byEndpoint").EnumerateArray().Single().GetProperty("count").GetInt32().ShouldBe(8192);
        latest.GetProperty("byCaller").EnumerateArray().Single().GetProperty("key").GetString().ShouldBe("other");
        latest.GetProperty("recent").GetArrayLength().ShouldBe(50);
        var cursor = latest.GetProperty("nextBefore").GetInt64();
        cursor.ShouldBe(8167);
        await more.ReadFileAsync(Target, "private-ref", "private-file", ct);
        var older = await ReportAsync($"?before={cursor}");
        older.GetProperty("recent")[0].GetProperty("sequence").GetInt64().ShouldBe(8166);
        older.GetProperty("recent")[49].GetProperty("sequence").GetInt64().ShouldBe(8117);
        calls.ShouldBe(23);
    }

    private static void CheckGroup(JsonElement group, string key, int count, double total, double median,
        double p95, double max, long sent, long received)
    {
        group.GetProperty("key").GetString().ShouldBe(key);
        group.GetProperty("count").GetInt32().ShouldBe(count);
        group.GetProperty("totalMs").GetDouble().ShouldBe(total);
        group.GetProperty("p50Ms").GetDouble().ShouldBe(median);
        group.GetProperty("p95Ms").GetDouble().ShouldBe(p95);
        group.GetProperty("maxMs").GetDouble().ShouldBe(max);
        group.GetProperty("requestBytes").GetInt64().ShouldBe(sent);
        group.GetProperty("responseBytes").GetInt64().ShouldBe(received);
    }

    [Test, NotInParallel]
    public async Task C2574_report_clock_failure_preserves_write_failure_translation_logs_and_metrics(CancellationToken ct)
    {
        using var metrics = new HttpMeasurements();
        var builder = WebApplication.CreateBuilder();
        builder.AddAntiphonOpenTelemetry();
        var log = new CallLog();
        var clock = new BrokenReportClock();
        builder.Services.AddSingleton<ILogger<GitHubCodeHost>>(log);
        builder.Services.AddSingleton<TimeProvider>(clock);
        await using var services = builder.Services.BuildServiceProvider();
        long sent = 0;
        var handler = new FakeHandler(request =>
        {
            if (request.Content is null)
                throw new HttpRequestException("offline");
            sent = request.Content.ReadAsStream().Length;
            return Json(HttpStatusCode.Created, "{}");
        });
        var host = WithLog(services, handler);
        await host.ApproveAsync(Bound, "head", "approved", ct);
        var error = await Should.ThrowAsync<CodeHostException>(() => host.GetPullRequestAsync(Bound, ct));
        error.Kind.ShouldBe(CodeHostFailureKind.Unavailable);
        handler.Requests.Count.ShouldBe(2);
        log.Entries.Count.ShouldBe(2);
        metrics.Check("POST", "/repositories/{id}/pulls/{number}/reviews", "201", [2], [sent]);
        metrics.Check("GET", PullEndpoint[4..], "error", [0]);
        metrics.CheckTotal(2);
        clock.Reads.ShouldBe(2);
    }

    private sealed class BrokenReportClock : TimeProvider
    {
        public int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            throw new InvalidOperationException("report clock unavailable");
        }
    }
}
