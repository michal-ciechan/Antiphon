using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Application.Interfaces;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("MessageQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PipelineHandoffPilotTests
{
    [Test]
    public async Task C1281_DelayAccounting()
    {
        await using var host = await PilotHost.CreateAsync();
        var request = host.Request("consumed", "Read the completion");
        using var response = await host.Client.PostAsJsonAsync(host.Url, request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, "explicit-consumption-is-durable: " + await response.Content.ReadAsStringAsync());
        var initial = (await response.Content.ReadFromJsonAsync<PipelineHandoffActionDto>())!;
        initial.Action.ConsumedAt.ShouldNotBeNull("explicit-consumption-is-durable");
        initial.Action.ConsumedAt.ShouldNotBe(initial.Action.SettledAt, "separate-consumption-clock");
        initial.Action.ReceivedAt.ShouldBeNull();
        initial.Action.EligibleAt.ShouldBeNull();
        initial.Action.ChildCreatedAt.ShouldBeNull();
        initial.Action.ChildDispatchedAt.ShouldBeNull("unknown-dispatch-null");
        long sequence = 1;
        foreach (var reason in new[] { "dependency", "decision", "capacity", "overlap", "priority", "evidence", "quota", "placement" })
        {
            request = host.Request(reason, "Waiting: " + reason, sequence);
            using var saved = await host.Client.PostAsJsonAsync(host.Url, request);
            saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            await host.RestartHttpAsync();
            var read = (await host.Client.GetFromJsonAsync<List<PipelineHandoffActionDto>>(host.Url))!.ShouldHaveSingleItem();
            read.Action.Id.ShouldBe(initial.Action.Id);
            read.Action.ConsumedAt.ShouldBe(initial.Action.ConsumedAt);
            read.Observations.Last().ReasonCode.ShouldBe(reason, "restart-retains-reason-and-next-observation");
            read.Observations.Last().NextObservationAt.ShouldNotBeNull("restart-retains-reason-and-next-observation");
            read.Observations.Count.ShouldBe((int)++sequence);
            using var repeat = await host.Client.PostAsJsonAsync(host.Url, request);
            repeat.StatusCode.ShouldBe(HttpStatusCode.OK, "lost-response-replay");
        }
        var race = await Task.WhenAll(new[] { "one", "two" }.Select(detail =>
            host.Client.PostAsJsonAsync(host.Url, host.Request("capacity", detail, sequence))));
        try
        {
            race.Count(r => r.StatusCode == HttpStatusCode.OK).ShouldBe(1, "observation-fence-one-winner");
            race.Count(r => r.StatusCode == HttpStatusCode.Conflict).ShouldBe(1, "observation-fence-one-winner");
        }
        finally { foreach (var item in race) item.Dispose(); }
        sequence++;
        using var eligible = await host.Client.PostAsJsonAsync(host.Url, host.Request("eligible", "All prerequisites observed", sequence));
        eligible.StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        (await host.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeFalse("15m-is-not-over-15m");
        host.Clock.Advance(TimeSpan.FromMilliseconds(1));
        (await host.ReadAsync()).UnexplainedWaitRequiresInvestigation.ShouldBeTrue("unexplained-over-15m");
        (await host.ReadAsync()).Action.ChildDispatchedAt.ShouldBeNull("unknown-dispatch-null");
        // These are projection fixtures, not a claim that B-2 child admission is implemented.
        await using var db = host.World.CreateContext();
        var action = await db.PipelineHandoffActions.SingleAsync();
        var child = new AgentTask { Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Title = "clock fixture",
            Goal = "clock fixture", CardId = action.CardId, ProjectId = action.ProjectId, Role = action.NextStage,
            WorkingDirectory = host.World.RepositoryPath, CreatedAt = action.EligibleAt!.Value };
        db.Add(child); action.ChildTaskId = child.Id;
        foreach (var (elapsed, expected) in new[] { (TimeSpan.FromSeconds(299), true), (TimeSpan.FromMinutes(5), true), (TimeSpan.FromMilliseconds(300001), false) })
        {
            child.CreatedAt = action.EligibleAt.Value + elapsed;
            await db.SaveChangesAsync();
            (await host.ReadAsync()).RequestedWithinFiveMinutes.ShouldBe(expected, "exact-five-minute-boundary");
        }
        child.DispatchedAt = child.CreatedAt.AddMinutes(2);
        await db.SaveChangesAsync();
        (await host.ReadAsync()).Action.ChildDispatchedAt.ShouldBe(child.DispatchedAt, "actual-child-dispatch-clock");
    }

    [Test]
    public async Task C1281_WriterAuthorization()
    {
        await using var host = await PilotHost.CreateAsync();
        using (var saved = await host.Client.PostAsJsonAsync(host.Url, host.Request("consumed", "operator")))
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var variant in new[] { "anonymous", "invalid", "revoked", "worker", "project", "repository", "board", "card", "allowed" })
        {
            using var client = host.App.GetTestClient();
            if (variant != "anonymous")
                client.DefaultRequestHeaders.Add("X-Antiphon-Task-Token", await host.CredentialAsync(variant));
            using var get = await client.GetAsync(host.Url);
            using var post = await client.PostAsJsonAsync(host.Url, host.Request("consumed", variant, 1));
            var expected = variant == "allowed" ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
            get.StatusCode.ShouldBe(expected, "get-foreign-history-refused " + variant);
            post.StatusCode.ShouldBe(expected, "post-anonymous-refused " + variant + " " + await post.Content.ReadAsStringAsync());
            if (variant != "allowed")
            {
                (await get.Content.ReadAsStringAsync()).Contains("operator", StringComparison.Ordinal)
                    .ShouldBeFalse("denied-get-no-history");
                (await host.ReadAsync()).Observations.Count.ShouldBe(1, "denied-post-no-write");
            }
        }
        (await host.ReadAsync()).Observations.Last().Actor.StartsWith("task:", StringComparison.Ordinal)
            .ShouldBeTrue("authenticated-actor-retained");
        var body = JsonSerializer.SerializeToNode(host.Request("consumed", "forged", 2))!;
        body["actor"] = "operator";
        using var forged = await host.Client.PostAsJsonAsync(host.Url, body);
        forged.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "actor-cannot-be-supplied");
        foreach (var invalid in new[]
        {
            host.Request("consumed", "stale", 0),
            host.Request("consumed", "attempt", 2) with { Attempt = host.World.Owner.Attempt + 1 },
            host.Request("consumed", "event", 2) with { SettlementEventId = Guid.NewGuid() },
            host.Request("consumed", "workflow", 2) with { WorkflowRunId = Guid.NewGuid() },
            host.Request("consumed", "revision", 2) with { PipelineDefinitionRevisionId = Guid.NewGuid() },
            host.Request("consumed", "stage", 2) with { NextStage = AgentTaskRole.Review },
        })
        {
            using var refused = await host.Client.PostAsJsonAsync(host.Url, invalid);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict, "stale-identity-refused");
        }
        (await host.ReadAsync()).Observations.Count.ShouldBe(2);
    }

    [Test]
    public async Task C1281_WriterReceipt()
    {
        foreach (var busy in new[] { false, true })
        {
            await using var rig = await C544DeliveryRig.CreateAsync(busy);
            var (taskId, _) = await rig.SettleReviewAsync(next: "code");
            await rig.DeliverAsync("B-2 receipt");
            await rig.ScanAsync();
            var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull();
            var queue = await rig.RowAsync(taskId);
            var wire = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson).ShouldNotBeNull();
            await using (var fresh = rig.World.CreateContext())
                (await fresh.PipelineHandoffActions.CountAsync()).ShouldBe(0, "delivered-not-consumed");
            var receipt = new PipelineHandoffReceiptReference(note.Id, queue.Id, rig.World.CallerSessionId,
                queue.LastDeliveryGeneration!.Value, note.ConfirmingPromptSequence!.Value, wire.WireSha256);
            var predecessor = await rig.World.TaskAsync(taskId);
            var request = new PipelineHandoffActionRequest(predecessor.Attempt, note.SourceEventId, AgentTaskRole.Code,
                0, "consumed", "Explicit receipt consumption", Receipt: receipt);
            foreach (var wrong in new[] { receipt with { NotificationId = Guid.NewGuid() },
                receipt with { QueueId = Guid.NewGuid() }, receipt with { RecipientSessionId = Guid.NewGuid() },
                receipt with { RecipientGeneration = receipt.RecipientGeneration.AddSeconds(-1) },
                receipt with { ReceiptSequence = queue.LastDeliveryBaselineSequence ?? 0 },
                receipt with { WireDigest = new string('0', 64) } })
            {
                await using var db = rig.World.CreateContext();
                var service = new PipelineHandoffActionService(new PipelineHandoffActionStore(db), new EfUnitOfWork(db), new EfRowLocks(db), rig.World.Clock);
                var error = await Should.ThrowAsync<ConflictException>(() => service.RecordAsync(taskId,
                    request with { Receipt = wrong }, "operator", CancellationToken.None), "foreign-receipt-refused");
                error.Code.ShouldBe("handoff_foreign_receipt");
            }
            await using (var db = rig.World.CreateContext())
            {
                var service = new PipelineHandoffActionService(new PipelineHandoffActionStore(db), new EfUnitOfWork(db), new EfRowLocks(db), rig.World.Clock);
                var result = await service.RecordAsync(taskId, request, "operator", CancellationToken.None);
                result.Action.ReceivedAt.ShouldBe(note.ConfirmedAt);
                result.Action.ConsumedAt.ShouldNotBeNull();
                result.Action.ChildDispatchedAt.ShouldBeNull("unknown-dispatch-null");
            }
            await rig.RestartAsync();
            await using var restarted = rig.World.CreateContext();
            var records = await new PipelineHandoffActionService(new PipelineHandoffActionStore(restarted), new EfUnitOfWork(restarted), new EfRowLocks(restarted), rig.World.Clock).GetAsync(taskId, CancellationToken.None);
            records.ShouldHaveSingleItem().Action.ReceiptSequence.ShouldBe(note.ConfirmingPromptSequence);
        }
    }

    [Test]
    [Arguments("obligation-insert")]
    [Arguments("settled-committed")]
    [Arguments("note-insert")]
    [Arguments("note-committed")]
    [Arguments("wakeup-dropped")]
    [Arguments("render-committed")]
    [Arguments("spill-written")]
    [Arguments("attempt-committed")]
    [Arguments("prompt-accepted")]
    public Task C1281_CompletionRecovery(string cut) =>
        new CompletionWarningDeliveryTests().C788_ProgressWarningRecovery(cut);

    [Test]
    public Task C1281_UnexplainedWaitSurvivesLaterConsumedRecord() =>
        PipelineHandoffObservationTests.UnexplainedWaitSurvivesLaterConsumedRecordCase();

    [Test]
    public Task C1281_OverdueNextObservationIsFlagged() =>
        PipelineHandoffObservationTests.OverdueNextObservationIsFlaggedCase();

    [Test]
    public Task C1281_ReeligibilityUsesLatestEligibility() =>
        PipelineHandoffObservationTests.ReeligibilityUsesLatestEligibilityCase();

    [Test]
    public async Task C1281_SessionTokenAuthorization()
    {
        await using var host = await PilotHost.CreateAsync();
        using (var saved = await host.Client.PostAsJsonAsync(host.Url, host.Request("consumed", "operator")))
            saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await using (var db = host.World.CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == host.World.CallerSessionId);
            session.DelegationTokenHash = AgentTaskService.HashToken(token);
            session.Cwd = host.World.RepositoryPath;
            session.CardId = host.World.Card.Id;
            await db.SaveChangesAsync();
        }
        using var client = host.App.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Antiphon-Task-Token", token);
        using (var get = await client.GetAsync(host.Url))
            get.StatusCode.ShouldBe(HttpStatusCode.OK, "session-token-get " + await get.Content.ReadAsStringAsync());
        using (var post = await client.PostAsJsonAsync(host.Url, host.Request("dependency", "session hold", 1)))
            post.StatusCode.ShouldBe(HttpStatusCode.OK, "session-token-post " + await post.Content.ReadAsStringAsync());
        (await host.ReadAsync()).Observations.Last().Actor.ShouldBe($"session:{host.World.CallerSessionId:D}", "session-actor-retained");

        var foreignToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        await using (var db = host.World.CreateContext())
        {
            var otherCard = new Card
            {
                Id = Guid.NewGuid(), BoardId = host.World.Board.Id, BoardColumnId = host.World.Card.BoardColumnId,
                Identifier = "CARD-1294", Title = "foreign session card",
            };
            var other = C544World.Session(Guid.NewGuid(), "c1293-foreign-session", host.Clock.GetUtcNow().UtcDateTime);
            other.Cwd = host.World.RepositoryPath;
            other.CardId = otherCard.Id;
            other.DelegationTokenHash = AgentTaskService.HashToken(foreignToken);
            db.AddRange(otherCard, other);
            await db.SaveChangesAsync();
        }
        using var foreign = host.App.GetTestClient();
        foreign.DefaultRequestHeaders.Add("X-Antiphon-Task-Token", foreignToken);
        using (var denied = await foreign.GetAsync(host.Url))
            await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "handoff_card_denied");
        (await host.ReadAsync()).Observations.Count.ShouldBe(2, "denied-session-no-write");

        var missing = $"/api/agent-tasks/{Guid.NewGuid():D}/handoff-actions";
        using (var probe = await client.GetAsync(missing))
            await AssertProblemAsync(probe, HttpStatusCode.Forbidden, "handoff_predecessor_denied");
        using (var postMissing = await client.PostAsJsonAsync(missing, host.Request("consumed", "absent")))
            await AssertProblemAsync(postMissing, HttpStatusCode.Forbidden, "handoff_predecessor_denied");
        using var operatorMissing = await host.Client.GetAsync(missing);
        operatorMissing.StatusCode.ShouldBe(HttpStatusCode.NotFound, "operator-missing-predecessor-stays-404");
    }

    [Test]
    public async Task C1281_HttpReceiptRefusal()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(false);
        var (taskId, _) = await rig.SettleReviewAsync(next: "code");
        await rig.DeliverAsync("B-2 http receipt");
        await rig.ScanAsync();
        var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull();
        var queue = await rig.RowAsync(taskId);
        var wire = TaskCompletionNotification.TryReadDelivery(note.CompletionDeliveryJson).ShouldNotBeNull();
        var receipt = new PipelineHandoffReceiptReference(note.Id, queue.Id, rig.World.CallerSessionId,
            queue.LastDeliveryGeneration!.Value, note.ConfirmingPromptSequence!.Value, wire.WireSha256);
        var predecessor = await rig.World.TaskAsync(taskId);
        var request = new PipelineHandoffActionRequest(predecessor.Attempt, note.SourceEventId, AgentTaskRole.Code,
            0, "consumed", "Explicit receipt consumption", Receipt: receipt);
        await using var http = await ComponentHttp.StartAsync(rig.World.ServiceGraph);
        var url = $"/api/agent-tasks/{taskId:D}/handoff-actions";
        foreach (var wrong in new[]
        {
            receipt with { NotificationId = Guid.NewGuid() }, receipt with { QueueId = Guid.NewGuid() },
            receipt with { RecipientSessionId = Guid.NewGuid() },
            receipt with { RecipientGeneration = receipt.RecipientGeneration.AddSeconds(-1) },
            receipt with { ReceiptSequence = queue.LastDeliveryBaselineSequence ?? 0 },
            receipt with { WireDigest = new string('0', 64) },
        })
        {
            using var refused = await http.Client.PostAsJsonAsync(url, request with { Receipt = wrong });
            await AssertProblemAsync(refused, HttpStatusCode.Conflict, "handoff_foreign_receipt");
        }
        using var saved = await http.Client.PostAsJsonAsync(url, request);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, "http-receipt-accepted " + await saved.Content.ReadAsStringAsync());
        var body = (await saved.Content.ReadFromJsonAsync<PipelineHandoffActionDto>())!;
        body.Action.ReceivedAt.ShouldBe(note.ConfirmedAt);
        body.Action.ConsumedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task C1281_MismatchedChildDoesNotFailGet()
    {
        await using var host = await PilotHost.CreateAsync();
        using var saved = await host.Client.PostAsJsonAsync(host.Url, host.Request("eligible", "healthy action"));
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var good = (await saved.Content.ReadFromJsonAsync<PipelineHandoffActionDto>())!.Action;
        await using var db = host.World.CreateContext();
        var foreign = new AgentTask
        {
            Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Title = "foreign child", Goal = "foreign child",
            CardId = good.CardId, ProjectId = good.ProjectId, Role = AgentTaskRole.Review,
            WorkingDirectory = host.World.RepositoryPath, CreatedAt = host.Clock.GetUtcNow().UtcDateTime.AddMinutes(1),
        };
        var bad = new PipelineHandoffAction
        {
            Id = Guid.NewGuid(), PredecessorTaskId = host.World.Owner.Id, Attempt = host.World.Owner.Attempt + 1,
            SettlementEventId = Guid.NewGuid(), NextStage = AgentTaskRole.Code, CardId = good.CardId,
            ProjectId = good.ProjectId, Actor = "operator", ReasonCode = "consumed",
            CreatedAt = host.Clock.GetUtcNow().UtcDateTime.AddSeconds(1), SettledAt = good.SettledAt,
            ChildTaskId = foreign.Id,
        };
        db.AddRange(foreign, bad);
        await db.SaveChangesAsync();
        using var get = await host.Client.GetAsync(host.Url);
        var body = await get.Content.ReadAsStringAsync();
        get.StatusCode.ShouldBe(HttpStatusCode.OK, "one-mismatched-child-keeps-the-list " + body);
        var list = JsonSerializer.Deserialize<List<PipelineHandoffActionDto>>(body, JsonOptions)!;
        list.Count.ShouldBe(2);
        list.Single(item => item.Action.Id == good.Id).Action.Id.ShouldBe(good.Id);
        var mismatched = list.Single(item => item.Action.Id == bad.Id);
        mismatched.Action.ChildTaskId.ShouldBe(foreign.Id);
        mismatched.Action.ChildCreatedAt.ShouldBeNull("mismatched-child-clocks-are-not-projected");
        mismatched.RequestedWithinFiveMinutes.ShouldBeNull();
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Test]
    public async Task C1840_TaskAdmissionRejectsAChildWithTheWrongRole()
    {
        await using var host = await PilotHost.CreateAsync();
        using var saved = await host.Client.PostAsJsonAsync(host.Url, host.Request("eligible", "bind child"));
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var action = (await saved.Content.ReadFromJsonAsync<PipelineHandoffActionDto>())!.Action;
        action.NextStage.ShouldBe(AgentTaskRole.Code);
        var task = new CreateAgentTaskRequest("child", Title: "wrong role", Role: AgentTaskRole.Review,
            Workspace: WorkspaceMode.Worktree, WorkingDirectory: host.World.RepositoryPath, Card: host.World.Card.Id.ToString());

        using var refused = await host.Client.PostAsJsonAsync($"{host.Url}/{action.Id:D}/child",
            new PipelineHandoffChildRequest(task, AcceptSpend: true));
        await AssertProblemAsync(refused, HttpStatusCode.Conflict, "handoff_scope_changed");
        (await host.ReadAsync()).Action.ChildTaskId.ShouldBeNull();
    }

    [Test]
    public async Task C1840_ChildPostRejectsMismatchedBinding()
    {
        await using var host = await PilotHost.CreateAsync();
        using var saved = await host.Client.PostAsJsonAsync(host.Url, host.Request("eligible", "bind child"));
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var id = (await saved.Content.ReadFromJsonAsync<PipelineHandoffActionDto>())!.Action.Id;
        var task = new CreateAgentTaskRequest("child", Title: "handoff child", Role: AgentTaskRole.Code,
            Workspace: WorkspaceMode.Worktree, WorkingDirectory: host.World.RepositoryPath, Card: host.World.Card.Id.ToString());
        await using var db = host.World.CreateContext();
        var action = await db.PipelineHandoffActions.SingleAsync(a => a.Id == id);
        var foreign = new AgentTask
        {
            Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Title = "foreign child", Goal = "foreign child",
            CardId = action.CardId, ProjectId = action.ProjectId, Role = AgentTaskRole.Review,
            WorkingDirectory = host.World.RepositoryPath, CreatedAt = host.Clock.GetUtcNow().UtcDateTime,
        };
        db.Add(foreign);
        action.ChildTaskId = foreign.Id;
        action.RequestDigest = AgentTaskService.HandoffRequestDigest(task);
        await db.SaveChangesAsync();

        using var refused = await host.Client.PostAsJsonAsync($"{host.Url}/{id:D}/child",
            new PipelineHandoffChildRequest(task, AcceptSpend: true));
        await AssertProblemAsync(refused, HttpStatusCode.Conflict, "handoff_child_mismatch");
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, code + ": " + body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().ShouldBe(code);
    }

    /// <summary>Component endpoint over an existing world graph. Does not own that world.</summary>
    private sealed class ComponentHttp : IAsyncDisposable
    {
        public HttpClient Client { get; private set; } = null!;
        private WebApplication App { get; set; } = null!;
        private readonly string _tokenPath = Path.Combine(Path.GetTempPath(), "c1293-operator-" + Guid.NewGuid().ToString("N"));

        public static async Task<ComponentHttp> StartAsync(IReadOnlyList<ServiceDescriptor> graph)
        {
            var host = new ComponentHttp();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            foreach (var descriptor in graph) builder.Services.Add(descriptor);
            builder.Services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings { OperatorTokenPath = host._tokenPath }));
            builder.Services.TryAddScoped<IPipelineHandoffActionStore, PipelineHandoffActionStore>();
            builder.Services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            builder.Services.TryAddScoped<IRowLocks, EfRowLocks>();
            builder.Services.AddScoped<PipelineHandoffActionService>();
            host.App = builder.Build();
            host.App.UseMiddleware<ExceptionMiddleware>();
            host.App.MapPipelineHandoffActionEndpoints();
            await host.App.StartAsync();
            host.Client = host.App.GetTestClient();
            host.Client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(host._tokenPath));
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            if (File.Exists(_tokenPath)) File.Delete(_tokenPath);
        }
    }

    // Component composition only. S6 owns real Program registration. All routes below are
    // the production extension; no test-only endpoint or production runner is installed.
    internal sealed class PilotHost : IAsyncDisposable
    {
        public C544World World { get; private set; } = null!;
        public WebApplication App { get; private set; } = null!;
        public HttpClient Client { get; private set; } = null!;
        public Guid EventId { get; private set; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero));
        private List<ServiceDescriptor> Graph { get; set; } = [];
        public string Url => $"/api/agent-tasks/{World.Owner.Id:D}/handoff-actions";
        private string TokenPath { get; } = Path.Combine(Path.GetTempPath(), "c1281-operator-" + Guid.NewGuid().ToString("N"));

        public static async Task<PilotHost> CreateAsync(Action<IServiceCollection>? configure = null,
            Action<DelegationSettings>? delegation = null)
        {
            var host = new PilotHost();
            List<ServiceDescriptor> graph = [];
            host.World = await C544World.CreateAsync(configure: services =>
            { configure?.Invoke(services); graph = services.ToList(); }, delegation: delegation);
            await using (var db = host.World.CreateContext())
            {
                var owner = await db.AgentTasks.SingleAsync(t => t.Id == host.World.Owner.Id);
                owner.NextStage = PipelineHandoffKind.Code;
                owner.ParentSessionId = host.World.CallerSessionId;
                var ev = new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = owner.Id,
                    Type = AgentTaskEventType.Completed, At = owner.CompletedAt!.Value };
                host.EventId = ev.Id;
                db.Add(ev);
                await db.SaveChangesAsync();
            }
            host.Graph = graph;
            await host.StartHttpAsync();
            return host;
        }

        private async Task StartHttpAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            foreach (var descriptor in Graph) builder.Services.Add(descriptor);
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.AddSingleton(Options.Create(new PhoneHomeRunnerSettings { OperatorTokenPath = TokenPath }));
            builder.Services.TryAddScoped<IPipelineHandoffActionStore, PipelineHandoffActionStore>();
            builder.Services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            builder.Services.TryAddScoped<IRowLocks, EfRowLocks>();
            builder.Services.AddScoped<PipelineHandoffActionService>();
            App = builder.Build();
            App.UseMiddleware<ExceptionMiddleware>();
            App.MapPipelineHandoffActionEndpoints();
            await App.StartAsync();
            Client = App.GetTestClient();
            Client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(TokenPath));
        }

        public async Task RestartHttpAsync()
        {
            Client.Dispose(); await App.DisposeAsync(); await StartHttpAsync();
        }

        public PipelineHandoffActionRequest Request(string reason, string detail, long sequence = 0) =>
            new(World.Owner.Attempt, EventId, AgentTaskRole.Code, sequence, reason, detail,
                reason is "consumed" or "eligible" ? null : Clock.GetUtcNow().UtcDateTime.AddMinutes(5));

        public async Task<PipelineHandoffActionDto> ReadAsync() =>
            (await Client.GetFromJsonAsync<List<PipelineHandoffActionDto>>(Url))!.ShouldHaveSingleItem();

        public async Task<string> CredentialAsync(string variant)
        {
            if (variant == "invalid") return "deliberately-invalid";
            var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            await using var db = World.CreateContext();
            if (variant is "revoked" or "repository" or "board")
            {
                var board = World.Board.Id;
                if (variant == "board")
                {
                    var other = new Board { Id = Guid.NewGuid(), ProjectId = World.Project.Id, Name = "foreign board" };
                    db.Add(other); board = other.Id;
                }
                db.Add(new DelegationCapability { Id = Guid.NewGuid(), Name = "B2 test " + variant, ProjectId = World.Project.Id,
                    BoardId = board, TokenHash = AgentTaskService.HashToken(token),
                    RootsJson = JsonSerializer.Serialize(new[] { World.RepositoryPath + (variant == "repository" ? "-sibling" : "") }),
                    RevokedAt = variant == "revoked" ? DateTime.UtcNow : null });
            }
            else
            {
                var project = World.Project.Id;
                if (variant == "project")
                {
                    var other = new Project { Id = Guid.NewGuid(), Name = "foreign project" };
                    db.Add(other); project = other.Id;
                }
                Guid? card = null;
                if (variant == "card")
                {
                    var other = new Card { Id = Guid.NewGuid(), BoardId = World.Board.Id, BoardColumnId = World.Card.BoardColumnId,
                        Identifier = "CARD-9999", Title = "foreign card" };
                    db.Add(other); card = other.Id;
                }
                var id = Guid.NewGuid();
                db.Add(new AgentTask { Id = id, RootTaskId = id, Title = "credential", Goal = "credential",
                    ProjectId = project, CardId = card, RepoPath = World.RepositoryPath, WorkingDirectory = World.RepositoryPath,
                    Kind = variant == "worker" ? AgentTaskKind.Worker : AgentTaskKind.Orchestrator,
                    AgentSessionId = variant == "allowed" ? World.CallerSessionId : null,
                    TokenHash = AgentTaskService.HashToken(token) });
            }
            await db.SaveChangesAsync();
            return token;
        }
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            await World.DisposeAsync();
            File.Delete(TokenPath);
        }
    }
}
