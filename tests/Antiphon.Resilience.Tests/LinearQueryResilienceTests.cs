using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Infrastructure.Resilience.ReadHttpHost;

namespace Antiphon.Tests.Infrastructure.Resilience;

[Category("Unit")]
[NotInParallel("antiphon-resilience-meter")]
public class LinearQueryResilienceTests
{
    private const string Ids = "linear.issues-by-ids";
    private const string States = "linear.issues-by-states";
    private const string Project = "project-marker";
    private const string Auth = "synthetic-marker";
    internal const string Success = """
        {"data":{"issues":{"nodes":[{"id":"item","identifier":"P-1","title":"title","description":"text",
         "url":"https://issue.test/1","state":{"name":"Todo"},"priority":1,"labels":{"nodes":[{"name":" bug "}]},
         "inverseRelations":{"nodes":[{"issue":{"id":"parent"}}]}}]}}}
        """;

    private static IssueTrackerConfig Config(string authority = "a") =>
        new(TrackerKind.Linear, $"https://{authority}.test/graphql", Project, null, ["Todo"], null, null,
            new Dictionary<string, string>());

    [Test]
    public async Task StatesReplayFrozenQuery()
    {
        foreach (var entry in new[] { "candidates", "fallback", "explicit" })
        {
            var active = new List<string> { "Todo" };
            var states = new List<string>();
            if (entry == "explicit") states.Add("Doing");
            await ReplayAsync(States, (tracker, config, ct) =>
            {
                config = config with { ActiveStates = active };
                return entry == "candidates" ? tracker.FetchCandidatesAsync(config, ct)
                    : tracker.FetchByStatesAsync(config, states, ct);
            }, () => { active.Clear(); states.Clear(); }, [entry == "explicit" ? "Doing" : "Todo"]);
        }
    }

    [Test]
    public async Task IdsReplayFrozenQuery()
    {
        var ids = new List<string> { "id-marker\"", "mutation { change }" };
        await ReplayAsync(Ids, (tracker, config, ct) => tracker.FetchByIdsAsync(config, ids, ct),
            ids.Clear, ids.ToArray());

        foreach (var (status, body) in new[] { (401, ""), (500, ""), (200, "{"), (200, """{"errors":[{}]}""") })
        {
            using var host = new ReadHttpHost(LinearName) { Respond = n => n == 1 ? new(status, body) : new(200, Success) };
            var error = await host.RunAsync(ct => host.Linear.FetchByIdsAsync(Config(), ["1"], ct));
            host.Named.Sends.ShouldBe(1);
            if (status != 200) Status(error, status);
            else if (body == "{") (error is JsonException).ShouldBeTrue();
            else error.ShouldBeOfType<KeyNotFoundException>();
            host.Replies.Single().Disposed.ShouldBeTrue();
        }
    }

