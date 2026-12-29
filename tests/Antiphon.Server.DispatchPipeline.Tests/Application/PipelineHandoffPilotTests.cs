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
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("MessageQueue")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PipelineHandoffPilotTests
{
    [Test]
    public Task C1281_DelayAccounting() => PipelineHandoffScenarios.DelayAccountingAsync();

    [Test]
    public Task C1281_WriterAuthorization() => PipelineHandoffScenarios.WriterAuthorizationAsync();

    [Test]
    public Task C1281_WriterReceipt() => PipelineHandoffScenarios.WriterReceiptAsync();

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
    public async Task C1840_TaskAdmissionRejectsABoundChildWithTheWrongRole()
    {
        await using var host = await PilotHost.CreateAsync();
        var (id, task) = await BindWrongRoleChildAsync(host);
        await using var scope = host.App.Services.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var caller = new AgentTaskService.Caller(null, host.World.CallerSessionId, host.World.RepositoryPath,
            ProjectId: host.World.Project.Id, IsOperator: true);
        var refused = await Should.ThrowAsync<ConflictException>(
            () => tasks.CreateAsync(task, caller, id, CancellationToken.None, acceptSpend: true));
        refused.Code.ShouldBe("handoff_child_mismatch");
    }

    [Test]
    public async Task C1840_ChildPostRejectsMismatchedBinding()
    {
        await using var host = await PilotHost.CreateAsync();
        var (id, task) = await BindWrongRoleChildAsync(host);
        using var refused = await host.Client.PostAsJsonAsync($"{host.Url}/{id:D}/child",
            new PipelineHandoffChildRequest(task, AcceptSpend: true));
        await AssertProblemAsync(refused, HttpStatusCode.Conflict, "handoff_child_mismatch");
    }

    private static async Task<(Guid Id, CreateAgentTaskRequest Task)> BindWrongRoleChildAsync(PilotHost host)
    {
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

        return (id, task);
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
}
