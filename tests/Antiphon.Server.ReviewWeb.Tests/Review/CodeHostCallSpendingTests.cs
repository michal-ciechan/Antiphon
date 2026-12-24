using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Server.Infrastructure.Store;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #324: code-host calls are cut and cached: ETag answers kept in the store across a restart, one read per refresh for a repeated
/// GET (both URL forms, a fresh event's payload), a branch protection the token cannot read remembered, a budget per refresh, and the
/// tracked pull request state events and reads keep. A fake handler stands in for GitHub: no network.
/// </summary>
[Category("Unit")]
public class CodeHostCallSpendingTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly Uri Issuer = new("https://ghe.example/api/v3/");
    private static readonly CodeHostRepositoryIdentity Identity = new(Issuer, 501);
    private static readonly CodeHostTarget ById = new("ghe", ReviewHost.GitHub, "acme/widgets", 42, Repository: Identity);
    private static readonly CodeHostTarget BySlug = new("ghe", ReviewHost.GitHub, "acme/widgets", 42);

    private const string PrPath = "/api/v3/repositories/501/pulls/42";
    private const string SlugPrPath = "/api/v3/repos/acme/widgets/pulls/42";

    [Test]
    public async Task C324_a_restart_revalidates_a_stored_answer_with_its_etag_and_takes_the_304()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            var sent = new List<(string Path, string? IfNoneMatch)>();
            HttpResponseMessage Respond(HttpRequestMessage request, string? _)
            {
                var etag = request.Headers.TryGetValues("If-None-Match", out var values) ? values.Single() : null;
                sent.Add((request.RequestUri!.AbsolutePath, etag));
                return etag == "\"v1\"" ? new HttpResponseMessage(HttpStatusCode.NotModified) : Json(Pr("aaa111"), "\"v1\"");
            }

            using (var store = Store(root, time))
            {
                var first = await Host(Respond, time, store).GetPullRequestAsync(ById, CancellationToken.None);
                first.HeadSha.ShouldBe("aaa111");
            }

            // A new process: a new memory cache over the same store directory.
            using (var store = Store(root, time))
            {
                var again = await Host(Respond, time, store).GetPullRequestAsync(ById, CancellationToken.None);
                again.HeadSha.ShouldBe("aaa111", "the 304 is answered with the stored body");
            }

            sent.ShouldBe([(PrPath, null), (PrPath, "\"v1\"")], "after the restart the read is conditional, not a full fetch");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C324_a_refresh_reads_a_pull_request_once_under_both_url_forms_and_again_after_a_write_or_for_proof()
    {
        var paths = new List<string>();
        var heads = new Queue<string>(["aaa111", "bbb222"]);
        var host = Host((request, _) =>
        {
            paths.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Post)
                return Json("""{ "id": 9001, "html_url": "https://ghe.example/acme/widgets/pull/42#issuecomment-9001" }""");
            return Json(Pr(heads.Count > 1 ? heads.Dequeue() : heads.Peek()));
        }, new FakeTimeProvider(Start));

        using (CodeHostCallContext.Refresh(Guid.NewGuid()))
        {
            (await host.GetPullRequestAsync(ById, CancellationToken.None)).HeadSha.ShouldBe("aaa111");
            (await host.GetPullRequestAsync(ById, CancellationToken.None)).HeadSha.ShouldBe("aaa111");
            (await host.GetPullRequestAsync(BySlug, CancellationToken.None)).HeadSha.ShouldBe("aaa111", "the other URL form is the same answer");
            CodeHostCallContext.Current.Reads!.Served.ShouldBe(2);

            await host.PostConversationCommentAsync(ById, "hello", CancellationToken.None);
            (await host.GetPullRequestAsync(ById, CancellationToken.None)).HeadSha.ShouldBe("bbb222", "a write forgets what the refresh read");

            // A read that is proof (the reply author, CARD-2574) goes to the host; the scope still counts it.
            using (CodeHostCallContext.LiveReads())
                await host.GetPullRequestAsync(ById, CancellationToken.None);
            CodeHostCallContext.Current.Reads!.Served.ShouldBe(2);
        }

        // Outside a refresh every read goes to the host.
        await host.GetPullRequestAsync(ById, CancellationToken.None);
        paths.ShouldBe([$"GET {PrPath}", $"POST /api/v3/repositories/501/issues/42/comments", $"GET {PrPath}", $"GET {PrPath}", $"GET {PrPath}"]);
    }

    [Test]
    public async Task C324_an_answer_older_than_the_read_window_or_a_workflow_read_goes_to_the_host()
    {
        var time = new FakeTimeProvider(Start);
        var calls = 0;
        var host = Host((_, _) =>
        {
            calls++;
            return Json(Pr("aaa111"));
        }, time, calls: new ReviewCodeHostCallSettings { ReadScopeSeconds = 30 });

        using (CodeHostCallContext.Refresh(Guid.NewGuid()))
        {
            await host.GetPullRequestAsync(ById, CancellationToken.None);
            time.Advance(TimeSpan.FromSeconds(31));
            await host.GetPullRequestAsync(ById, CancellationToken.None);
            using (CodeHostCallContext.Workflow(Guid.NewGuid()))
                await host.GetPullRequestAsync(ById, CancellationToken.None);
        }

        calls.ShouldBe(3, "an old answer and a review workflow's read are never served from the scope");
    }

    [Test]
    public async Task C324_a_fresh_pull_request_events_payload_answers_its_own_read_and_a_late_one_does_not()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            using var store = Store(root, time);
            var states = new ReviewPrStates(store, time, NullLogger<ReviewPrStates>.Instance,
                Options.Create(new ReviewCodeHostCallSettings { PayloadSeconds = 120 }));
            var calls = 0;
            var host = Host((_, _) =>
            {
                calls++;
                return Json(Pr("host999"));
            }, time, store, prStates: states);

            var fresh = Event("pull_request", "synchronize", $$"""{ "action": "synchronize", "pull_request": {{Pr("ccc333")}} }""", Start.AddSeconds(-10));
            var payload = states.FreshPayload(fresh, 42).ShouldNotBeNull();
            states.FreshPayload(fresh with { ProducedAt = Start.AddMinutes(-5) }, 42).ShouldBeNull("a backlog's event reads the host");
            states.FreshPayload(fresh with { Redacted = true }, 42).ShouldBeNull();
            states.FreshPayload(fresh, 43).ShouldBeNull("another pull request's event");

            using (CodeHostCallContext.PullRequestReads())
            {
                CodeHostCallContext.Current.Reads!.Remember(CodeHostReadScope.PayloadKey(Identity.Key, 42), payload, time.GetUtcNow());
                (await host.GetPullRequestAsync(ById, CancellationToken.None)).HeadSha.ShouldBe("ccc333");
                (await host.GetPullRequestAsync(BySlug, CancellationToken.None)).HeadSha.ShouldBe("ccc333");
            }

            calls.ShouldBe(0, "the event carried the pull request");
            var state = (await states.GetAsync(Identity.Key, 42, CancellationToken.None)).ShouldNotBeNull();
            state.HeadSha.ShouldBe("ccc333");
            state.Source.ShouldBe("event-payload");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C324_a_branch_protection_the_token_cannot_read_is_remembered_and_not_asked_again()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            var paths = new List<string>();
            HttpResponseMessage Respond(HttpRequestMessage request, string? _)
            {
                var path = request.RequestUri!.AbsolutePath;
                paths.Add(path);
                return path switch
                {
                    _ when path.EndsWith("/check-runs") => Json("""{ "check_runs": [] }"""),
                    _ when path.EndsWith("/status") => Json("""{ "statuses": [] }"""),
                    _ when path.EndsWith("/protection/required_status_checks") => new HttpResponseMessage(HttpStatusCode.NotFound)
                        { Content = new StringContent("""{ "message": "Not Found" }""") },
                    "/api/v3/repositories/501/branches/main" => Json("""
                        { "name": "main", "protected": true, "protection": { "required_status_checks": { "enforcement_level": "everyone", "contexts": ["build"] } } }
                        """),
                    _ when path.Contains("/rules/branches/") => Json("[]"),
                    _ => throw new InvalidOperationException($"Unexpected request {path}"),
                };
            }

            using (var store = Store(root, time))
            {
                var host = Host(Respond, time, store);
                (await host.GetChecksAsync(ById, "main", "aaa111", CancellationToken.None))!.Required.ShouldBe(["build"]);
                (await host.GetChecksAsync(ById, "main", "aaa111", CancellationToken.None))!.Required.ShouldBe(["build"]);
            }

            using (var store = Store(root, time))
                (await Host(Respond, time, store).GetChecksAsync(ById, "main", "aaa111", CancellationToken.None))!.Required.ShouldBe(["build"],
                    "a restart remembers it too");
            paths.Count(p => p.EndsWith("/protection/required_status_checks")).ShouldBe(1);

            time.Advance(TimeSpan.FromHours(25));
            using (var store = Store(root, time))
                await Host(Respond, time, store).GetChecksAsync(ById, "main", "aaa111", CancellationToken.None);
            paths.Count(p => p.EndsWith("/protection/required_status_checks")).ShouldBe(2, "after ProtectionUnreadableHours it is asked again");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C324_a_refresh_counts_its_calls_against_the_budget_and_says_so_once()
    {
        var log = new ListLogger();
        var host = Host((request, _) => Json(Pr("aaa111")), new FakeTimeProvider(Start), calls: new ReviewCodeHostCallSettings
        {
            RefreshBudget = 2, ReadScopeSeconds = 0,
        }, logger: log);

        using (CodeHostCallContext.Refresh(Guid.NewGuid()))
        {
            var reads = CodeHostCallContext.Current.Reads!;
            await host.GetPullRequestAsync(ById, CancellationToken.None);
            reads.OverBudget.ShouldBeFalse();
            await host.GetPullRequestAsync(ById, CancellationToken.None);
            reads.OverBudget.ShouldBeTrue("work that can wait (the thread sync) now goes to the next pass");
            await host.GetPullRequestAsync(ById, CancellationToken.None);
            reads.Calls.ShouldBe(3);
            reads.Routes["/repositories/{id}/pulls/{number}"].ShouldBe(3);
        }

        log.Lines.Count(l => l.Contains("reached its budget of 2 calls")).ShouldBe(1);
        log.Lines.Single(l => l.Contains("reached its budget")).ShouldContain("/repositories/{id}/pulls/{number} x2");
    }

    [Test]
    public async Task C324_events_keep_the_tracked_pull_request_state_without_api_calls()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            using var store = Store(root, time);
            var states = new ReviewPrStates(store, time, NullLogger<ReviewPrStates>.Instance);
            var key = Identity.Key;

            await states.RecordEventAsync(key, Event("pull_request", "opened", $$"""{ "action": "opened", "pull_request": {{Pr("aaa111")}} }"""),
                CancellationToken.None);
            await states.RecordEventAsync(key, Event("pull_request_review", "submitted", $$"""
                { "action": "submitted", "review": { "id": 7, "state": "approved", "user": { "login": "dana" } }, "pull_request": {{Pr("aaa111")}} }
                """), CancellationToken.None);
            await states.RecordEventAsync(key, Event("issue_comment", "created", """
                { "action": "created", "issue": { "number": 42, "pull_request": {} }, "comment": { "updated_at": "2026-12-19T08:30:00Z" } }
                """), CancellationToken.None);
            await states.RecordEventAsync(key, Event("status", null, """{ "sha": "aaa111", "context": "build", "state": "success" }"""),
                CancellationToken.None);
            await states.RecordEventAsync(key, Event("check_run", "completed", """
                { "action": "completed", "check_run": { "head_sha": "aaa111", "name": "lint", "status": "completed", "conclusion": "failure" } }
                """), CancellationToken.None);

            var state = (await states.GetAsync(key, 42, CancellationToken.None)).ShouldNotBeNull();
            state.State.ShouldBe("open");
            state.HeadSha.ShouldBe("aaa111");
            state.Title.ShouldBe("Lease renewal");
            state.Labels.ShouldBe(["review"]);
            state.RequestedReviewers.ShouldBe(["lee"]);
            state.RequestedTeams.ShouldBe(["platform"]);
            state.Mergeable.ShouldBe(true);
            state.Reviews["dana"].ShouldBe("APPROVED");
            state.CommentCursor.ShouldBe(new DateTimeOffset(2026, 12, 19, 8, 30, 0, TimeSpan.Zero));
            state.ChecksSha.ShouldBe("aaa111");
            state.Checks.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}").ShouldBe(["build=success", "lint=failure"]);

            // A push to the pull request's branch moves its head; the old head's checks are dropped at the next write of a new head.
            await states.RecordEventAsync(key, Event("push", null, """{ "ref": "refs/heads/feature/lease", "after": "bbb222" }"""),
                CancellationToken.None);
            (await states.GetAsync(key, 42, CancellationToken.None))!.HeadSha.ShouldBe("bbb222");
            await states.RecordEventAsync(key, Event("pull_request", "synchronize", $$"""{ "action": "synchronize", "pull_request": {{Pr("ccc333")}} }"""),
                CancellationToken.None);
            var moved = (await states.GetAsync(key, 42, CancellationToken.None))!;
            moved.HeadSha.ShouldBe("ccc333");
            moved.Checks.ShouldBeEmpty();
            moved.Reviews["dana"].ShouldBe("APPROVED", "reviews stay until a review event changes them");
            states.Numbers(key).ShouldBe([42]);

            // A comment on a pull request nobody tracks creates nothing.
            await states.RecordEventAsync(key, Event("issue_comment", "created", """
                { "action": "created", "issue": { "number": 77, "pull_request": {} }, "comment": { "updated_at": "2026-12-19T08:30:00Z" } }
                """), CancellationToken.None);
            (await states.GetAsync(key, 77, CancellationToken.None)).ShouldBeNull();
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C324_drift_names_what_a_fresh_read_changed()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            using var store = Store(root, time);
            var states = new ReviewPrStates(store, time, NullLogger<ReviewPrStates>.Instance);
            using var before = JsonDocument.Parse(Pr("aaa111"));
            using var after = JsonDocument.Parse(Pr("bbb222", title: "Lease renewal v2", draft: true, labels: "[]"));
            var held = states.FromPullRequest(null, before.RootElement, "read", mergeable: true);
            var fresh = states.FromPullRequest(held, after.RootElement, "reconcile", mergeable: true);

            ReviewPrStates.Drift(held, fresh).ShouldBe(["head", "title", "draft", "labels"]);
            ReviewPrStates.Drift(held, held with { RecordedAt = Start.AddDays(1), Source = "reconcile" }).ShouldBeEmpty();
            ReviewPrStates.Drift(null, fresh).ShouldBe(["missing"]);

            var model = GitHubCodeHost.ParsePullRequest(before.RootElement);
            ReviewPrStates.Drift(held, states.FromModel(held, model, "reconcile")).ShouldBeEmpty("a parsed read and the JSON agree");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public void A_merged_pull_request_says_who_merged_it()
    {
        static CodeHostPullRequest Read(string more) => GitHubCodeHost.ParsePullRequest(JsonDocument.Parse(
            $$"""{ "number": 7, "state": "closed", "head": { "sha": "a" }, "base": { "sha": "b" }, "merged_at": "2026-12-20T08:00:00Z"{{more}} }""").RootElement);
        Read(""", "merged_by": { "login": "erin" }""").MergedByLogin.ShouldBe("erin");
        Read(""", "merged_by": null""").MergedByLogin.ShouldBeNull();
        Read("").MergedByLogin.ShouldBeNull("a list does not say it");
    }

    [Test]
    public void C324_settings_refuse_negative_values_and_a_zero_interval()
    {
        var validator = new ReviewCodeHostCallSettingsValidator();
        validator.Validate(null, new ReviewCodeHostCallSettings()).Succeeded.ShouldBeTrue();
        var failed = validator.Validate(null, new ReviewCodeHostCallSettings
        {
            ReadScopeSeconds = -1, RefreshBudget = -2, Reconcile = new ReviewPrReconcileSettings { IntervalHours = 0 },
        });
        failed.Failed.ShouldBeTrue();
        failed.FailureMessage.ShouldContain("Review:CodeHostCalls:ReadScopeSeconds -1 is below 0.");
        failed.FailureMessage.ShouldContain("Review:CodeHostCalls:RefreshBudget -2 is below 0.");
        failed.FailureMessage.ShouldContain("Review:CodeHostCalls:Reconcile:IntervalHours 0 is below 1.");
        new StoreSettings().For(StoreSettings.PrState).Ttl.ShouldBe(TimeSpan.FromDays(7));
        new StoreSettings().For(StoreSettings.PrState).ArchiveRetentionOrDefault.ShouldBe(TimeSpan.FromDays(7));
        new StoreSettings().For(StoreSettings.CodeHost).MaxBytes.ShouldBe(256L << 20);
    }

    private static string Pr(string head, string title = "Lease renewal", bool draft = false, string labels = """[{ "name": "review" }]""") => $$"""
        { "number": 42, "title": "{{title}}", "body": "Renews the lease.", "state": "open", "draft": {{(draft ? "true" : "false")}},
          "mergeable": true, "user": { "login": "dana" }, "labels": {{labels}},
          "requested_reviewers": [{ "login": "lee" }], "requested_teams": [{ "slug": "platform" }],
          "head": { "ref": "feature/lease", "sha": "{{head}}" },
          "base": { "ref": "main", "sha": "base000", "repo": { "id": 501, "full_name": "acme/widgets" } },
          "updated_at": "2026-12-19T08:00:00Z" }
        """;

    private static ReviewWebhookEvent Event(string type, string? action, string payload, DateTimeOffset? produced = null)
    {
        using var doc = JsonDocument.Parse(payload);
        return new ReviewWebhookEvent(type, action, doc.RootElement.Clone(), Guid.NewGuid().ToString("D"), false, produced);
    }

    private static GitHubCodeHost Host(Func<HttpRequestMessage, string?, HttpResponseMessage> respond, TimeProvider time, LocalStore? store = null,
        ReviewCodeHostCallSettings? calls = null, ReviewPrStates? prStates = null, Microsoft.Extensions.Logging.ILogger<GitHubCodeHost>? logger = null)
    {
        var settings = new ReviewCodeHostSettings();
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub, BaseUrl = "https://ghe.example/api/v3/", Token = "tok-ghe" };
        var callSettings = Options.Create(calls ?? new ReviewCodeHostCallSettings());
        return new GitHubCodeHost(new HttpClient(new Handler(respond)), Options.Create(settings), new CodeHostResponseCache(store, callSettings),
            time: time, logger: logger, callSettings: callSettings, prStates: prStates);
    }

    private static HttpResponseMessage Json(string body, string? etag = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (etag is not null)
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        return response;
    }

    private static LocalStore Store(string root, TimeProvider time) =>
        new(root, new Monitor(new StoreSettings()), time, NullLogger<LocalStore>.Instance);

    private static string Root() => Path.Combine(Path.GetTempPath(), "antiphon-c324-tests", Guid.NewGuid().ToString("N"));

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class Monitor(StoreSettings value) : IOptionsMonitor<StoreSettings>
    {
        public StoreSettings CurrentValue => value;

        public StoreSettings Get(string? name) => value;

        public IDisposable? OnChange(Action<StoreSettings, string?> listener) => null;
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<GitHubCodeHost>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
                Lines.Add(formatter(state, exception));
        }
    }

    /// <summary>Answers each request from <c>respond</c>, given the request and its body.</summary>
    private sealed class Handler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = respond(request, content);
            response.RequestMessage ??= request;
            return response;
        }
    }
}
