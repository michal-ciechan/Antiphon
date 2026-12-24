using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Realtime;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// Sign-in with GitHub (<c>Review:Auth:Mode</c> GitHub) against the real host and Postgres, with GitHub's
/// OAuth answers and each person's repo access faked: the API needs a session, a sign-in round trip sets
/// one for the GitHub login, a person decides gates only on repos they can write to, someone with no
/// access gets no session, a forged state is refused, and signing out ends the session.
/// </summary>
[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewSignInApiTests.Factory>(Shared = SharedType.PerClass)]
public partial class ReviewSignInApiTests(ReviewSignInApiTests.Factory factory)
{
    private const string WritableRepo = "acme/billing";

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [Test]
    public async Task The_api_needs_a_session_but_the_sign_in_routes_and_version_stay_open()
    {
        using var client = NewClient();

        var runs = await client.GetAsync("/api/review-runs");
        runs.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await runs.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe("sign_in_required");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var status = await client.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
        status.GetProperty("mode").GetString().ShouldBe("GitHub");
        status.GetProperty("signedIn").GetBoolean().ShouldBeFalse();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task Resolving_intake_requires_an_instance_wide_cookie_in_GitHub_mode()
    {
        const string route = "/api/review-runs/resolve";
        var request = new { text = Path.Combine(Path.GetTempPath(), $"antiphon-unconfigured-{Guid.NewGuid():N}") };

        using var unsigned = NewClient();
        using var unauthenticated = await unsigned.PostAsJsonAsync(route, request);
        unauthenticated.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var restricted = NewClient();
        await SignInAsync(restricted, "dev-code", "/reviews");
        restricted.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        using var denied = await restricted.PostAsJsonAsync(route, request);
        using var missing = await restricted.PostAsJsonAsync("/api/review-runs/missing", request);
        await AssertMaskedAsync(denied, missing, route);

        using var instance = NewClient();
        await SignInAsync(instance, "boss-code", "/reviews");
        using var resolved = await instance.PostAsJsonAsync(route, request);
        resolved.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await resolved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString().ShouldBe("Unresolved");
    }

    [Test]
    public async Task A_signed_in_person_acts_as_their_login_and_decides_only_where_they_can_write()
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        using var seeded = await SeedDemoAsync(boss);
        seeded.EnsureSuccessStatusCode();

        using var client = NewClient();
        var landed = await SignInAsync(client, "dev-code", "/reviews/queue?scope=All");
        landed.ShouldBe("/reviews/queue?scope=All");

        var me = await client.GetFromJsonAsync<JsonElement>("/api/review-me");
        me.GetProperty("login").GetString().ShouldBe("dev");
        me.GetProperty("displayName").GetString().ShouldBe("Dev Eloper");
        var status = await client.GetFromJsonAsync<JsonElement>("/api/review-auth/status");
        status.GetProperty("signedIn").GetBoolean().ShouldBeTrue();
        status.GetProperty("login").GetString().ShouldBe("dev");

        static async Task<(string Repo, JsonElement Gate)[]> QueueAsync(HttpClient caller) =>
            (await caller.GetFromJsonAsync<JsonElement>("/api/review-queue?scope=All")).GetProperty("items").EnumerateArray()
            .Select(i => (Repo: i.GetProperty("run").GetProperty("subject").GetProperty("repo").GetString()!, Gate: i.GetProperty("gate")))
            .ToArray();
        var visible = await QueueAsync(client);
        visible.ShouldNotBeEmpty();
        visible.ShouldAllBe(i => i.Repo.Equals(WritableRepo, StringComparison.OrdinalIgnoreCase));
        visible.ShouldAllBe(i => i.Gate.GetProperty("viewerCanDecide").GetBoolean());
        var operatorQueue = await QueueAsync(boss);
        operatorQueue.ShouldContain(i => i.Repo == "antiphon/antiphon" && i.Gate.GetProperty("allowedDecisions").GetArrayLength() > 0);

        var list = (await client.GetFromJsonAsync<JsonElement>("/api/review-runs")).GetProperty("items").EnumerateArray().ToArray();
        list.ShouldNotBeEmpty();
        list.ShouldAllBe(i => i.GetProperty("subject").GetProperty("repo").GetString()!.Equals(WritableRepo, StringComparison.OrdinalIgnoreCase));
        var kpis = await client.GetFromJsonAsync<JsonElement>("/api/review-runs/kpis");
        kpis.GetProperty("waitingOnHumans").GetInt32().ShouldBe(visible.Length);
    }

    [Test]
    public async Task GitHub_sign_in_skips_the_header_viewer_permission_check()
    {
        // GitHub #96 (CARD-2196): sign-in checks repo access at sign-in; HeaderViewerRequiredRepoPermission is for header viewers.
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        try
        {
            settings.HeaderViewerRequiredRepoPermission = "admin";
            using var boss = NewClient();
            await SignInAsync(boss, "boss-code", "/reviews");
            using var seeded = await SeedDemoAsync(boss);
            seeded.EnsureSuccessStatusCode();
            using var client = NewClient();
            await SignInAsync(client, "dev-code", "/reviews");

            var items = (await client.GetFromJsonAsync<JsonElement>("/api/review-queue?scope=All")).GetProperty("items").EnumerateArray().ToArray();
            items.ShouldNotBeEmpty();
            items.ShouldAllBe(i => i.GetProperty("gate").GetProperty("viewerCanDecide").GetBoolean());
        }
        finally
        {
            settings.HeaderViewerRequiredRepoPermission = null;
        }
    }

    [Test]
    public async Task A_restricted_hub_subscriber_receives_a_content_free_review_notification()
    {
        using var dev = NewClient();
        var state = await StartAsync(dev, "/reviews");
        using var callback = await dev.GetAsync($"/api/review-auth/callback?code=dev-code&state={Uri.EscapeDataString(state)}");
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var cookie = string.Join("; ", callback.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var hub = factory.Server.CreateWebSocketClient();
        hub.ConfigureRequest = request => request.Headers.Cookie = cookie;
        using var socket = await hub.ConnectAsync(new Uri("ws://localhost/hubs/antiphon"), ct);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e").AsMemory(),
            WebSocketMessageType.Text, true, ct);

        var buffer = new byte[4096];
        async Task<JsonElement> ReceiveAsync()
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            received.EndOfMessage.ShouldBeTrue();
            received.MessageType.ShouldBe(WebSocketMessageType.Text);
            using var message = JsonDocument.Parse(buffer.AsMemory(0, received.Count - 1));
            return message.RootElement.Clone();
        }

        (await ReceiveAsync()).GetRawText().ShouldBe("{}");
        var invocation = JsonSerializer.Serialize(new { type = 1, invocationId = "join", target = "JoinGroup", arguments = new[] { "fixture-resource" } });
        await socket.SendAsync(Encoding.UTF8.GetBytes(invocation + "\u001e").AsMemory(), WebSocketMessageType.Text, true, ct);
        var deniedJoin = await ReceiveAsync();
        deniedJoin.GetProperty("invocationId").GetString().ShouldBe("join");
        deniedJoin.GetProperty("error").GetString()!.ShouldContain("instance-wide access");

