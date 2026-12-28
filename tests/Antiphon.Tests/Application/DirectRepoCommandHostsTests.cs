using System.Net.Http.Json;
using Antiphon.RepoCommands;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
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
using SessionRunnerSettings = Antiphon.Server.Application.Settings.SessionRunnerSettings;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #256: a Command schedule's command on the direct-mode desktop runner, end to end over loopback: the server's real
/// <see cref="RepoCommandHosts"/> and <see cref="SessionRunnerHttpClient"/> against the runner's real routes. The desktop runner is
/// opted in by its capabilities, the server's checks pass for a Windows herdr command, the run starts and is followed to its result, and
/// a server whose transport secret is missing or different ends the fire with that reason before anything runs. The runner's executor is
/// a fake: nothing runs.
/// </summary>
[Category("Integration")]
public sealed class DirectRepoCommandHostsTests
{
    private const string Sha = "1111111111222222222233333333334444444444";
    private const string Secret = "direct-transport-secret";

    private const string Commands = """
        commands:
          check:
            run: [scripts/check.cmd]
            os: windows
            needs: [herdr]
            timeout: 45m
        """;

    [Test]
    public async Task The_server_runs_a_command_on_the_direct_desktop_runner_and_follows_it_to_its_result(CancellationToken ct)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "direct-repo-command-hosts-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var secretPath = WriteSecret(root, "transport-secret", Secret);
            var wrongPath = WriteSecret(root, "wrong-secret", "a-different-secret");
            var jobs = new List<RepoCommandJob>();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var runner = await StartRunnerAsync(secretPath, jobs, gate.Task, ct);
            var hosts = Hosts(runner, secretPath);

            var target = (await hosts.DescribeAsync(PhoneHomeProtocol.LocalRunnerId, ct)).ShouldNotBeNull();
            (target.OptedIn, target.Connected, target.Allows("acme/tools"), target.Os).ShouldBe((true, true, true, RepoCommandPlatform.Windows));
            var definition = RepoCommandsFile.Parse(Commands).Find("check", out _).ShouldNotBeNull();
            ScheduleService.TargetRefusal(target, "acme/tools", definition).ShouldBeNull("a herdr command may run on the desktop runner");

            var runId = Guid.NewGuid();
            (await hosts.StartAsync(target, runId, "acme/tools", Sha, "check", ct)).Running.ShouldBeTrue();
            (await hosts.ProgressAsync(target, runId, "acme/tools", Sha, "check", ct)).Running.ShouldBeTrue();
            gate.SetResult();
            RepoCommandProgress progress;
            do
            {
                await Task.Delay(10, ct);
                progress = await hosts.ProgressAsync(target, runId, "acme/tools", Sha, "check", ct);
            }
            while (progress.Running);
            var run = progress.Run.ShouldNotBeNull();
            (run.Where, run.ExitCode, run.Error, run.Report?.Status, run.Display).ShouldBe(("local", 0, null, "ok", "scripts/check.cmd"));
            jobs.ShouldHaveSingleItem().Where.ShouldBe("local");

            var wrong = await Hosts(runner, wrongPath).StartAsync(target, Guid.NewGuid(), "acme/tools", Sha, "check", ct);
            wrong.Running.ShouldBeFalse();
            wrong.Run!.Error.ShouldBe("The desktop runner refused this server's transport secret (SessionRunner:WorkspaceSlotSecretPath must name the same secret on both).");
            var none = await Hosts(runner, Path.Combine(root, "missing")).StartAsync(target, Guid.NewGuid(), "acme/tools", Sha, "check", ct);
            none.Run!.Error.ShouldStartWith("This server has no readable transport secret");
            jobs.Count.ShouldBe(1, "a refused secret runs nothing");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static RepoCommandHosts Hosts(WebApplication runner, string secretPath)
    {
        var uri = new Uri(runner.Urls.Single());
        var client = new SessionRunnerHttpClient(new HttpClient(), new PlainClients(),
            Options.Create(new SessionRunnerSettings { BaseUrl = uri.ToString(), WorkspaceSlotSecretPath = secretPath }));
        return new RepoCommandHosts(new DesktopDirectory(client), null!, Options.Create(new ScheduleSettings()), null!, NullLogger<RepoCommandHosts>.Instance);
    }

    private static string WriteSecret(string root, string name, string value)
    {
        var path = Path.Combine(root, name);
        using var stream = OwnerPrivateCredentialFile.Create(path);
        using var writer = new StreamWriter(stream);
        writer.Write(value);
        return path;
    }

    private static async Task<WebApplication> StartRunnerAsync(string secretPath, List<RepoCommandJob> jobs, Task gate, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [RunnerHttpCredentials.WorkspaceSecretPathKey] = secretPath });
        builder.Services.AddSingleton(Options.Create(new PhoneHomeSettings { Enabled = false }));
        builder.Services.AddSingleton(new RunnerRepoCommands(
            new RunnerScheduledCommandSettings { Enabled = true, Repos = [new() { Repo = "acme/tools", Checkout = "/work/tools" }] },
            PhoneHomeProtocol.LocalRunnerId, () => ["herdr"], NullLogger.Instance, execute: async (job, token) =>
            {
                lock (jobs)
                    jobs.Add(job);
                await gate.WaitAsync(token);
                const string last = """{"status":"ok","summary":"quiet"}""";
                return new RepoCommandRun(job.Repo, job.Sha, job.Name, job.Where, 0, false, null, 5, "quiet", last,
                    RepoCommandReport.TryParse(last), "scripts/check.cmd");
            }));
        var app = builder.Build();
        var baseline = new RunnerCapabilitiesDto("conpty", "auto", "test", false)
        {
            Platform = RunnerPlatformWire.Windows,
            SessionBackends = [SessionBackends.PtyHost, SessionBackends.Herdr],
        };
        app.MapDirectRepoCommands();
        app.MapGet("/capabilities", (HttpContext context) => DirectRepoCommandRoutes.WithDirectRepoCommands(context, baseline));
        await app.StartAsync(ct);
        return app;
    }

    private sealed class PlainClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>The directory's desktop row: "local" resolves to the direct client, described from its live capabilities.</summary>
    private sealed class DesktopDirectory(SessionRunnerHttpClient client) : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => client;
        public ISessionRunnerClient Resolve(string? runnerId) => client;
        public IReadOnlyList<string> KnownRunnerIds => [PhoneHomeProtocol.LocalRunnerId];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));

        public async Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct)
        {
            var capabilities = await client.GetCapabilitiesAsync(ct);
            return new RunnerDescriptor(RunnerPlatformWire.DesktopId, "Desktop", capabilities?.Platform, null, capabilities is not null,
                capabilities is not null, false, null, capabilities);
        }
    }
}
