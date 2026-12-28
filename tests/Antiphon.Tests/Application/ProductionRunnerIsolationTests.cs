using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Server.Infrastructure.Store;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0204: booting a shared test host launches nothing on any session-runner.
///
/// <para>Before this card, every <see cref="AntiphonWebAppFactory"/> boot ran the real
/// <c>AgentTaskCheckHostedService</c>, which provisioned the check interpreter and started it at
/// once through the real <c>SessionRunner:BaseUrl</c> — the production daemon on 17204 — with the
/// factory's <c>cmd.exe</c> definition. The session row lived in this host's throwaway schema; the
/// detached <c>Antiphon.PtyHost</c> holding an interactive <c>cmd.exe</c> lived forever. One
/// <c>HealthEndpointTests</c> run reproduced it. These pins hold each layer of the fix in place.</para>
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public class ProductionRunnerIsolationTests
{
    private readonly AntiphonWebAppFactory _factory;

    public ProductionRunnerIsolationTests(AntiphonWebAppFactory factory) => _factory = factory;

    [Before(Test)]
    public Task ResetAsync() => _factory.ResetAsync();

    [Test]
    public async Task Booting_the_shared_host_starts_no_session_anywhere()
    {
        // Force the host up (ClassDataSource builds it lazily) and let the startup hosted services
        // run their first pass: the check hosted service provisions on StartAsync, so by the time
        // /api/version answers, any launch it was going to make has been attempted.
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var runner = _factory.Services.GetRequiredService<ISessionRunnerClient>();
        runner.ShouldBeSameAs(_factory.SessionRunner,
            "the host's ISessionRunnerClient must be the refusing fake, not the HTTP client");
        _factory.SessionRunner.LaunchAttempts.ShouldBeEmpty(
            "no hosted service may try to start a session when the host boots");

        var settings = _factory.Services.GetRequiredService<IOptions<SessionRunnerSettings>>().Value;
        settings.BaseUrl.ShouldBe(ProductionRunnerGuard.DeadRunnerBaseUrl);
        settings.BaseUrl.ShouldNotContain("17204");
        settings.Enabled.ShouldBeFalse("the event pump has no runner to stream from");
    }

    [Test]
    public async Task The_check_interpreter_is_off_and_its_directory_is_not_the_production_one()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var delegation = _factory.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        delegation.CheckInterpreterEnabled.ShouldBeFalse(
            "starting the check interpreter is the launch that leaked a cmd.exe pty-host per boot");
        CheckInterpreterProvisioner.ResolveWorkingDirectory(delegation)
            .ShouldNotBe(@"C:\logs\antiphon\check-interpreter",
                "a test host that re-enables the interpreter must still not share the production directory");

        // Disabled means the provisioner never wrote the agent: the slug from appsettings is absent
        // from this host's own schema.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var slug = CheckInterpreterProvisioner.Slug(delegation);
        (await db.Agents.AnyAsync(a => a.Slug == slug)).ShouldBeFalse(
            $"the check interpreter '{slug}' must not be provisioned in a test host");
    }

    [Test]
    public async Task The_diagnose_seat_is_off_and_its_directory_is_not_the_production_one()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var delegation = _factory.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        delegation.DiagnoseEnabled.ShouldBeFalse(
            "starting the diagnose seat is the same launch leak as the check interpreter (CARD-0352)");
        DiagnoseProvisioner.ResolveWorkingDirectory(delegation)
            .ShouldNotBe(@"C:\logs\antiphon\diagnose",
                "a test host that re-enables diagnose must still not share the production directory");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var slug = DiagnoseProvisioner.Slug(delegation);
        (await db.Agents.AnyAsync(a => a.Slug == slug)).ShouldBeFalse(
            $"the diagnose seat '{slug}' must not be provisioned in a test host");
    }

    [Test]
    public async Task The_output_distiller_is_off_and_its_directory_is_not_the_production_one()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var delegation = _factory.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        delegation.OutputDistillerEnabled.ShouldBeFalse(
            "starting the output distiller is the same launch leak as the check interpreter (CARD-0330)");
        OutputDistillerProvisioner.ResolveWorkingDirectory(delegation)
            .ShouldNotBe(@"C:\logs\antiphon\output-distiller",
                "a test host that re-enables the distiller must still not share the production directory");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var slug = OutputDistillerProvisioner.Slug(delegation);
        (await db.Agents.AnyAsync(a => a.Slug == slug)).ShouldBeFalse(
            $"the output distiller '{slug}' must not be provisioned in a test host");
    }

    /// <summary>
    /// CARD-2816: the shared host writes its instructions file under its own workspace.
    /// The assembly guard's temp path is only the belt for a bare Program boot.
    /// </summary>
    [Test]
    public async Task The_orchestrator_instructions_file_stays_inside_this_hosts_workspace()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var delegation = _factory.Services.GetRequiredService<IOptions<DelegationSettings>>().Value;
        var workspace = _factory.Services.GetRequiredService<IConfiguration>()["Git:WorkspacePath"];
        workspace.ShouldNotBeNullOrWhiteSpace();
        var path = delegation.OrchestratorInstructions.Path;
        path.ShouldNotBeNullOrWhiteSpace();
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(workspace);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        full.StartsWith(root, comparison).ShouldBeTrue($"{path} is outside {workspace}");
        var userDefault = AntiphonDataPaths.ResolveOrchestratorInstructionsPath(
            OrchestratorInstructionsPaths.FromCurrentProcess(), null);
        full.ShouldNotBe(userDefault);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!File.Exists(full) && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        File.Exists(full).ShouldBeTrue(full);
    }

    /// <summary>
    /// CARD-2818: the key ring is created while the server is composed, before the factory's
    /// in-memory settings exist. This host's early path has to be its own workspace. The assembly
    /// guard's temp folder is only the belt for a bare Program boot.
    /// </summary>
    [Test]
    public async Task The_user_data_paths_stay_inside_this_hosts_workspace()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var workspace = _factory.Services.GetRequiredService<IConfiguration>()["Git:WorkspacePath"];
        workspace.ShouldNotBeNullOrWhiteSpace();
        var environment = OrchestratorInstructionsPaths.FromCurrentProcess();
        var vapidDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Antiphon", "web-push-vapid.json");
        var push = _factory.Services.GetRequiredService<IOptions<TeamHomeSettings>>().Value.Push.KeyPath;
        (string Name, string? Path, string UserDefault)[] resolved =
        [
            ("key ring",
                _factory.Services.GetRequiredService<DataProtectionKeyRingStatus>().KeyRingPath,
                new DataProtectionSettings().ResolveKeyRingPath(environment)),
            ("store",
                _factory.Services.GetRequiredService<LocalStore>().Root,
                AntiphonDataPaths.ResolveStoreRoot(environment, null, null)),
            ("push key",
                string.IsNullOrWhiteSpace(push) ? vapidDefault : push,
                vapidDefault),
            ("operator token",
                OperatorTokenFile.ResolvePath(
                    _factory.Services.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>().Value.OperatorTokenPath),
                OperatorTokenFile.DefaultPath()),
            ("instructions",
                _factory.Services.GetRequiredService<IOptions<DelegationSettings>>().Value.OrchestratorInstructions.Path,
                AntiphonDataPaths.ResolveOrchestratorInstructionsPath(environment, null)),
        ];

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var root = Path.GetFullPath(workspace);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
            root += Path.DirectorySeparatorChar;
        var failures = new List<string>();
        foreach (var (name, path, userDefault) in resolved)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                failures.Add($"{name} is unset");
                continue;
            }

            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root, comparison))
                failures.Add($"{name} {path} is outside {workspace}");
            var forbidden = Path.GetFullPath(userDefault);
            if (full.Equals(forbidden, comparison))
                failures.Add($"{name} {path} is the user path");
            var folder = Path.GetFullPath(Path.GetDirectoryName(forbidden)!);
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.Equals(folder, comparison) || full.StartsWith(prefix, comparison))
                failures.Add($"{name} {path} is inside {folder}");
        }

        failures.ShouldBeEmpty(string.Join("; ", failures));
    }

    /// <summary>
    /// rc run acca11ba (2026-11-24): the shared host booted in Development, whose defaults add the
    /// server assembly's <c>dotnet user-secrets</c> store (<c>antiphon-server</c>). On the desktop that
    /// store holds the operator's review settings (<c>scripts/review-github-setup.ps1</c> writes
    /// <c>Review:Agents:Runner=local</c>), so a reviewer task request there carried RunnerId "local"
    /// while server2, with no store, passed. A factory host reads no user-secrets source at all,
    /// whatever machine it boots on.
    /// </summary>
    [Test]
    public async Task The_shared_host_reads_no_user_secrets_store()
    {
        using var client = _factory.CreateClient();
        (await client.GetAsync("/api/version")).StatusCode.ShouldBe(HttpStatusCode.OK);

        var root = (IConfigurationRoot)_factory.Services.GetRequiredService<IConfiguration>();
        UserSecretsProviders(root.Providers).ShouldBeEmpty(
            "the machine's user-secrets store must not configure a test host");
        _factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value.Runner.ShouldBeNull(
            "no reviewer runner is configured for a test host");
    }

    private static IEnumerable<string> UserSecretsProviders(IEnumerable<IConfigurationProvider> providers) =>
        providers.SelectMany(p => p switch
        {
            JsonConfigurationProvider { Source.Path: AntiphonWebAppFactory.UserSecretsFileName } json =>
                new[] { json.Source.Path! },
            ChainedConfigurationProvider { Configuration: IConfigurationRoot inner } => UserSecretsProviders(inner.Providers),
            _ => Enumerable.Empty<string>(),
        });
}