    private static async Task ReplayAsync(string operation,
        Func<LinearTracker, IssueTrackerConfig, CancellationToken, Task<IReadOnlyList<TrackedIssue>>> invoke,
        Action change, string[] expected)
    {
        var marker = "host-" + Guid.NewGuid().ToString("N");
        var key = "LINEAR_TEST_" + Guid.NewGuid().ToString("N");
        var config = Config(marker) with { ApiKeyEnv = key };
        using var host = new ReadHttpHost(LinearName) { Respond = Recovery };
        using var listener = new MeterListener();
        var counters = new List<(long Value, KeyValuePair<string, object?>[] Tags)>();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Antiphon.Resilience" && instrument.Name == "retry.attempts")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var fields = tags.ToArray();
            if (fields.Any(t => t.Key == "dependency" && Equals(t.Value, "linear"))) counters.Add((value, fields));
        });
        listener.Start();

        IReadOnlyList<TrackedIssue>? issues = null;
        Environment.SetEnvironmentVariable(key, Auth);
        try
        {
            var error = await host.RunAsync(async ct => { issues = await invoke(host.Linear, config, ct); }, pending: change);
            host.Sends.ShouldBe(2, operation == States ? "states-sends" : "ids-sends");
            error.ShouldBeNull();
        }
        finally { Environment.SetEnvironmentVariable(key, null); }

        host.CheckReplay(operation, config.BaseUrl);
        host.Wire.Count(r => r.Headers.TryGetValues("Authorization", out var values)
            && values.SequenceEqual(["Bearer " + Auth])).ShouldBe(2, "bearer-present");
        foreach (var request in host.Wire)
            request.Headers.Accept.Single().MediaType.ShouldBe("application/json");
        using var json = JsonDocument.Parse(host.Named.Bodies[0]);
        var query = string.Concat(json.RootElement.GetProperty("query").GetString()!.Where(c => !char.IsWhiteSpace(c)));
        var variables = json.RootElement.GetProperty("variables");
        var head = operation == States
            ? "queryAntiphonIssues($project:String,$states:[String!]){issues(filter:{project:{name:{eq:$project}}state:{name:{in:$states}}})"
            : "queryAntiphonIssuesById($ids:[String!]){issues(filter:{id:{in:$ids}})";
        const string fields = """{nodes{ididentifiertitledescriptionpriorityurlstate{name}labels{nodes{name}}inverseRelations(filter:{type:{eq:"blocks"}}){nodes{issue{ididentifier}}}}}}""";
        (query == head + fields).ShouldBeTrue(operation == States ? "states-document" : "ids-document");
        variables.EnumerateObject().Count().ShouldBe(operation == States ? 2 : 1);
        if (operation == States) variables.GetProperty("project").GetString().ShouldBe(Project);
        variables.GetProperty(operation == States ? "states" : "ids").Deserialize<string[]>().ShouldBe(expected);
        var item = issues!.Single();
        (item.ExternalId, item.ExternalKey, item.Title, item.Description, item.Url, item.State, item.Priority)
            .ShouldBe(("item", "P-1", "title", "text", "https://issue.test/1", "Todo", 5));
        item.Labels.Single().ShouldBe("bug");
        item.BlockedByExternalIds.Single().ShouldBe("parent");

        var retry = counters.Single();
        retry.Value.ShouldBe(1);
        retry.Tags.Select(t => t.Key + "=" + t.Value).Order().ToArray()
            .ShouldBe(new[] { "dependency=linear", "family=http", "reason=http:503" });
        var messages = string.Join('\n', host.Logs.Select(l => l.Message + string.Join(",", l.Properties.Values)));
        new[] { marker, Auth, Project, "https://", "AntiphonIssues", "variables", "id-marker" }
            .Any(m => messages.Contains(m, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse("diagnostic-leak");
        ReadTestSupport.CheckRetry(host.Logs, operation, "linear");
    }

    private static Reply Recovery(int n) => n == 1 ? new(503) : new(200, Success);
    private static void Status(Exception? error, int code) =>
        error.ShouldBeOfType<HttpRequestException>().StatusCode.ShouldBe((HttpStatusCode)code);

    [Test]
    public async Task SlowLinearReadWithinPrimaryDeadlineSucceeds()
    {
        using var host = new ReadHttpHost(LinearName);
        var body = new ScriptedBody(() => host.Clock.Advance(TimeSpan.FromSeconds(11)), Success);
        host.Respond = _ => new(200) { Content = body };
        var read = host.Linear.FetchCandidatesAsync(Config(), ReadTestSupport.TestToken);
        var error = await ReadTestSupport.ErrorAsync(read);
        body.Started.ShouldBeTrue();
        host.Named.Sends.ShouldBe(1);
        error.ShouldBeNull("slow-linear-success");
        (await read).Single().ExternalId.ShouldBe("item");
    }

    [Test]
    [Arguments(429)]
    [Arguments(401)]
    [Arguments(200)]
    public async Task LinearBodyResetRespectsReceivedStatus(int status)
    {
        var body = ScriptedBody.Reset();
        using var host = new ReadHttpHost(LinearName)
        {
            Respond = n => n == 1 ? new(status, retryAfter: 6) { Content = body } : new(200, Success)
        };
        var error = await host.RunAsync(ct => host.Linear.FetchByIdsAsync(Config(), ["1"], ct));
        body.Started.ShouldBeTrue();
        host.Sends.ShouldBe(status == 200 ? 2 : 1, $"body-reset-{status}-posts");
        host.Named.Sends.ShouldBe(host.Sends);
        host.Wire.All(r => r.Method == HttpMethod.Post).ShouldBeTrue();
        host.Replies.All(r => r.Disposed).ShouldBeTrue();
        if (status == 200) error.ShouldBeNull();
        else Status(error, status);
    }

    [Test]
    public async Task AdmissionUsesSerializedBytes()
    {
        const string escaped = "\"é";
        int length;
        using (var probe = new ReadHttpHost(LinearName) { Respond = _ => new(200, Success) })
        {
            (await probe.RunAsync(ct => probe.Linear.FetchByIdsAsync(Config(), [escaped], ct))).ShouldBeNull();
            length = probe.Named.Bodies.Concat(probe.Primary.Bodies).Single().Length;
        }
        var id = escaped + new string('x', 65_536 - length);
        using (var limit = new ReadHttpHost(LinearName) { Respond = Recovery })
        {
            var error = await limit.RunAsync(ct => limit.Linear.FetchByIdsAsync(Config(), [id], ct));
            limit.Sends.ShouldBe(2, "limit-sends");
            limit.Named.Bodies.All(b => b.Length == 65_536).ShouldBeTrue();
            limit.CheckReplay(Ids, Config().BaseUrl);
            error.ShouldBeNull();
        }
        using (var over = new ReadHttpHost(LinearName) { Respond = Recovery })
        {
            var error = await over.RunAsync(ct => over.Linear.FetchByIdsAsync(Config(), [id + "x"], ct));
            over.Sends.ShouldBe(1, "over-sends");
            over.CheckPrimary();
            over.Primary.Bodies.Single().Length.ShouldBe(65_537);
            Status(error, 503);
        }

        foreach (var scenario in new[] { "unknown", "wrong-method", "cross-dependency", "mutation", "stream" })
        {
            using var host = new ReadHttpHost(LinearName) { Respond = Recovery };
            using var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(LinearName);
            using var request = new HttpRequestMessage(scenario == "wrong-method" ? HttpMethod.Get : HttpMethod.Post,
                Config().BaseUrl);
            if (scenario == "stream") request.Content = new StreamContent(new MemoryStream([1]));
            else if (scenario == "mutation")
            {
                request.Content = new StringContent("""{"query":"mutation { change }"}""");
                request.Headers.Add("X-Resilience-Operation", Ids);
            }
            else ResilienceRequest.Stamp(request, scenario switch
            {
                "unknown" => "linear.unknown", "cross-dependency" => "runner.check-herdr-placement", _ => Ids
            });
            HttpStatusCode? status = null;
            var error = await host.RunAsync(async ct =>
            {
                using var response = await client.SendAsync(request, ct);
                status = response.StatusCode;
            });
            host.Named.Sends.ShouldBe(1, scenario);
            error.ShouldBeNull();
            status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        }

        foreach (var mode in new[] { "disabled", "absent", "finite" })
        {
            using var host = new ReadHttpHost(LinearName, configure: s => s.Enabled = mode != "disabled",
                finiteFactory: mode == "finite") { Respond = Recovery };
            using var direct = new HttpClient(host.Primary, disposeHandler: false);
            var tracker = mode == "absent" ? new LinearTracker(direct) : host.Linear;
            var error = await host.RunAsync(ct => tracker.FetchByIdsAsync(Config(), ["1"], ct));
            host.Primary.Sends.ShouldBe(1, mode + "-primary");
            host.CheckPrimary();
            Status(error, 503);
        }

        foreach (int status in new[] { 502, 503 })
        {
            using var host = new ReadHttpHost(LinearName, configure: s => s.Http.AllowedStatusCodes = [503])
                { Respond = n => n == 1 ? new(status) : new(200, Success) };
            var error = await host.RunAsync(ct => host.Linear.FetchByIdsAsync(Config(), ["1"], ct));
            host.Named.Sends.ShouldBe(status == 502 ? 1 : 2, "narrow-sends");
            if (status == 502) Status(error, status);
            else error.ShouldBeNull();
        }

        using var capped = new ReadHttpHost(LinearName, configure: s =>
        {
            s.CircuitBreaker.MinimumThroughput = 2;
            s.CircuitBreaker.FailureRatio = 1;
            s.Http.MaxAuthorityPipelines = 2;
        }) { Respond = n => n <= 2 ? new(503) : new(200, Success) };
        Task<Exception?> Query(string authority) =>
            capped.RunAsync(ct => capped.Linear.FetchByIdsAsync(Config(authority), ["1"], ct));
        Status(await Query("a"), 503);
        (await Query("a")).ShouldBeOfType<HttpRequestException>().Message.ShouldContain("circuit is open");
        capped.Sends.ShouldBe(2);
        (await Query("b")).ShouldBeNull();
        (await Query("c")).ShouldBeNull();
        capped.Services.GetRequiredService<ResiliencePipelineCache>().ActiveHttpPipelines("linear")
            .ShouldBe(2, "authority-count");
        (await Query("a")).ShouldBeNull();
        capped.Named.Sends.ShouldBe(5);
    }

    [Test]
    public async Task LinearKeepsOneDeadline()
    {
        static Task Query(ReadHttpHost host, CancellationToken ct) => host.Linear.FetchByIdsAsync(Config(), ["1"], ct);
        using (var total = new ReadHttpHost(LinearName, 180, configure: s =>
        {
            s.MaxRetryAttempts = 100;
            s.CircuitBreaker.MinimumThroughput = 1000;
        }))
            await ReadDeadline.VerifyAsync(total, ct => Query(total, ct), 120, "total-cancel");
        foreach (var decode in new[] { false, true })
        {
            using var owner = new ReadHttpHost(LinearName, 3);
            await ReadDeadline.VerifyAsync(owner, ct => Query(owner, ct), 3,
                decode ? "decode-cancel" : "linear-owner", decode: decode);
        }
        using var cancel = new ReadHttpHost(LinearName) { Respond = Recovery };
        var error = await cancel.RunAsync(ct => Query(cancel, ct), cancelInDelay: true);
        cancel.Sends.ShouldBe(1, "linear-cancel");
        (error is OperationCanceledException).ShouldBeTrue();

        foreach (int hint in new[] { 6, 4 })
        {
            using var host = new ReadHttpHost(LinearName, hint == 6 ? 100 : 3)
                { Respond = n => n == 1 ? new(503, retryAfter: hint) : new(200, Success) };
            Status(await host.RunAsync(ct => Query(host, ct)), 503);
            host.Named.Sends.ShouldBe(1);
        }
    }
}
