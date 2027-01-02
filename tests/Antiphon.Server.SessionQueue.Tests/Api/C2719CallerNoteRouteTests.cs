using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// CARD-2719 at the routes. The session whose notes are read is the one the caller's own
/// delegation token names: a real settlement's completion note reaches an adopted caller through
/// collect and ack with nothing typed and the owed report closed; another session's token cannot
/// reach it; a capability token names no session. Create says when the caller's notes are withheld.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2719CallerNoteRouteTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Test]
    public async Task C2719_settled_report_reaches_an_adopted_caller_through_collect_and_ack()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        rig.Caller.DialogAdopted = true;
        var (taskId, _) = await rig.SettleReviewAsync();
        await rig.FlushAsync();
        var row = await rig.RowAsync(taskId);
        row.LastWithholdReason.ShouldBe(DialogDeliveryAdmission.AdoptedSession);
        (await OwedAsync(rig, taskId)).ShouldBeTrue();
        var (token, foreignToken, capabilityToken) = await TokensAsync(rig);
        await using var app = await StartApiAsync(rig);
        using var http = app.GetTestClient();

        // A capability names no session, so it has no held notes to read or acknowledge.
        using (var refused = await PostAsync(http, capabilityToken, "collect", new { limit = 10 }))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using (var refused = await PostAsync(http, capabilityToken, "ack", new { ids = new[] { row.Id }, leaseUntil = DateTime.UtcNow }))
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        // Another session's token reads only its own (empty) queue.
        (await JsonAsync(PostAsync(http, foreignToken, "collect", new { limit = 10 })))
            .GetProperty("notes").GetArrayLength().ShouldBe(0);

        var page = await JsonAsync(PostAsync(http, token, "collect", new { limit = 10 }));
        var note = page.GetProperty("notes").EnumerateArray().ShouldHaveSingleItem();
        note.GetProperty("id").GetGuid().ShouldBe(row.Id);
        note.GetProperty("body").GetString().ShouldBe(row.RemoteSpillBody ?? row.Body);
        note.GetProperty("sourceTaskId").GetGuid().ShouldBe(taskId);
        page.GetProperty("withholdReason").GetString().ShouldBe(DialogDeliveryAdmission.AdoptedSession);
        var lease = page.GetProperty("leaseUntil").GetDateTime();

        // Even with the right id and lease, another session cannot mark the caller's note received.
        var foreign = await JsonAsync(PostAsync(http, foreignToken, "ack", new { ids = new[] { row.Id }, leaseUntil = lease }));
        foreign.GetProperty("received").GetArrayLength().ShouldBe(0);
        (await rig.RowAsync(taskId)).Status.ShouldBe(QueuedMessageStatus.Pending);
        (await OwedAsync(rig, taskId)).ShouldBeTrue();

        // CARD-2944. The caller stops between printing and acknowledging. Its credential
        // still resolves to this session, but neither route may act for a stopped reader.
        await using var db = rig.World.CreateContext();
        var caller = db.AgentSessions.Where(s => s.Id == rig.World.CallerSessionId);
        await caller.ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionStatus.Stopped));
        var printed = new { ids = new[] { row.Id }, leaseUntil = lease };
        using var stoppedCollect = await PostAsync(http, token, "collect", new { limit = 10 });
        using var stoppedAck = await PostAsync(http, token, "ack", printed);
        new[] { stoppedCollect.StatusCode, stoppedAck.StatusCode }
            .ShouldBe([HttpStatusCode.Forbidden, HttpStatusCode.Forbidden]);
        (await OwedAsync(rig, taskId)).ShouldBeTrue();

        // A same-id resume gets a new generation and credential. It must read its own page.
        var (resumed, hash) = AgentTaskService.NewToken();
        var started = rig.World.Clock.GetUtcNow().UtcDateTime;
        await caller.ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionStatus.Running)
            .SetProperty(s => s.StartedAt, started).SetProperty(s => s.DelegationTokenHash, hash));
        var stale = await JsonAsync(PostAsync(http, resumed, "ack", printed));
        stale.GetProperty("notTaken").EnumerateArray().Select(e => e.GetGuid()).ShouldBe([row.Id]);
        (await rig.RowAsync(taskId)).Status.ShouldBe(QueuedMessageStatus.Pending);
        (await OwedAsync(rig, taskId)).ShouldBeTrue();
        rig.World.Clock.Advance(SessionMessageQueueService.CallerNoteLease + TimeSpan.FromSeconds(1));
        var fresh = await JsonAsync(PostAsync(http, resumed, "collect", new { limit = 10 }));
        fresh.GetProperty("notes").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(row.Id);
        token = resumed;
        lease = fresh.GetProperty("leaseUntil").GetDateTime();
        var ack = await JsonAsync(PostAsync(http, token, "ack", new { ids = new[] { row.Id }, leaseUntil = lease }));
        ack.GetProperty("received").EnumerateArray().Select(e => e.GetGuid()).ShouldBe([row.Id]);
        ack.GetProperty("notTaken").GetArrayLength().ShouldBe(0);
        var received = await rig.RowAsync(taskId);
        received.Status.ShouldBe(QueuedMessageStatus.Sent);
        received.DeliveryAttempts.ShouldBe(0, "nothing was typed");
        (await OwedAsync(rig, taskId)).ShouldBeFalse("the report reached its caller by the supported route");

        // The withhold lifts: neither the queue nor the notification scan types the received report.
        rig.Caller.DialogAdopted = false;
        await rig.FlushAsync();
        await rig.ScanAsync();
        await rig.FlushAsync();
        rig.Caller.SubmittedBodies.ShouldBeEmpty();
        rig.Caller.Inputs.ShouldBeEmpty();
        rig.Caller.ConditionalInputs.ShouldBeEmpty();
        (await rig.RowsAsync(taskId)).ShouldHaveSingleItem().Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task C2719_create_says_when_notes_to_the_caller_are_withheld()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        var (token, _, capabilityToken) = await TokensAsync(rig);
        await using var app = await StartApiAsync(rig);
        using var http = app.GetTestClient();

        rig.Caller.DialogAdopted = true;
        var withheld = await CreateAsync(http, token, rig.World.FinalReview("Review the owner, withheld."));
        withheld.GetProperty("noReplyRouting").GetBoolean().ShouldBeFalse();
        withheld.GetProperty("callerNotesWithheld").GetString().ShouldBe(DialogDeliveryAdmission.AdoptedSession);

        rig.Caller.DialogAdopted = false;
        Withheld(await CreateAsync(http, token, rig.World.FinalReview("Review the owner, open."))).ShouldBeNull();

        // A create that routes no reply has no caller session to warn about.
        rig.Caller.DialogAdopted = true;
        var unrouted = await CreateAsync(http, capabilityToken, rig.World.FinalReview("Review the owner, unrouted."));
        unrouted.GetProperty("noReplyRouting").GetBoolean().ShouldBeTrue();
        Withheld(unrouted).ShouldBeNull();

        static string? Withheld(JsonElement created) =>
            created.TryGetProperty("callerNotesWithheld", out var value) && value.ValueKind != JsonValueKind.Null
                ? value.GetString() : null;
    }

    // The routes use the rig's own queue singleton, as production has one: its session locks and
    // the caller's runtime registration (the adopted dialog) are the ones the flush uses.
    private static Task<Microsoft.AspNetCore.Builder.WebApplication> StartApiAsync(C544DeliveryRig rig) =>
        AgentTaskApiHost.StartAsync(rig, services => services.AddSingleton(rig.Queue));

    private static async Task<(string Caller, string Foreign, string Capability)> TokensAsync(C544DeliveryRig rig)
    {
        var (caller, callerHash) = AgentTaskService.NewToken();
        var (foreign, foreignHash) = AgentTaskService.NewToken();
        var capability = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        await using var db = rig.World.CreateContext();
        await db.AgentSessions.Where(s => s.Id == rig.World.CallerSessionId)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.DelegationTokenHash, callerHash));
        var second = C544World.Session(Guid.NewGuid(), "c2719-second-session", now);
        second.DelegationTokenHash = foreignHash;
        db.AgentSessions.Add(second);
        var id = Guid.NewGuid();
        db.DelegationCapabilities.Add(new DelegationCapability
        {
            Id = id, Name = "c2719-" + id.ToString("N")[..8], TokenHash = AgentTaskService.HashToken(capability),
            ProjectId = rig.World.Project.Id, RootsJson = JsonSerializer.Serialize(new[] { rig.World.RepositoryPath }),
            CreatedAt = now,
        });
        await db.SaveChangesAsync();
        return (caller, foreign, capability);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient http, string token, string verb, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/agent-tasks/caller-notes/{verb}")
        {
            Content = JsonContent.Create(body, options: Wire),
        };
        request.Headers.Add(AgentTaskEndpoints.TokenHeader, token);
        return await http.SendAsync(request);
    }

    private static async Task<JsonElement> CreateAsync(HttpClient http, string token, object request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/agent-tasks")
        {
            Content = JsonContent.Create(request, options: Wire),
        };
        message.Headers.Add(AgentTaskEndpoints.TokenHeader, token);
        using var response = await http.SendAsync(message);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> send)
    {
        using var response = await send;
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static async Task<bool> OwedAsync(C544DeliveryRig rig, Guid taskId)
    {
        await using var db = rig.World.CreateContext();
        return await CallerWakeStore.OwedReports(db, rig.World.Clock.GetUtcNow().UtcDateTime, rig.World.CallerSessionId)
            .AnyAsync(t => t.Id == taskId);
    }
}
