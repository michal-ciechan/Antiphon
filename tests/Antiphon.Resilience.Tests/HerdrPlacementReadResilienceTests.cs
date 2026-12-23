using System.Net.Sockets;
using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Exceptions;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Infrastructure.Resilience.ReadHttpHost;

namespace Antiphon.Tests.Infrastructure.Resilience;

[Category("Unit")]
public class HerdrPlacementReadResilienceTests
{
    private readonly HerdrPlacementCheckRequest _check = new(Guid.NewGuid(),
        new HerdrLaunchOptions("workspace", "label", null, "title", TabLabel: "named"));
    private const string Success = """{"action":"relaunch","workspaceId":"w","tabId":"t","paneId":"p"}""";
    private static Reply Recovery(int n) => n == 1 ? new(503) : new(200, Success);
    private static Reply Problem(int status, string type, string detail) =>
        new(status, JsonSerializer.Serialize(new { type, detail }));

    [Test]
    public async Task PlacementReplaysOnlyObservation()
    {
        using var host = new ReadHttpHost(RunnerName) { Respond = Recovery };
        HerdrPlacementCheckResult? result = null;
        var error = await host.RunAsync(async ct => { result = await host.Runner.CheckHerdrPlacementAsync(_check, ct); });
        host.Sends.ShouldBe(2, "placement-sends");
        error.ShouldBeNull();
        host.CheckReplay("runner.check-herdr-placement", RunnerUrl + "/herdr/placement/check");
        var bytes = host.Named.Bodies[0];
        JsonSerializer.Deserialize<HerdrPlacementCheckRequest>(bytes, JsonSerializerOptions.Web).ShouldBe(_check);
        using var json = JsonDocument.Parse(bytes);
        json.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray().ShouldBe(new[] { "herdr", "sessionId" });
        result.ShouldBe(new HerdrPlacementCheckResult("relaunch", "w", "t", "p"));

        using var over = new ReadHttpHost(RunnerName) { Respond = Recovery };
        var large = _check with { Herdr = _check.Herdr with { PaneTitle = new string('x', 65_537) } };
        var refused = await over.RunAsync(ct => over.Runner.CheckHerdrPlacementAsync(large, ct));
        over.CheckPrimary();
        over.Primary.Bodies.Single().Length.ShouldBeGreaterThan(65_536);
        refused.ShouldBeOfType<ServiceUnavailableException>().Code.ShouldBe(HerdrProblemTypes.Unreachable);
    }

    [Test]
    public async Task PlacementRefusalSurvivesBodyReset()
    {
        var body = ScriptedBody.Reset();
        using var host = new ReadHttpHost(RunnerName)
        {
            Respond = n => n == 1 ? new(409) { Content = body } : new(200, Success)
        };
        var error = await host.RunAsync(ct => host.Runner.CheckHerdrPlacementAsync(_check, ct));
        body.Started.ShouldBeTrue();
        host.Sends.ShouldBe(1, "body-reset-409-posts");
        host.Named.Sends.ShouldBe(1);
        host.Wire.Single().Method.ShouldBe(HttpMethod.Post);
        host.Replies.Single().Disposed.ShouldBeTrue();
        error.ShouldBeOfType<ConflictException>();
    }

    [Test]
    public async Task PlacementPreservesErrorsAndDeadline()
    {
        using (var host = new ReadHttpHost(RunnerName)
        {
            Respond = n => n == 1 ? Problem(503, "first", "first detail") : Problem(503, "last", "last detail")
        })
        {
            var error = await host.RunAsync(ct => host.Runner.CheckHerdrPlacementAsync(_check, ct));
            host.Sends.ShouldBe(2, "terminal-sends");
            var final = error.ShouldBeOfType<ServiceUnavailableException>("terminal-type");
            (final.Code, final.Message).ShouldBe(("last", "last detail"));
            host.Replies.All(r => r.Disposed).ShouldBeTrue();
        }

        async Task<Exception?> RefusalAsync(Func<Reply> reply, int expected = 1)
        {
            using var host = new ReadHttpHost(RunnerName) { Respond = _ => reply() };
            var error = await host.RunAsync(ct => host.Runner.CheckHerdrPlacementAsync(_check, ct));
            host.Named.Sends.ShouldBe(expected);
            host.Replies.All(r => r.Disposed).ShouldBeTrue();
            return error;
        }

        var conflict = (await RefusalAsync(() => Problem(409, HerdrProblemTypes.PaneOccupied, "occupied")))
            .ShouldBeOfType<ConflictException>();
        (conflict.Code, conflict.Message).ShouldBe((HerdrProblemTypes.PaneOccupied, "occupied"));
        var missing = (await RefusalAsync(() => Problem(404, "gone", "missing pane")))
            .ShouldBeOfType<RunnerProblemException>();
        (missing.StatusCode, missing.Code, missing.Message).ShouldBe((404, "gone", "missing pane"));
        (await RefusalAsync(() => new(200, "null"))).ShouldBeOfType<InvalidOperationException>();
        (await RefusalAsync(() => new(200, "")) is JsonException).ShouldBeTrue();
        (await RefusalAsync(() => new(503, ""), 2)).ShouldBeOfType<ServiceUnavailableException>()
            .Code.ShouldBe(HerdrProblemTypes.Unreachable);

        foreach (var problem in new[] { true, false })
        {
            using var owner = new ReadHttpHost(RunnerName, runnerSeconds: 3);
            await ReadDeadline.VerifyAsync(owner, ct => owner.Runner.CheckHerdrPlacementAsync(_check, ct),
                3, "runner-owner", problem);
        }
        using var cancel = new ReadHttpHost(RunnerName) { Respond = Recovery };
        var canceled = await cancel.RunAsync(ct => cancel.Runner.CheckHerdrPlacementAsync(_check, ct), cancelInDelay: true);
        cancel.Sends.ShouldBe(1, "runner-cancel");
        (canceled is OperationCanceledException).ShouldBeTrue();
    }

