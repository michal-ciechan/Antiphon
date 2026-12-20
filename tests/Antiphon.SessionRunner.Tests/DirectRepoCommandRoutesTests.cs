using System.Net;
using System.Net.Http.Json;
using Antiphon.RepoCommands;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #256: Command schedules on a direct-mode runner, through the real routes on a loopback listener. Once its operator opted in,
/// with phone-home off and a transport secret, the capabilities advertise <c>scheduledCommandsV1</c> and its repos, and the routes start
/// and report a run only for a caller that presents the secret. Without any of those the feature is not advertised and the routes do not
/// answer. The executor is a fake: nothing runs.
/// </summary>
[Category("Integration")]
public sealed class DirectRepoCommandRoutesTests
{
    private const string Sha = "1111111111222222222233333333334444444444";
    private const string Secret = "direct-transport-secret";

    [Test]
    public async Task An_opted_in_direct_runner_advertises_commands_and_runs_them_only_for_the_transport_secret(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var jobs = new List<RepoCommandJob>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await StartAsync(scratch, enabled: true, phoneHome: false, writeSecret: true, jobs, ct, gate.Task);
        using var anonymous = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, Secret);

        var caps = (await anonymous.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct)).ShouldNotBeNull();
        (caps.Features ?? []).Count(f => f == RunnerCapabilityFeatures.ScheduledCommandsV1).ShouldBe(1);
        caps.ScheduledCommandRepos.ShouldBe(["acme/tools"]);

        var runId = Guid.NewGuid();
        var start = new PhoneHomeRunRepoCommandRequest(runId, "acme/tools", Sha, "check");
        using (var refused = await anonymous.PostAsJsonAsync(DirectRepoCommandWire.Route, start, ct))
            refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using (var wrong = new HttpRequestMessage(HttpMethod.Post, DirectRepoCommandWire.Route) { Content = JsonContent.Create(start) })
        {
            wrong.Headers.Add(PhoneHomeProtocol.SecretHeader, "not-the-secret");
            (await anonymous.SendAsync(wrong, ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }
        jobs.ShouldBeEmpty("nothing starts without the secret");

        var started = await PostAsync(http, start, ct);
        (started.RunId, started.State).ShouldBe((runId, PhoneHomeRepoCommandStatus.Running));
        (await PostAsync(http, start, ct)).State.ShouldBe(PhoneHomeRepoCommandStatus.Running, "a repeated start is the same run");

        gate.SetResult();
        PhoneHomeRepoCommandStatus done;
        do
        {
            await Task.Delay(10, ct);
            done = (await http.GetFromJsonAsync<PhoneHomeRepoCommandStatus>($"{DirectRepoCommandWire.Route}/{runId:D}", ct)).ShouldNotBeNull();
        }
        while (done.State == PhoneHomeRepoCommandStatus.Running);
        (done.State, done.ExitCode, done.LastLine).ShouldBe((PhoneHomeRepoCommandStatus.Done, 0, """{"status":"ok","summary":"quiet"}"""));
        var job = jobs.ShouldHaveSingleItem();
        (job.Repo, job.Sha, job.Name, job.Checkout, job.Where).ShouldBe(("acme/tools", Sha, "check", "/work/tools", "local"));

        (await http.GetFromJsonAsync<PhoneHomeRepoCommandStatus>($"{DirectRepoCommandWire.Route}/{Guid.NewGuid():D}", ct))!.State
            .ShouldBe(PhoneHomeRepoCommandStatus.Unknown);
        var other = await PostAsync(http, start with { RunId = Guid.NewGuid(), Repo = "acme/other" }, ct);
        (other.State, other.Error).ShouldBe((PhoneHomeRepoCommandStatus.Done, "This runner does not run commands of acme/other (SessionRunner:ScheduledCommands:Repos)."));
    }

    [Test]
    [Arguments("not opted in")]
    [Arguments("phone-home")]
    [Arguments("no secret")]
    public async Task A_direct_runner_without_opt_in_with_phone_home_or_without_a_secret_neither_advertises_nor_runs(string scenario, CancellationToken ct)
    {
        using var scratch = new Scratch();
        var jobs = new List<RepoCommandJob>();
        await using var app = await StartAsync(scratch, enabled: scenario != "not opted in", phoneHome: scenario == "phone-home",
            writeSecret: scenario != "no secret", jobs, ct);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Add(PhoneHomeProtocol.SecretHeader, Secret);

        var caps = (await http.GetFromJsonAsync<RunnerCapabilitiesDto>("capabilities", ct)).ShouldNotBeNull();
        (caps.Features ?? []).ShouldNotContain(RunnerCapabilityFeatures.ScheduledCommandsV1);
        caps.ScheduledCommandRepos.ShouldBeNull();

        using var reply = await http.PostAsJsonAsync(DirectRepoCommandWire.Route, new PhoneHomeRunRepoCommandRequest(Guid.NewGuid(), "acme/tools", Sha, "check"), ct);
        reply.StatusCode.ShouldBe(scenario == "no secret" ? HttpStatusCode.Unauthorized : HttpStatusCode.NotFound);
        jobs.ShouldBeEmpty();
    }

    private static async Task<PhoneHomeRepoCommandStatus> PostAsync(HttpClient http, PhoneHomeRunRepoCommandRequest request, CancellationToken ct)
    {
        using var reply = await http.PostAsJsonAsync(DirectRepoCommandWire.Route, request, ct);
        reply.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await reply.Content.ReadFromJsonAsync<PhoneHomeRepoCommandStatus>(ct)).ShouldNotBeNull();
    }

    private static async Task<WebApplication> StartAsync(Scratch scratch, bool enabled, bool phoneHome, bool writeSecret, List<RepoCommandJob> jobs,
        CancellationToken ct, Task? gate = null)
    {
        var secretPath = Path.Combine(scratch.Root, "transport-secret");
        if (writeSecret)
        {
            using var stream = OwnerPrivateCredentialFile.Create(secretPath);
            using var writer = new StreamWriter(stream);
            writer.Write(Secret);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [RunnerHttpCredentials.WorkspaceSecretPathKey] = secretPath,
        });
        builder.Services.AddSingleton(Options.Create(new PhoneHomeSettings { Enabled = phoneHome }));
        builder.Services.AddSingleton(new RunnerRepoCommands(
            new RunnerScheduledCommandSettings { Enabled = enabled, Repos = [new() { Repo = "acme/tools", Checkout = "/work/tools" }] },
            PhoneHomeProtocol.LocalRunnerId, () => ["herdr"], NullLogger.Instance, execute: async (job, token) =>
            {
                lock (jobs)
                    jobs.Add(job);
                await (gate ?? Task.CompletedTask).WaitAsync(token);
                const string last = """{"status":"ok","summary":"quiet"}""";
                return new RepoCommandRun(job.Repo, job.Sha, job.Name, job.Where, 0, false, null, 5, "quiet", last,
                    RepoCommandReport.TryParse(last), "scripts/check.sh");
            }));
        var app = builder.Build();
        var baseline = new RunnerCapabilitiesDto("conpty", "auto", "test", false) { Features = [RunnerCapabilityFeatures.SessionGenerationV1] };
        app.MapDirectRepoCommands();
        app.MapGet("/capabilities", (HttpContext context) => DirectRepoCommandRoutes.WithDirectRepoCommands(context, baseline));
        await app.StartAsync(ct);
        return app;
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "direct-repo-commands-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A scratch folder left behind is harmless.
            }
        }
    }
}
