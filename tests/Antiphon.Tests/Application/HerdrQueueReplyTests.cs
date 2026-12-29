using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
public sealed class HerdrQueueReplyTests
{
    [Test]
    public async Task C872_Phone_home_preserves_an_unknown_input_result()
    {
        await using var host = await PhoneHomeTestHost.StartAsync();
        await using var peer = await host.ConnectPeerAsync();
        var live = await host.WaitLiveAsync();
        live.DispatchEligible = true;
        peer.Reply = frame => frame.Operation == PhoneHomeOperation.Input
            ? new PhoneHomeFrame(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: "herdr_result_unknown", ErrorDetail: "result unknown", StatusCode: 504)
            : null;
        var runner = new PhoneHomeRunnerClient(live);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failure = await Should.ThrowAsync<IOException>(() => runner.SendInputAsync(Guid.NewGuid(), "one message", deadline.Token));
        InputDeliveryUncertainException.Is(failure).ShouldBeTrue();
        peer.Inputs.ShouldHaveSingleItem();
    }

    [Test]
    public async Task C872_A_seven_second_send_text_reply_types_the_message_once()
    {
        const string body = "please run the deploy once";
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = schema.ConnectionString });
        await using var db = h.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.SessionBackend, SessionBackend.Herdr));
        var messageId = await h.SeedPendingMessageAsync(body);

        await using var peer = new FakeHerdrServer { EchoSendTextToScreen = true };
        var pane = peer.SeedWorkspace("w1", "test").Tabs.Single().Panes.Single();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.BeforeRequest = method => { if (method == "pane.send_text") received.TrySetResult(); };
        peer.TransformResult = (method, result) =>
        {
            if (method == "pane.send_text") applied.TrySetResult();
            return result;
        };
        var gate = peer.GateMethod("pane.send_text");
        peer.Start();
        await peer.WaitUntilListeningAsync();
        var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = peer.EndpointPath });
        await using var child = new HerdrPaneChild(client, new(), NullLogger.Instance, () => [], new SystemProcessLivenessProbe());
        await child.AttachExistingAsync(new HerdrPaneSidecar
        {
            SessionId = h.SessionId, WorkspaceKey = "test", WorkspaceId = "w1", TabId = pane.TabId, PaneId = pane.PaneId
        }, default);

        // Exercise the runner's 503 filter and HTTP client. The harness supplies the composer and transcript on Enter.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpClient();
        await using var app = builder.Build();
        app.UseRunnerExceptionMapping();
        app.MapPost("/sessions/{id:guid}/input", async (RunnerInputRequest request, CancellationToken ct) =>
        {
            await child.WriteAsync(request.Input, ct);
            return Results.NoContent();
        }).AddEndpointFilter(SessionReadLaunchRoutes.HerdrUnreachable);
        await app.StartAsync();
        using var http = app.GetTestClient();
        var runner = new SessionRunnerHttpClient(http, app.Services.GetRequiredService<IHttpClientFactory>(),
            Options.Create(new Antiphon.Server.Application.Settings.SessionRunnerSettings()));
        h.Adapter.BeforeInput = (input, ct) => runner.SendInputAsync(h.SessionId, input, ct);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var flush = h.Queue.FlushSessionAsync(h.SessionId, deadline.Token);
        try
        {
            await received.Task.WaitAsync(deadline.Token);
            await Task.Delay(TimeSpan.FromSeconds(7), deadline.Token);
        }
        finally
        {
            gate.Release();
            await flush;
        }

        await applied.Task.WaitAsync(deadline.Token);
        await h.Queue.FlushSessionAsync(h.SessionId, deadline.Token);
        peer.Requests.Where(r => r.GetProperty("method").GetString() == "pane.send_text")
            .Select(r => r.GetProperty("params").GetProperty("text").GetString()).ShouldBe([body]);
        pane.ScreenText.ShouldBe(body);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == messageId);
        (row.Status, row.DeliveryAttempts, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Sent, 1, (DeliveryVerdict?)DeliveryVerdict.Delivered));
    }
}