    [Test]
    public async Task CommandsNeverReplay()
    {
        var attach = new HerdrAttachRequest(_check.SessionId, "pane", "claude", "claude", 42, "workspace");
        var preview = new HerdrPaneDisposalPreviewRequest("pane", _check.SessionId);
        using var open = new ReadHttpHost(RunnerName, configure: s =>
        {
            s.CircuitBreaker.MinimumThroughput = 2;
            s.CircuitBreaker.FailureRatio = 1;
        }) { Respond = _ => new(503) };
        Task<Exception?> CheckAsync() => open.RunAsync(ct => open.Runner.CheckHerdrPlacementAsync(_check, ct));
        var terminal = await CheckAsync();
        int initial = open.Sends;
        var rejected = await CheckAsync();
        (open.Sends - initial).ShouldBe(0, "open-sends");
        initial.ShouldBe(2);
        terminal.ShouldBeOfType<ServiceUnavailableException>();
        rejected.ShouldBeOfType<HttpRequestException>().Message.ShouldContain("circuit is open");
        open.Respond = _ => Problem(409, "occupied", "busy");
        (await open.RunAsync(ct => open.Runner.AttachHerdrAsync(attach, ct))).ShouldBeOfType<ConflictException>();
        open.Primary.Paths.Single().ShouldBe("/sessions/attach");
        (await open.RunAsync(ct => open.Runner.PreviewHerdrPaneDisposalAsync(preview, ct)))
            .ShouldBeOfType<ConflictException>().Code.ShouldBe(HerdrProblemTypes.Refused);
        open.Sends.ShouldBe(3);

        using var fresh = new ReadHttpHost(RunnerName);
        var range = new RunnerTranscriptRangeRequest(Guid.NewGuid(), 1, Guid.NewGuid(), 0, Seal: true);
        var effects = new List<(string Path, byte[] Body)>();
        fresh.Respond = _ =>
        {
            var request = fresh.Wire.Last();
            if (request.Method == HttpMethod.Get)
                return new(200, JsonSerializer.Serialize(new { features = new[] { HerdrPaneDisposalCodes.Capability } }));
            var path = request.RequestUri!.AbsolutePath;
            effects.Add((path, fresh.Primary.Bodies.Last()));
            if (effects.Count(e => e.Path == path) == 1)
                throw new HttpRequestException("reply lost", new SocketException((int)SocketError.ConnectionReset));
            return Problem(409, "duplicate", "second effect");
        };

        async Task DropAsync<T>(string label, string path, T expected, Func<CancellationToken, Task> invoke)
        {
            var error = await fresh.RunAsync(invoke);
            effects.Count(e => e.Path == path).ShouldBe(1, label);
            var request = fresh.Wire.Single(r => r.RequestUri!.AbsolutePath == path);
            request.Method.ShouldBe(HttpMethod.Post);
            request.Options.TryGetValue(ResilienceRequest.Operation, out _).ShouldBeFalse();
            fresh.Primary.Paths.Count(p => p == path).ShouldBe(1);
            JsonSerializer.Deserialize<T>(effects.Last().Body, JsonSerializerOptions.Web).ShouldBe(expected);
            error.ShouldBeOfType<HttpRequestException>().InnerException.ShouldBeOfType<SocketException>()
                .SocketErrorCode.ShouldBe(SocketError.ConnectionReset);
        }

        await DropAsync("attach-effects", "/sessions/attach", attach, ct => fresh.Runner.AttachHerdrAsync(attach, ct));
        await DropAsync("preview-effects", "/herdr/pane-disposals/preview", preview,
            ct => fresh.Runner.PreviewHerdrPaneDisposalAsync(preview, ct));
        await DropAsync("seal-effects", $"/sessions/{_check.SessionId:D}/task-transcripts/read", range,
            ct => fresh.Runner.ReadTaskTranscriptRangeAsync(_check.SessionId, range, ct));
        fresh.Named.Paths.Single().ShouldBe("/capabilities");
        fresh.Wire.Single(r => r.Method == HttpMethod.Get).RequestUri!.AbsolutePath.ShouldBe("/capabilities");
        fresh.Primary.Sends.ShouldBe(3);
    }
}