        var bus = ActivatorUtilities.CreateInstance<EventBus>(factory.Services);
        await bus.PublishToGroupAsync("fixture-resource", "ArbitraryResourceEvent", new { }, ct);
        await bus.PublishToAllAsync("AgentTaskChanged", new { taskId = Guid.NewGuid() }, ct);
        await bus.PublishToAllAsync(ReviewService.RunChangedEvent, new ReviewRunChangedEvent(Guid.NewGuid()), ct);
        var notification = await ReceiveAsync();
        notification.GetProperty("target").GetString().ShouldBe(ReviewService.RunChangedEvent);
        notification.GetProperty("arguments")[0].GetRawText().ShouldBe("{}");
    }

    [Test]
    public async Task Restricted_task_and_session_reads_mask_another_repositorys_inline_pack()
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        using var seeded = await SeedDemoAsync(boss);
        seeded.EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Where(r => r.Subject.Repo == "acme/orders-service")
            .Select(r => new { r.Id, r.Subject.Repo, r.Subject.PrNumber, r.Subject.HeadSha }).FirstAsync();
        var allowedRun = await db.ReviewRuns.Where(r => r.Subject.Repo == WritableRepo).Select(r => r.Id).FirstAsync();
        const string group = "task-visibility";
        const string pack = "Private context for the orders repository.";
        const string report = "Private findings for the orders repository.";
        var now = DateTime.UtcNow;
        var nodeId = Guid.NewGuid();
        var allowedNode = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var taskId = ReviewPackTaskIdentity.ForAttempt(run.Id, 1, group, nodeId, 1);
        var allowedTask = ReviewPackTaskIdentity.ForAttempt(allowedRun, 1, group, allowedNode, 1);
        var brief = DelegationReviewAgentRunner.BuildCreateRequest(
            new ReviewAgentRequest(run.Id, 1, 1, group, pack, "", [], run.Repo, run.PrNumber, run.HeadSha, 1,
                NodeExecutionId: nodeId), new ReviewAgentSettings());
        brief.Goal.ShouldContain(pack);
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = nodeId, RunId = run.Id, Iteration = 1, ItemKey = group, NodeId = "reviewer",
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Waiting, StartedAt = now,
        });
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = allowedNode, RunId = allowedRun, Iteration = 1, ItemKey = group, NodeId = "reviewer",
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Waiting, StartedAt = now,
        });
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, DefinitionName = "claude", Cwd = Path.GetTempPath(), Status = SessionStatus.Stopped,
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, AgentSessionId = sessionId, Goal = brief.Goal, Title = brief.Title!,
            Result = report, Role = AgentTaskRole.Review, Status = AgentTaskStatus.Succeeded,
            WorkingDirectory = Path.GetTempPath(), CreatedAt = now, CompletedAt = now,
            ReviewerRunId = run.Id, ReviewerNodeId = nodeId, ReviewerAttempt = 1,
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = allowedTask, RootTaskId = allowedTask, Goal = "Authorized billing review", Title = "Billing review",
            Role = AgentTaskRole.Review, Status = AgentTaskStatus.Succeeded, WorkingDirectory = Path.GetTempPath(),
            CreatedAt = now, CompletedAt = now, ReviewerRunId = allowedRun, ReviewerNodeId = allowedNode, ReviewerAttempt = 1,
        });
        var legacyTask = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = legacyTask, RootTaskId = legacyTask, Goal = "Legacy review fixture", Title = "Legacy review",
            Role = AgentTaskRole.Review, Status = AgentTaskStatus.Succeeded, WorkingDirectory = Path.GetTempPath(),
            CreatedAt = now, CompletedAt = now,
        });
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Created, Detail = pack, At = now,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            AgentSessionId = sessionId, Sequence = 1, Kind = TranscriptKinds.UserPrompt, Text = brief.Goal, CreatedAt = now,
        });
        var pat = "ghp_" + new string('a', 36);
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            AgentSessionId = sessionId, Sequence = 2, Kind = TranscriptKinds.AssistantText, Text = $"used {pat}", CreatedAt = now,
        });
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, ExecutionTaskId = taskId, Body = brief.Goal,
            Origin = QueuedMessageOrigin.Delegation, Sequence = 1,
        });
        await db.SaveChangesAsync();

        var detail = await boss.GetFromJsonAsync<JsonElement>($"/api/agent-tasks/{taskId}");
        detail.GetProperty("goal").GetString()!.ShouldContain(pack);
        detail.GetProperty("result").GetString().ShouldBe(report);
        var transcript = await boss.GetStringAsync($"/api/sessions/{sessionId}/transcript");
        transcript.ShouldContain(pack);
        transcript.ShouldContain("used ghp_***");
        transcript.ShouldNotContain(pat);
        (await boss.GetStringAsync($"/api/sessions/{sessionId}/messages")).ShouldContain(pack);
        var legacy = await boss.GetFromJsonAsync<JsonElement>($"/api/agent-tasks/{legacyTask}");
        legacy.GetProperty("goal").GetString().ShouldBe("Legacy review fixture");

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/reviews");
        dev.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        var own = await dev.GetFromJsonAsync<JsonElement>($"/api/agent-tasks/{allowedTask}");
        own.GetProperty("goal").GetString().ShouldBe("Authorized billing review");
        var missing = Guid.NewGuid();
        foreach (var (route, known, absent) in new (string Route, string Known, string Absent)[]
        {
            ("/api/agent-tasks/{0}", taskId.ToString("D"), missing.ToString("D")),
            ("/api/agent-tasks/{0}", taskId.ToString("N")[..8], missing.ToString("N")[..8]),
            ("/api/agent-tasks/{0}", legacyTask.ToString("D"), missing.ToString("D")),
            ("/api/agent-tasks/{0}", legacyTask.ToString("N")[..8], missing.ToString("N")[..8]),
            ("/api/agent-tasks?rootId={0}", taskId.ToString("D"), missing.ToString("D")),
            ("/api/sessions/{0}/buffer", sessionId.ToString("D"), missing.ToString("D")),
            ("/api/sessions/{0}/transcript", sessionId.ToString("D"), missing.ToString("D")),
            ("/api/sessions/{0}/messages", sessionId.ToString("D"), missing.ToString("D")),
            ("/api/sessions/{0}/pending-notes", sessionId.ToString("D"), missing.ToString("D")),
            ("/api/audit/conversation?workflowId={0}", run.Id.ToString("D"), missing.ToString("D")),
        })
        {
            using var denied = await dev.GetAsync(string.Format(route, known));
            using var absentResponse = await dev.GetAsync(string.Format(route, absent));
            await AssertMaskedAsync(denied, absentResponse, route);
        }
    }

    [Test]
    public async Task A_poll_with_no_repositories_in_scope_preserves_another_repositorys_history()
    {
        using var boss = NewClient();
        using var dev = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        await SignInAsync(dev, "dev-code", "/reviews");
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // The local host cannot list pull requests. Its failed check gives us history without network IO.
        settings.Repos = [new ReviewPollingRepo { Host = ReviewHost.Local, Repo = "private/local" }];
        try
        {
            using var checkedByBoss = await boss.PostAsync("/api/review-polling/poll", null);
            checkedByBoss.EnsureSuccessStatusCode();
            var before = (await checkedByBoss.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("lastPass");
            before.GetProperty("repos").EnumerateArray().Single().GetProperty("repo").GetString().ShouldBe("private/local");
            using var checkedByDev = await dev.PostAsync("/api/review-polling/poll", null);
            checkedByDev.EnsureSuccessStatusCode();
            var restricted = await checkedByDev.Content.ReadFromJsonAsync<JsonElement>();
            restricted.GetProperty("repos").GetArrayLength().ShouldBe(0);
            restricted.GetProperty("running").GetBoolean().ShouldBeFalse();
            restricted.GetProperty("lastPass").ValueKind.ShouldBe(JsonValueKind.Null);
            var after = (await boss.GetFromJsonAsync<JsonElement>("/api/review-polling")).GetProperty("lastPass");
            after.GetRawText().ShouldBe(before.GetRawText());
        }
        finally
        {
            settings.Repos = original;
        }
    }

    [Test]
    public async Task Disjoint_manual_polls_have_independent_running_state_and_timestamps()
    {
        const string privateRepo = "acme/orders-polling";
        const string devRepo = "acme/dev-polling";
        using var dev = NewClient();
        using var other = NewClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        settings.Repos = [new ReviewPollingRepo { Repo = privateRepo }, new ReviewPollingRepo { Repo = devRepo }];
        // The shared host lists every PR other cases opened (670, 671, 679, ...); these repos list none, so the
        // passes start no runs that a later case's dev-visible run list would see.
        var originalFilter = factory.PollingHost.ContainsPullRequest;
        factory.PollingHost.ContainsPullRequest = (target, number) =>
            target.Repo is not (privateRepo or devRepo) && originalFilter?.Invoke(target, number) != false;
        factory.PollingHost.BeforeListOpen = async (target, ct) =>
        {
            if (target.Repo != privateRepo)
                return;
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellation = deadline.Token;
        Task<HttpResponseMessage>? otherPass = null;
        try
        {
            await SignInAsync(dev, "dev-code", "/reviews");
            await SignInAsync(other, "orders-code", "/reviews");
            otherPass = other.PostAsync("/api/review-polling/poll", null, cancellation);
            await entered.Task.WaitAsync(cancellation);
            var otherState = await other.GetFromJsonAsync<JsonElement>("/api/review-polling", cancellation);
            otherState.GetProperty("running").GetBoolean().ShouldBeTrue();
            var devState = await dev.GetFromJsonAsync<JsonElement>("/api/review-polling", cancellation);
            devState.GetProperty("running").GetBoolean().ShouldBeFalse();
            devState.GetProperty("lastPass").ValueKind.ShouldBe(JsonValueKind.Null);

            using var checkedByDev = await dev.PostAsync("/api/review-polling/poll", null, cancellation);
            checkedByDev.EnsureSuccessStatusCode();
            var during = await checkedByDev.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellation);
            during.GetProperty("running").GetBoolean().ShouldBeFalse();
            var devHistory = during.GetProperty("lastPass");
            devHistory.GetProperty("repos").EnumerateArray().Single().GetProperty("repo").GetString().ShouldBe(devRepo);
            otherPass.IsCompleted.ShouldBeFalse();

            release.TrySetResult();
            using var checkedByOther = await otherPass;
            otherPass = null;
            checkedByOther.EnsureSuccessStatusCode();
            var after = await dev.GetFromJsonAsync<JsonElement>("/api/review-polling", cancellation);
            after.GetProperty("lastPass").GetRawText().ShouldBe(devHistory.GetRawText());
        }
        finally
        {
            release.TrySetResult();
            factory.PollingHost.BeforeListOpen = null;
            factory.PollingHost.ContainsPullRequest = originalFilter;
            settings.Repos = original;
            if (otherPass is not null)
            {
                try { using var finished = await otherPass; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }
    }

    [Test]
    public async Task S1_repository_scoped_reads_mask_outside_and_missing_ids()
    {
        using var client = NewClient();
        using (var boss = NewClient())
        {
            await SignInAsync(boss, "boss-code", "/reviews");
            using var seeded = await SeedDemoAsync(boss);
            seeded.EnsureSuccessStatusCode();
        }

        var (allowedRun, otherRun, sharedRevision, otherRevision) = await PinOtherRevisionAsync();
        var missingId = Guid.NewGuid();
        var policy = $"/api/review-runs/{allowedRun}/workflow-policy";
        (string Route, Guid Allowed, Guid Outside)[] reads =
        [
            ("/api/review-runs/{0}", allowedRun, otherRun),
            ("/api/review-workflows/revisions/{0}", sharedRevision, otherRevision),
            ("/api/review-runs/{0}/workflow-policy", allowedRun, otherRun),
            ($"{policy}?revisionId={{0}}", sharedRevision, otherRevision),
            ("/api/review-runs/{0}/findings", allowedRun, otherRun),
            ("/api/review-runs/{0}/packs/1/fixture", allowedRun, otherRun),
        ];

        foreach (var (route, allowed, _) in reads)
        {
            using var signedOut = await client.GetAsync(string.Format(route, allowed));
            signedOut.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, route);
        }
        using var signedOutValidation = await client.PostAsJsonAsync("/api/review-workflows/validate", new { });
        signedOutValidation.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await SignInAsync(client, "dev-code", "/reviews");
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        foreach (var (route, allowed, outside) in reads)
        {
            using var visible = await client.GetAsync(string.Format(route, allowed));
            visible.StatusCode.ShouldBe(HttpStatusCode.OK, route);
            using var denied = await client.GetAsync(string.Format(route, outside));
            using var missing = await client.GetAsync(string.Format(route, missingId));
            await AssertMaskedAsync(denied, missing, route);
        }

        using var signedInValidation = await client.PostAsJsonAsync("/api/review-workflows/validate", new { });
        signedInValidation.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task Repository_scoped_writes_mask_denied_and_missing_ids_without_changes_or_events()
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        using var seeded = await SeedDemoAsync(boss);
        seeded.EnsureSuccessStatusCode();
        var runs = (await seeded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().ToArray();
        Guid Run(int prNumber) => runs.Single(run => run.GetProperty("subject").GetProperty("prNumber").ValueKind == JsonValueKind.Number
            && run.GetProperty("subject").GetProperty("prNumber").GetInt32() == prNumber).GetProperty("id").GetGuid();
        var findingRunId = Run(812);
        var gateRunId = Run(2051);
        var allowedRunId = Run(441);
        var gateRun = await boss.GetFromJsonAsync<JsonElement>($"/api/review-runs/{gateRunId}");
        var gate = gateRun.GetProperty("gates")[0].GetProperty("id").GetGuid();
        var findings = await boss.GetFromJsonAsync<JsonElement>($"/api/review-runs/{findingRunId}/findings");
        var finding = findings.GetProperty("items")[0].GetProperty("id").GetGuid();
        var batch = new { responses = new[] { new { findingId = finding, action = "Fixed" } } };
        var missingBatch = new { responses = new[] { new { findingId = Guid.NewGuid(), action = "Fixed" } } };

        using var dev = NewClient();
        await SignInAsync(dev, "dev-code", "/reviews");
        dev.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        var missing = Guid.NewGuid();
        await SetGateStatusAsync(ReviewQueueItemStatus.Done);
        (string Route, Guid Denied, Guid Missing, object Body, object MissingBody)[] writes =
        [
            ("/api/review-runs/{0}/refresh", findingRunId, missing, new { }, new { }),
            ("/api/review-runs/{0}/rounds", findingRunId, missing, new { }, new { }),
            // CARD-2540 review D-2: Pause and Resume on a run outside the sign-in's repositories are the masked 404.
            ("/api/review-runs/{0}/pause", findingRunId, missing, new { reason = "fixture" }, new { reason = "fixture" }),
            ("/api/review-runs/{0}/resume", findingRunId, missing, new { }, new { }),
            ("/api/review-runs/{0}/responses", findingRunId, missing, batch, batch),
            ("/api/review-runs/{0}/responses", allowedRunId, allowedRunId, batch, missingBatch),
            ("/api/review-findings/{0}/responses", finding, missing, new { action = "Fixed" }, new { action = "Fixed" }),
            ("/api/review-gates/{0}/assign", gate, missing, new { login = "dev" }, new { login = "dev" }),
            ("/api/review-gates/{0}/pass", gate, missing, new { reason = "fixture" }, new { reason = "fixture" }),
            ("/api/review-gates/{0}/decision", gate, missing, new { decision = "Approve" }, new { decision = "Approve" }),
        ];

        var stateRoutes = new[] { $"/api/review-runs/{findingRunId}", $"/api/review-runs/{findingRunId}/findings",
            $"/api/review-runs/{gateRunId}", $"/api/review-runs/{allowedRunId}" };
        var before = await Task.WhenAll(stateRoutes.Select(route => boss.GetStringAsync(route)));
        factory.Events.Clear();
        foreach (var (route, outside, absent, body, missingBody) in writes)
        {
            using var denied = await dev.PostAsJsonAsync(string.Format(route, outside), body);
            using var nonexistent = await dev.PostAsJsonAsync(string.Format(route, absent), missingBody);
            await AssertMaskedAsync(denied, nonexistent, route);
        }

        (await Task.WhenAll(stateRoutes.Select(route => boss.GetStringAsync(route)))).ShouldBe(before);
        factory.Events.PublishedEvents.ShouldNotContain(e => e.EventName == ReviewService.RunChangedEvent);

        await SetGateStatusAsync(ReviewQueueItemStatus.Assigned);
        using var refresh = await boss.PostAsJsonAsync($"/api/review-runs/{findingRunId}/refresh", new { });
        refresh.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        factory.Events.PublishedEvents.Where(e => e.EventName == ReviewService.RunChangedEvent)
            .Select(e => e.Payload).OfType<ReviewRunChangedEvent>().ShouldContain(e => e.RunId == findingRunId);
        using var assign = await boss.PostAsJsonAsync($"/api/review-gates/{gate}/assign", new { login = "dev" });
        assign.StatusCode.ShouldBe(HttpStatusCode.OK);
        var assigned = await assign.Content.ReadFromJsonAsync<JsonElement>();
        assigned.GetProperty("assigneeLogin").GetString().ShouldBe("dev");
        assigned.GetProperty("allowedDecisions").GetArrayLength().ShouldBeGreaterThan(0);

        async Task SetGateStatusAsync(ReviewQueueItemStatus status)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewGates.Where(g => g.Id == gate).ExecuteUpdateAsync(update => update.SetProperty(g => g.Status, status)))
                .ShouldBe(1);
        }
    }

    private static async Task AssertMaskedAsync(HttpResponseMessage denied, HttpResponseMessage missing, string route)
    {
        denied.StatusCode.ShouldBe(HttpStatusCode.NotFound, route);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound, route);
        denied.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json", route);
        denied.Headers.GetValues("X-Correlation-Id").ShouldBe(["review-repository-scope"], route);
        ResponseHeaders(denied).ShouldBe(ResponseHeaders(missing), route);
        (await denied.Content.ReadAsByteArrayAsync()).ShouldBe(await missing.Content.ReadAsByteArrayAsync(), route);
        (await denied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("not_found", route);
    }

    private static string[] ResponseHeaders(HttpResponseMessage response) => response.Headers.Concat(response.Content.Headers)
        .OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
        .Select(header => $"{header.Key}: {string.Join(", ", header.Value)}").ToArray();

    [Test]
    [Arguments("eligible")]
    [Arguments("busy")]
    [Arguments("enqueue-failure")]
    [Arguments("restart")]
    public async Task Reviewer_pack_fetch_uses_the_recipient_task_grant_after_confirmed_queue_delivery(string scenario)
    {
        using var boss = NewClient();
        await SignInAsync(boss, "boss-code", "/reviews");
        using var seeded = await SeedDemoAsync(boss);
        seeded.EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var current = await db.ReviewRuns.Where(run => run.Subject.PrNumber == 441 && run.Status == ReviewRunStatus.AtGate)
            .SelectMany(run => run.Iterations).OrderByDescending(row => row.Iteration).FirstAsync();
        var runId = current.RunId;
        var iteration = current.Iteration;
        var group = "queue-pack-" + Guid.NewGuid().ToString("N");
        var content = "# Reviewer context\n\n" + new string('x', 20_000);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var nodeId = Guid.NewGuid();
        var otherNodeId = Guid.NewGuid();
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = nodeId, RunId = runId, Iteration = iteration, ItemKey = group, NodeId = "reviewer",
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Running, StartedAt = DateTime.UtcNow,
        });
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = otherNodeId, RunId = runId, Iteration = iteration, ItemKey = group + "-other", NodeId = "reviewer",
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Running, StartedAt = DateTime.UtcNow,
        });
        db.ReviewContextPacks.AddRange(
            new ReviewContextPack { Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, GroupKey = group, Content = content, Hash = hash },
            new ReviewContextPack { Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, GroupKey = group + "-other", Content = "other pack" });
        await db.SaveChangesAsync();

        var request = new ReviewAgentRequest(runId, iteration, current.Round, group, content, hash, ["SEED-0001"], WritableRepo, 441,
            new string('a', 40), 1, NodeExecutionId: nodeId);
        var create = DelegationReviewAgentRunner.BuildCreateRequest(request, new ReviewAgentSettings());
        create.Goal.ShouldContain($"/api/review-runs/{runId:D}/packs/{iteration}/{group}");
        var taskId = ReviewPackTaskIdentity.ForAttempt(runId, iteration, group, nodeId, 1);
        var (token, tokenHash) = AgentTaskService.NewToken();
        var fault = new ThrowOnceSaveInterceptor(when: context => context.ChangeTracker.Entries<SessionQueuedMessage>()
            .Any(entry => entry.State == EntityState.Added && entry.Entity.ExecutionTaskId == taskId));
        var restart = scenario == "restart";
        var options = new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConnectionString = db.Database.GetConnectionString(),
            ClaudeDialogObservation = true,
            Delegation = new DelegationSettings { BriefInlineMaxBytes = 12_000 },
            ConfigureDbContext = scenario == "enqueue-failure" ? builder => builder.AddInterceptors(fault) : null,
            PreserveDatabaseOnDispose = restart,
        };
        Guid sessionId;
        Guid agentId;
        string tempRoot;
        DispatchBriefEnsureRequest ensure;
        Guid messageId;
        await using (var harness = await BridgeQueueHarness.CreateAsync(options))
        {
            sessionId = harness.SessionId;
            agentId = harness.AgentId;
            tempRoot = harness.TempRoot;
            var started = await db.AgentSessions.Where(s => s.Id == sessionId).Select(s => s.StartedAt).SingleAsync();
            var task = new AgentTask
            {
                Id = taskId, RootTaskId = taskId, AgentId = agentId, AgentSessionId = sessionId, Goal = create.Goal,
                Title = create.Title!, AgentKind = AgentKind.ClaudeCode, Role = create.Role, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = harness.TempRoot,
                Status = AgentTaskStatus.Dispatched, CreatedAt = started, DispatchedAt = started, TokenHash = tokenHash,
                ReviewerRunId = runId, ReviewerNodeId = nodeId, ReviewerAttempt = 1,
            };
            db.AgentTasks.Add(task);
            var otherTaskId = ReviewPackTaskIdentity.ForAttempt(runId, iteration, group + "-other", otherNodeId, 1);
            db.AgentTasks.Add(new AgentTask
            {
                Id = otherTaskId, RootTaskId = otherTaskId, AgentId = agentId, AgentSessionId = sessionId,
                Goal = "Other reviewer", Title = "Other reviewer", AgentKind = AgentKind.ClaudeCode, Role = create.Role,
                Workspace = WorkspaceMode.Worktree, WorkingDirectory = harness.TempRoot, Status = AgentTaskStatus.Dispatched,
                CreatedAt = started, DispatchedAt = started, TokenHash = AgentTaskService.NewToken().Hash,
                ReviewerRunId = runId, ReviewerNodeId = otherNodeId, ReviewerAttempt = 1,
            });
            await db.SaveChangesAsync();
            ensure = new DispatchBriefEnsureRequest(taskId, task.Attempt, sessionId, started, started);

            if (scenario is "busy" or "restart")
                await harness.MarkWorkingAsync();
            if (scenario == "enqueue-failure")
            {
                var failure = await Should.ThrowAsync<InvalidOperationException>(() => harness.Queue.EnsureDispatchBriefAsync(ensure, default));
                failure.Message.ShouldBe("ThrowOnceSaveInterceptor: SavingChangesAsync");
                (await db.SessionQueuedMessages.AnyAsync(m => m.ExecutionTaskId == taskId)).ShouldBeFalse();
                harness.Adapter.SubmittedBodies.ShouldBeEmpty();
            }

            var created = await harness.Queue.EnsureDispatchBriefAsync(ensure, default);
            created.Inserted.ShouldBeTrue();
            messageId = created.MessageId.ShouldNotBeNull();
            if (scenario is "busy" or "restart")
            {
                harness.Adapter.SubmittedBodies.ShouldBeEmpty();
                (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == messageId)).Status.ShouldBe(QueuedMessageStatus.Pending);
            }
            if (scenario == "busy")
            {
                await harness.MarkIdleAsync();
                await harness.Queue.OnTurnEndAsync(sessionId, default);
            }
            if (!restart)
            {
                await AssertPackReceivedAsync(db, taskId, sessionId, runId, iteration, group, token, content);
                return;
            }
        }

        await BridgeQueueHarness.TempRootCleanup.FinishAsync(tempRoot, preserveDatabase: false, async () =>
        {
            await using var recovered = await BridgeQueueHarness.CreateAsync(options with
            {
                AttachSessionId = sessionId, AttachAgentId = agentId, PreserveDatabaseOnDispose = false,
            });
            var existing = await recovered.Queue.EnsureDispatchBriefAsync(ensure, default);
            existing.Inserted.ShouldBeFalse();
            existing.MessageId.ShouldBe(messageId);
            await recovered.MarkIdleAsync();
            await recovered.Queue.FlushIfIdleAsync(sessionId, default);
            await AssertPackReceivedAsync(db, taskId, sessionId, runId, iteration, group, token, content);
        });
    }

    private async Task AssertPackReceivedAsync(AppDbContext db, Guid taskId, Guid sessionId, Guid runId, int iteration, string group,
        string token, string content)
    {
        var row = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.ExecutionTaskId == taskId);
        row.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        row.DeliveryAttempts.ShouldBe(1);
        var prompt = await db.TranscriptEntries.AsNoTracking().SingleAsync(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt);
        PromptSubmissionMatch.IsCompleteIn(row.Body, prompt.Text!).ShouldBeTrue();
        var brief = prompt.Text!;
        if (DispatchBriefEvidence.TryReadPointerLocation(brief, TypedBodySpill.TryReadOpeningTaskMarker(brief), out var path))
        {
            var cwd = await db.AgentSessions.Where(session => session.Id == sessionId).Select(session => session.Cwd).SingleAsync();
            brief = await File.ReadAllTextAsync(Path.Combine(cwd, path));
        }
        var packRoute = $"/api/review-runs/{runId:D}/packs/{iteration}/{group}";
        brief.ShouldContain(packRoute);
        brief.ShouldContain("ANTIPHON_TASK_TOKEN");

        using var unsigned = NewClient();
        using var needsCredential = await unsigned.GetAsync(packRoute);
        needsCredential.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var reviewer = NewClient();
        reviewer.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, token);
        reviewer.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
        using var fetched = await reviewer.GetAsync(packRoute);
        fetched.StatusCode.ShouldBe(HttpStatusCode.OK);
        fetched.Content.Headers.ContentType!.MediaType.ShouldBe("text/markdown");
        (await fetched.Content.ReadAsStringAsync()).ShouldBe(content);
        using var unrelated = await reviewer.GetAsync(packRoute + "-other");
        using var missing = await reviewer.GetAsync(packRoute + "-missing");
        await AssertMaskedAsync(unrelated, missing, packRoute);
        var queries = new FullCommandCounter();
        await using (var observed = new AppDbContext(TestDbFixture.CreateDbContextOptions(db.Database.GetConnectionString()!, queries)))
        {
            await using var services = factory.Services.CreateAsyncScope();
            var reads = new ReviewReadScope(new ReviewStore(observed), factory.Services.GetRequiredService<IOptions<ReviewSettings>>(),
                services.ServiceProvider.GetRequiredService<CodeHostRouter>());
            var viewer = new ReviewViewer("task", null, []);
            (await reads.GetContextPackAsync(viewer, runId, iteration, group + "-other", token, default)).ShouldBeNull();
            var wrongGroup = queries.Commands.ToArray();
            queries.Reset();
            (await reads.GetContextPackAsync(viewer, runId, iteration, group + "-missing", token, default)).ShouldBeNull();
            queries.Commands.ShouldBe(wrongGroup);
            queries.Total.ShouldBe(1, "a mismatch should stop after loading the credential's binding");
        }
        using var detail = await reviewer.GetAsync($"/api/review-runs/{runId:D}");
        detail.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await db.AgentTasks.Where(task => task.Id == taskId)
            .ExecuteUpdateAsync(update => update.SetProperty(task => task.Status, AgentTaskStatus.Succeeded));
        using var expired = await reviewer.GetAsync(packRoute);
        await AssertMaskedAsync(expired, missing, packRoute);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Refresh_retires_the_old_reviewer_and_accepts_only_the_current_pack_credential(bool busy)
    {
        // One PR per case: a PR keeps its open run across cases of the shared host (GH-56).
        var number = busy ? 671 : 670;
        const string group = "refresh-fixture";
        var pr = factory.PollingHost.Open(number, "Review fixture", "tester", new string('a', 40), new string('b', 40), [], "");
        using var operatorClient = NewClient();
        await SignInAsync(operatorClient, "boss-code", "/reviews");
        using var created = await operatorClient.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = WritableRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var runId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var (oldNode, oldTask, oldSession, oldGeneration, oldToken) = await AddReviewerAsync(1, "first iteration");
        var adapter = new FakeAgentProtocolAdapter();
        var runtime = factory.Services.GetRequiredService<AgentSessionRuntime>();
        runtime.Register(oldSession, adapter);
        runtime.SetTestAcceptedStartedAt(oldSession, oldGeneration);
        if (busy)
            await SetWorkingAsync(oldSession, working: true);
        using var oldReviewer = Reviewer(oldToken);
        using var original = await oldReviewer.GetAsync(PackRoute(1));
        original.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await original.Content.ReadAsStringAsync()).ShouldBe("first iteration");

        pr.Push(new string('c', 40), [], "");
        using var refreshed = await operatorClient.PostAsync($"/api/review-runs/{runId:D}/refresh", null);
        refreshed.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var retired = await db.ReviewNodeExecutions.SingleAsync(node => node.Id == oldNode);
            retired.Status.ShouldBe(ReviewNodeStatus.Skipped);
            retired.Outcome.ShouldBe(ReviewNodeExecution.SupersededOutcome);
            retired.CompletedAt.ShouldNotBeNull();
            (await db.AgentTasks.SingleAsync(task => task.Id == oldTask)).Status.ShouldBe(
                busy ? AgentTaskStatus.Working : AgentTaskStatus.Canceled);
            (await db.AgentSessions.SingleAsync(session => session.Id == oldSession)).Status.ShouldBe(
                busy ? SessionStatus.Running : SessionStatus.Stopped);
        }

        var (_, _, _, _, currentToken) = await AddReviewerAsync(2, "second iteration");
        using var currentReviewer = Reviewer(currentToken);
        using var currentPack = await currentReviewer.GetAsync(PackRoute(2));
        currentPack.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await currentPack.Content.ReadAsStringAsync()).ShouldBe("second iteration");
        using var retiredPack = await oldReviewer.GetAsync(PackRoute(1));
        using var missing = await oldReviewer.GetAsync(PackRoute(1) + "-missing");
        await AssertMaskedAsync(retiredPack, missing, PackRoute(1));

        if (busy)
        {
            adapter.KillGenerationCalls.ShouldBeEmpty();
            await using var deferred = factory.Services.CreateAsyncScope();
            var db = deferred.ServiceProvider.GetRequiredService<AppDbContext>();
            var node = db.ReviewNodeExecutions.Where(row => row.Id == oldNode);
            // A pre-repair row can still be Waiting even though its iteration was superseded.
            await node.ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, ReviewNodeStatus.Waiting)
                .SetProperty(row => row.Outcome, (string?)null));
            using var legacyPack = await oldReviewer.GetAsync(PackRoute(1));
            await AssertMaskedAsync(legacyPack, missing, PackRoute(1));
            await node.ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, ReviewNodeStatus.Skipped)
                .SetProperty(row => row.Outcome, ReviewNodeExecution.SupersededOutcome));

            await SetWorkingAsync(oldSession, working: false);
            await deferred.ServiceProvider.GetRequiredService<IReviewTaskGateway>().ReconcileSupersededAsync(runId, default);
            (await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == oldTask)).Status.ShouldBe(AgentTaskStatus.Canceled);
            (await db.AgentSessions.AsNoTracking().SingleAsync(session => session.Id == oldSession)).Status.ShouldBe(SessionStatus.Stopped);
        }
        adapter.KillGenerationCalls.ShouldBe([oldGeneration]);
        adapter.KillCount.ShouldBe(0);

        string PackRoute(int iteration) => $"/api/review-runs/{runId:D}/packs/{iteration}/{group}";

        HttpClient Reviewer(string token)
        {
            var client = NewClient();
            client.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, token);
            client.DefaultRequestHeaders.Add("X-Correlation-Id", "review-repository-scope");
            return client;
        }

        async Task SetWorkingAsync(Guid sessionId, bool working)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await StoreAwareTranscript.SetWorkingAsync(factory.Services, db.Database.GetConnectionString(), sessionId, working);
        }

        async Task<(Guid Node, Guid Task, Guid Session, DateTime Generation, string Token)> AddReviewerAsync(int iteration, string content)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var (token, hash) = AgentTaskService.NewToken();
            var (nodeId, taskId, sessionId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var now = SessionGeneration.Normalize(DateTime.UtcNow);
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = nodeId, RunId = runId, Iteration = iteration, ItemKey = group, NodeId = "reviewer",
                Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Waiting, StartedAt = now,
            });
            db.ReviewContextPacks.Add(new ReviewContextPack
            {
                Id = Guid.NewGuid(), RunId = runId, Iteration = iteration, GroupKey = group, Content = content,
            });
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "review-fixture", Cwd = Path.GetTempPath(), Status = SessionStatus.Running,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, AgentSessionId = sessionId, Status = AgentTaskStatus.Working,
                Goal = "Review fixture", Title = "Review fixture", TokenHash = hash, WorkingDirectory = Path.GetTempPath(),
                CreatedAt = now, DispatchedAt = now, ReviewerRunId = runId, ReviewerNodeId = nodeId, ReviewerAttempt = 1,
            });
            await db.SaveChangesAsync();
            await StoreAwareTranscript.SetWorkingAsync(factory.Services, db.Database.GetConnectionString(), sessionId, working: false);
            return (nodeId, taskId, sessionId, now, token);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_reused_repository_name_cannot_change_its_legacy_run(bool replacementClosed)
    {
        var number = replacementClosed ? 675 : 676;
        using var client = NewClient();
        await SignInAsync(client, "boss-code", "/reviews");
        var runId = await CreateReviewFixtureAsync(client, number);
        var host = factory.PollingHost;
        var pr = host.Pr(number);
        pr.Labels.Add("antiphon:skip");

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ReviewRuns.Include(row => row.Subject).SingleAsync(row => row.Id == runId);
        var originalIdentity = host.RepositoryIdentity;
        var originalFilter = host.ContainsPullRequest;
        var firstKey = run.Subject.ProviderRepositoryKey;
        firstKey.ShouldNotBeNull();
        run.Subject.ProviderRepositoryKey = null;
        run.Status = ReviewRunStatus.Failed;
        await db.SaveChangesAsync();
        var updatedAt = run.UpdatedAt;

        var replacement = new CodeHostRepositoryIdentity(FixtureIssuer, 91876);
        replacement.Key.ShouldNotBe(firstKey);
        host.RepositoryIdentity = _ => replacement;
        host.ContainsPullRequest = (_, candidate) => candidate == number;
        if (replacementClosed)
            pr.Close();
        else
            host.Comment(number, "678", "tester", "COLLABORATOR", "/antiphon review");

        try
        {
            var pass = await factory.Services.GetRequiredService<ReviewPoller>().PollOnceAsync("name-reuse", default);
            pass.Ok.ShouldBeTrue(pass.Repos.Single().Error);
            var legacy = await db.ReviewRuns.AsNoTracking().Include(row => row.Subject)
                .Include(row => row.Iterations).SingleAsync(row => row.Id == runId);
            legacy.UpdatedAt.ShouldBe(updatedAt);
            legacy.Status.ShouldBe(ReviewRunStatus.Failed);
            legacy.Iterations.Count.ShouldBe(1);
            legacy.Subject.ProviderRepositoryKey.ShouldBeNull();
            using var readable = await client.GetAsync($"/api/review-runs/{runId:D}");
            readable.StatusCode.ShouldBe(HttpStatusCode.OK);
            if (!replacementClosed)
            {
                var newRun = await db.ReviewRuns.Include(row => row.Subject)
                    .SingleAsync(row => row.Id != runId && row.Subject.PrNumber == number);
                newRun.Subject.ProviderRepositoryKey.ShouldBe(replacement.Key);
            }
        }
        finally
        {
            host.RepositoryIdentity = originalIdentity;
            host.ContainsPullRequest = originalFilter;
        }
    }

    [Test]
    public async Task Retirement_sweep_advances_past_twenty_deferred_reviewer_tasks()
    {
        await AssertRetirementSweepAsync(20, expectRelease: true);
    }

    [Test]
    public async Task Retirement_sweep_preserves_a_session_from_a_different_generation()
    {
        await AssertRetirementSweepAsync(1, expectRelease: false);
    }

    private async Task AssertRetirementSweepAsync(int deferredCount, bool expectRelease)
    {
        using var client = NewClient();
        await SignInAsync(client, "boss-code", "/reviews");
        var runId = await CreateReviewFixtureAsync(client, expectRelease ? 679 : 680);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var runtime = factory.Services.GetRequiredService<AgentSessionRuntime>();
        var now = SessionGeneration.Normalize(DateTime.UtcNow);
        var seeded = new List<(Guid Task, Guid Session, bool Mismatch, FakeAgentProtocolAdapter Adapter)>();

        for (var index = 0; index < deferredCount + (expectRelease ? 1 : 0); index++)
        {
            var mismatch = index < deferredCount;
            var (nodeId, taskId, sessionId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var adapter = new FakeAgentProtocolAdapter();
            seeded.Add((taskId, sessionId, mismatch, adapter));
            runtime.Register(sessionId, adapter);
            runtime.SetTestAcceptedStartedAt(sessionId, now);
            db.ReviewNodeExecutions.Add(new ReviewNodeExecution
            {
                Id = nodeId, RunId = runId, Iteration = 1, ItemKey = $"retired-{index}", NodeId = "reviewer",
                Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Skipped,
                Outcome = ReviewNodeExecution.SupersededOutcome, CompletedAt = now,
            });
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId, DefinitionName = "review-fixture", Cwd = Path.GetTempPath(), Status = SessionStatus.Running,
                CreatedAt = now, StartedAt = now, LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = taskId, RootTaskId = taskId, AgentSessionId = sessionId, Status = AgentTaskStatus.Working,
                Goal = "Review fixture", Title = "Review fixture", WorkingDirectory = Path.GetTempPath(),
                CreatedAt = now.AddSeconds(index - deferredCount),
                DispatchedAt = mismatch ? now.AddMinutes(-1) : now,
                ReviewerRunId = runId, ReviewerNodeId = nodeId, ReviewerAttempt = 1,
            });
        }
        await db.SaveChangesAsync();
        foreach (var entry in seeded)
            await StoreAwareTranscript.SetWorkingAsync(factory.Services, db.Database.GetConnectionString(), entry.Session, working: false);

        for (var pass = 0; pass < 2; pass++)
        {
            await using var sweep = factory.Services.CreateAsyncScope();
            await sweep.ServiceProvider.GetRequiredService<IReviewTaskGateway>()
                .ReconcileSupersededAsync(expectRelease ? null : runId, default);
        }

        foreach (var (taskId, sessionId, mismatch, adapter) in seeded)
        {
            (await db.AgentTasks.AsNoTracking().SingleAsync(row => row.Id == taskId)).Status.ShouldBe(
                mismatch ? AgentTaskStatus.Working : AgentTaskStatus.Canceled);
            (await db.AgentSessions.AsNoTracking().SingleAsync(row => row.Id == sessionId)).Status.ShouldBe(
                mismatch ? SessionStatus.Running : SessionStatus.Stopped);
            adapter.KillGenerationCalls.ShouldBe(mismatch ? [] : [now]);
            adapter.KillCount.ShouldBe(0);
        }
    }

    [Test]
    public async Task The_previous_status_converter_can_read_a_reviewer_retired_by_refresh()
    {
        const int number = 681;
        using var client = NewClient();
        await SignInAsync(client, "boss-code", "/reviews");
        var runId = await CreateReviewFixtureAsync(client, number);
        var nodeId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ReviewNodeExecutions.Add(new ReviewNodeExecution
        {
            Id = nodeId, RunId = runId, Iteration = 1, ItemKey = "rollback", NodeId = "reviewer",
            Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Waiting,
        });
        await db.SaveChangesAsync();
        factory.PollingHost.Pr(number).Push(new string('c', 40), [], "");
        using var refreshed = await client.PostAsync($"/api/review-runs/{runId:D}/refresh", null);
        refreshed.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var stored = await db.Database.SqlQuery<string>($"""
            SELECT "Status" AS "Value" FROM "ReviewNodeExecutions" WHERE "Id" = {nodeId}
            """).SingleAsync();
        var previousRead = new EnumToStringConverter<PreviousReviewNodeStatus>().ConvertFromProvider(stored);
        previousRead.ShouldBe(PreviousReviewNodeStatus.Skipped);
        var current = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{runId:D}");
        current.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("id").GetGuid() == nodeId)
            .GetProperty("status").GetString().ShouldBe("Superseded");
    }

    private enum PreviousReviewNodeStatus
    {
        Pending, Running, Succeeded, Failed, Skipped, Waiting, NotReached, FailedContinued,
    }

    private async Task<Guid> CreateReviewFixtureAsync(HttpClient client, int number)
    {
        factory.PollingHost.Open(number, "Review fixture", "tester", new string('a', 40), new string('b', 40), [], "");
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = WritableRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<(Guid AllowedRun, Guid OtherRun, Guid SharedRevision, Guid OtherRevision)> PinOtherRevisionAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // The class shares one database and every SeedDemoAsync adds ten more runs, so a second caller would pick the same
        // lowest-id runs again and collide on their fixture pack: choose only runs no earlier caller has pinned.
        var runs = await db.ReviewRuns
            .Where(run => !db.ReviewContextPacks.Any(pack => pack.RunId == run.Id && pack.GroupKey == "fixture"))
            .OrderBy(run => run.Id).Select(run => new { Run = run, run.Subject.Repo }).ToListAsync();
        // Not every unpinned run is a demo run on a revision both repositories share: once An_out_of_grant_workflow_save_is_refused_and_stores_nothing
        // saves a repository-scoped revision for acme/billing, this class's intake fixtures (POST /api/review-runs) pin that revision, and other
        // hosts on the database add runs on their own revisions. Run ids are random, so take a revision the demo gave at least two runs on
        // each repository (one of each is re-pinned below and the checks after need another of each still on it).
        const string otherRepo = "acme/orders-service";
        var revision = runs.Where(run => run.Repo == WritableRepo).Select(run => run.Run.WorkflowRevisionId).First(id =>
            runs.Count(run => run.Repo == WritableRepo && run.Run.WorkflowRevisionId == id) >= 2
            && runs.Count(run => run.Repo == otherRepo && run.Run.WorkflowRevisionId == id) >= 2);
        var allowed = runs.First(run => run.Repo == WritableRepo && run.Run.WorkflowRevisionId == revision).Run;
        var other = runs.First(run => run.Repo == otherRepo && run.Run.WorkflowRevisionId == revision).Run;
        var original = (await db.ReviewWorkflowRevisions.FindAsync(allowed.WorkflowRevisionId))!;
        ReviewWorkflowRevision Revision(string hash) => new()
        {
            Id = Guid.NewGuid(), Name = original.Name, Hash = hash, GraphJson = original.GraphJson, CreatedAt = original.CreatedAt,
        };
        // Revision hashes are unique, and every caller adds two more: a fresh 64-hex hash per revision.
        static string FreshHash() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var alternate = Revision(FreshHash());
        var allowedOnly = Revision(FreshHash());
        db.ReviewWorkflowRevisions.AddRange(alternate, allowedOnly);
        other.WorkflowRevisionId = alternate.Id;
        allowed.WorkflowRevisionId = allowedOnly.Id;
        runs.Count(run => run.Repo == WritableRepo && run.Run.WorkflowRevisionId == original.Id).ShouldBeGreaterThan(0);
        runs.Count(run => run.Repo != WritableRepo && run.Run.WorkflowRevisionId == original.Id).ShouldBeGreaterThan(0);
        var allowedSubject = await db.ReviewSubjects.SingleAsync(subject => subject.Id == allowed.SubjectId);
        allowedSubject.Repo = WritableRepo.ToUpperInvariant();
        foreach (var run in new[] { allowed, other })
        {
            db.ReviewContextPacks.Add(new ReviewContextPack
            {
                Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = "fixture", Content = "Fixture pack",
            });
        }
        await db.SaveChangesAsync();
        return (allowed.Id, other.Id, original.Id, alternate.Id);
    }

    [Test]
    public async Task Someone_with_no_access_to_a_reviewed_repo_gets_no_session()
    {
        using var client = NewClient();
        var state = await StartAsync(client, "/");

        var callback = await client.GetAsync($"/api/review-auth/callback?code=stranger-code&state={Uri.EscapeDataString(state)}");

        callback.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await callback.Content.ReadAsStringAsync()).ShouldContain("This account does not have access to Antiphon.");
        callback.Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Zero_grant_refusal_is_identical_after_a_repository_is_added()
    {
        using var before = await RefuseAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ReviewSubjects.Add(new ReviewSubject
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/catalog-fixture",
                PrNumber = 1, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        using var after = await RefuseAsync();

        before.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        after.StatusCode.ShouldBe(before.StatusCode);
        ResponseHeaders(after).ShouldBe(ResponseHeaders(before));
        (await after.Content.ReadAsByteArrayAsync()).ShouldBe(await before.Content.ReadAsByteArrayAsync());

        async Task<HttpResponseMessage> RefuseAsync()
        {
            using var client = NewClient();
            client.DefaultRequestHeaders.Add("X-Correlation-Id", "review-signin-refused");
            var state = await StartAsync(client, "/");
            return await client.GetAsync($"/api/review-auth/callback?code=stranger-code&state={Uri.EscapeDataString(state)}");
        }
    }

    [Test]
    public async Task A_callback_whose_state_does_not_match_is_refused()
    {
        using var client = NewClient();
        await StartAsync(client, "/");

        var callback = await client.GetAsync("/api/review-auth/callback?code=forged-code&state=forged");

        callback.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.GitHub.Exchanged.ShouldNotContain("forged-code");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Signing_out_ends_the_session()
    {
        using var client = NewClient();
        await SignInAsync(client, "boss-code", "/");
        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.PostAsync("/api/review-auth/logout", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await client.GetAsync("/api/review-me")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        // The cookies were protected with sign-in's own key ring (Review:Auth:KeyRingPath), not the server's.
        Directory.EnumerateFiles(factory.SignInKeys, "key-*.xml").ShouldNotBeEmpty();
    }

    [Test]
    [Arguments("/reviews/1?x=2", "/reviews/1?x=2")]
    // GitHub #199: a transcript deep link comes back whole after sign-in, attempt and content included.
    [Arguments("/reviews/1/executions/2/transcript?attempt=3&content=true", "/reviews/1/executions/2/transcript?attempt=3&content=true")]
    [Arguments("//evil.example/x", "/")]
    [Arguments("/\\evil.example", "/")]
    [Arguments("https://evil.example/", "/")]
    [Arguments(null, "/")]
    public void A_return_url_stays_on_this_site(string? returnUrl, string expected) =>
        ReviewAuthEndpoints.LocalReturnUrl(returnUrl).ShouldBe(expected);

    private HttpClient NewClient() => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private async Task<HttpResponseMessage> SeedDemoAsync(HttpClient client)
    {
        var response = await client.PostAsync("/api/review-runs/demo", null);
        if (response.IsSuccessStatusCode)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var subjects = await db.ReviewSubjects.Where(subject => subject.Host == ReviewHost.GitHub).ToListAsync();
            foreach (var subject in subjects)
                subject.ProviderRepositoryKey = FixtureRepository(subject.Repo).Key;
            await db.SaveChangesAsync();
        }
        return response;
    }

    private static readonly Uri FixtureIssuer = new("https://api.github.com/");

    private static CodeHostRepositoryIdentity FixtureRepository(string repo)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(repo.ToLowerInvariant()));
        var id = BinaryPrimitives.ReadInt64BigEndian(digest) & long.MaxValue;
        return new CodeHostRepositoryIdentity(FixtureIssuer, Math.Max(1, id));
    }

    /// <summary>Starts sign-in and returns the state GitHub would hand back.</summary>
    private static async Task<string> StartAsync(HttpClient client, string returnUrl)
    {
        var login = await client.GetAsync($"/api/review-auth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var location = login.Headers.Location!.ToString();
        location.ShouldStartWith(FakeGitHubSignIn.AuthorizePrefix);
        return location[FakeGitHubSignIn.AuthorizePrefix.Length..];
    }

    /// <summary>The whole round trip; returns where the callback sends the browser.</summary>
    private static async Task<string> SignInAsync(HttpClient client, string code, string returnUrl)
    {
        var state = await StartAsync(client, returnUrl);
        var callback = await client.GetAsync($"/api/review-auth/callback?code={code}&state={Uri.EscapeDataString(state)}");
        callback.StatusCode.ShouldBe(HttpStatusCode.Redirect, await callback.Content.ReadAsStringAsync());
        return callback.Headers.Location!.ToString();
    }

    [Test]
    public async Task Eval_routes_refuse_a_repository_scoped_person_with_403()
    {
        // CARD-2214 (GitHub #94): evals replay any repository, so they need instance-wide review access.
        using var restricted = NewClient();
        await SignInAsync(restricted, "dev-code", "/reviews");

        foreach (var (method, route) in new[]
        {
            (HttpMethod.Get, "/api/review-evals/suites"),
            (HttpMethod.Post, "/api/review-evals/runs"),
            (HttpMethod.Post, "/api/review-evals/suites/core/import"),
            (HttpMethod.Get, "/api/review-evals/runs/000000000000"),
        })
        {
            using var request = new HttpRequestMessage(method, route);
            if (method == HttpMethod.Post)
                request.Content = JsonContent.Create(new { suite = "core", runId = Guid.NewGuid(), @case = "lease" });
            using var refused = await restricted.SendAsync(request);
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, route);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("review_instance_scope_required", Case.Sensitive, route);
        }
    }

    [Test]
    public async Task Artifact_store_routes_refuse_a_repository_scoped_person_with_403()
    {
        // GitHub #134: the artifact store's status and pruning cover every repository's runs.
        using var restricted = NewClient();
        await SignInAsync(restricted, "dev-code", "/reviews");

        foreach (var (method, route) in new[]
        {
            (HttpMethod.Get, "/api/review-artifacts/status"),
            (HttpMethod.Post, "/api/review-artifacts/prune"),
            (HttpMethod.Post, "/api/review-artifacts/prune?dryRun=false"),
        })
        {
            using var request = new HttpRequestMessage(method, route);
            using var refused = await restricted.SendAsync(request);
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden, route);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("review_instance_scope_required", Case.Sensitive, route);
        }
    }

    public sealed class FakeGitHubSignIn : IGitHubSignIn
    {
        public const string AuthorizePrefix = "https://github.test/authorize?state=";

        private static readonly Dictionary<string, GitHubSignInUser> Users = new()
        {
            ["dev-code"] = new GitHubSignInUser(1, "dev", "Dev Eloper", FixtureIssuer),
            ["boss-code"] = new GitHubSignInUser(2, "boss", null, FixtureIssuer),
            ["stranger-code"] = new GitHubSignInUser(3, "stranger", null, FixtureIssuer),
            ["orders-code"] = new GitHubSignInUser(4, "orders", null, FixtureIssuer),
        };

        public List<string> Exchanged { get; } = [];

        public Uri AuthorizeUrl(string state, string redirectUri)
        {
            redirectUri.ShouldEndWith(ReviewAuthEndpoints.CallbackPath);
            return new Uri(AuthorizePrefix + state);
        }

        public Task<string> ExchangeCodeAsync(string code, string redirectUri, CancellationToken ct)
        {
            lock (Exchanged)
                Exchanged.Add(code);
            return Users.ContainsKey(code) ? Task.FromResult("token-" + code) : throw new GitHubSignInException("bad_verification_code");
        }

        public Task<GitHubSignInUser> GetUserAsync(string accessToken, CancellationToken ct) =>
            Task.FromResult(Users[accessToken["token-".Length..]]);
    }

    /// <summary>dev can write to acme/billing and only read the rest; nobody else has access; boss is an allowed login.</summary>
    public sealed class FakeRepoAccess : IReviewRepoAccess
    {
        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct)
        {
            var permission = user.Login switch
            {
                "dev" when repo is WritableRepo or "acme/dev-polling" => "write",
                "orders" when repo == "acme/orders-polling" => "write",
                "dev" => "read",
                _ => "none",
            };
            return Task.FromResult<ReviewRepositoryPermission?>(new ReviewRepositoryPermission(FixtureRepository(repo), permission));
        }
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        public FakeGitHubSignIn GitHub { get; } = new();
        public MockEventBus Events { get; } = new();
        public ScriptedCodeHost PollingHost { get; } = new() { RepositoryIdentity = target => FixtureRepository(target.Repo) };

        /// <summary>Sign-in's own key ring, as docker-compose.review.yml sets it.</summary>
        public string SignInKeys { get; } = Path.Combine(Path.GetTempPath(), "antiphon-signin-keys-" + Guid.NewGuid().ToString("N"));

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try
            {
                Directory.Delete(SignInKeys, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
            services.PostConfigure<ReviewTriggerSettings>(settings => settings.Kafka.Enabled = false);
            services.PostConfigure<ReviewKafkaEventSettings>(settings => settings.Enabled = false);
            services.RemoveAll<IGitHubSignIn>();
            services.AddSingleton<IGitHubSignIn>(GitHub);
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess, FakeRepoAccess>();
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(PollingHost);
            services.RemoveAll<IEventBus>();
            services.AddSingleton<IEventBus>(Events);
            services.PostConfigure<ReviewExecutorSettings>(s => s.Enabled = false);
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.DemoSeedEnabled = true;
                s.AllowViewerHeader = true; // ignored while sign-in is on
                s.DefaultViewerLogin = "ops";
                s.PublicBaseUrl = null;
                s.Auth.Mode = ReviewAuthModes.GitHub;
                s.Auth.ClientId = "Iv23test";
                s.Auth.ClientSecret = "test-secret";
                s.Auth.AllowedLogins = ["boss"];
                s.Auth.KeyRingPath = SignInKeys;
            });
            services.PostConfigure<ReviewPollingSettings>(s =>
            {
                s.Enabled = false;
                s.Repos = [new ReviewPollingRepo { Repo = WritableRepo }];
            });
        }
    }
}
