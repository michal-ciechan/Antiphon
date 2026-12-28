using System.Net.Sockets;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Integration")]
public class ProductionRunnerGuardTests
{
    /// <summary>The pin on the assembly guard: it has run before any test, and the port it chose is dead.</summary>
    [Test]
    public async Task Every_program_boot_in_this_assembly_is_pointed_at_a_dead_runner()
    {
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.BaseUrlEnvVar)
            .ShouldBe(ProductionRunnerGuard.DeadRunnerBaseUrl,
                "the [Before(Assembly)] guard must override SessionRunner:BaseUrl before any Program boots "
                + $"(this process inherited '{ProductionRunnerGuard.InheritedBaseUrl ?? "<unset>"}')");
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.CheckInterpreterEnvVar)
            .ShouldBe("false");
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.DiagnoseEnvVar)
            .ShouldBe("false",
                "CARD-0352: DiagnoseProvisioner must not start antiphon-diagnose on a Program boot in this assembly");
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.HangfireServerEnabledEnvVar)
            .ShouldBe("false",
                "CARD-0298: AddHangfireServer must not run in a Program boot in this assembly");
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.ZombieCensusEnabledEnvVar)
            .ShouldBe("false",
                "CARD-1222: ZombieCensus:Enabled true off Windows fails startup validation");
        Environment.GetEnvironmentVariable(ProductionRunnerGuard.RepositoryGitMaintenanceEnabledEnvVar)
            .ShouldBe("false",
                "CARD-2711: a Program boot must not run git maintenance on the operator's C:\\src\\Antiphon checkout");

        var uri = new Uri(ProductionRunnerGuard.DeadRunnerBaseUrl);
        using var socket = new TcpClient();
        var connect = socket.ConnectAsync(uri.Host, uri.Port);
        var finished = await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(5)));
        finished.ShouldBeSameAs(connect, "a refused connection must fail fast, not hang");
        await Should.ThrowAsync<SocketException>(connect,
            $"nothing may be listening on {uri} - it is the address every test host is sent to");
    }

    /// <summary>A launch attempt through the fake is an exception that names the card, and is recorded.</summary>
    [Test]
    public async Task The_refusing_client_records_and_refuses_a_launch()
    {
        var client = new RefusingSessionRunnerClient();
        var id = Guid.NewGuid();
        var spec = new AgentLaunchSpec(
            DefinitionName: "test-raw", Kind: AgentKind.Raw, Exe: "cmd.exe", Args: [],
            Env: new Dictionary<string, string>(), Cwd: @"C:\nowhere", Cols: 120, Rows: 30);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => client.StartAsync(id, spec, CancellationToken.None));

        ex.Message.ShouldContain("CARD-0204");
        client.LaunchAttempts.ShouldHaveSingleItem().SessionId.ShouldBe(id);
        (await client.ListAsync(CancellationToken.None)).ShouldBeEmpty();
    }

    /// <summary>
    /// CARD-2816: a Program boot that leaves Delegation:OrchestratorInstructions:Path empty writes
    /// factory defaults over the operator's instructions file. The assembly guard must point that
    /// path at this process's temp data folder before any host starts.
    /// </summary>
    [Test]
    public void Every_program_boot_resolves_orchestrator_instructions_outside_the_user_data_folder()
    {
        var environment = OrchestratorInstructionsPaths.FromCurrentProcess();
        var userDefault = AntiphonDataPaths.ResolveOrchestratorInstructionsPath(environment, null);
        ProductionRunnerGuard.OrchestratorInstructionsFileName
            .ShouldBe(AntiphonDataPaths.OrchestratorInstructionsFileName);
        var configured = Environment.GetEnvironmentVariable(ProductionRunnerGuard.OrchestratorInstructionsPathEnvVar);
        var resolved = AntiphonDataPaths.ResolveOrchestratorInstructionsPath(environment, configured);

        resolved.ShouldNotBe(userDefault,
            "CARD-2816: a test host must not resolve orchestrator instructions to the user data folder");
        Path.IsPathRooted(resolved).ShouldBeTrue();
        Path.GetFileName(resolved).ShouldBe(AntiphonDataPaths.OrchestratorInstructionsFileName);
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!temp.EndsWith(Path.DirectorySeparatorChar))
            temp += Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        Path.GetFullPath(resolved).StartsWith(temp, comparison).ShouldBeTrue(
            $"CARD-2816: {resolved} is outside {temp}");
    }

    /// <summary>
    /// CARD-2818: an empty key ring, store, push key or operator token resolves into the user data
    /// folder, and the key ring folder is created at composition. The assembly guard must point all
    /// five paths (with the instructions file) at this process's temp data before any host starts.
    /// </summary>
    [Test]
    public void Every_program_boot_resolves_user_data_paths_outside_the_user_data_folder()
    {
        var environment = OrchestratorInstructionsPaths.FromCurrentProcess();
        var keyRingConfigured = Environment.GetEnvironmentVariable("DataProtection__KeyRingPath");
        var pushConfigured = Environment.GetEnvironmentVariable("TeamHome__Push__KeyPath");
        var vapidDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Antiphon", "web-push-vapid.json");
        (string Name, string Path, string UserDefault)[] resolved =
        [
            ("key ring",
                new DataProtectionSettings { KeyRingPath = keyRingConfigured ?? "" }.ResolveKeyRingPath(environment),
                new DataProtectionSettings().ResolveKeyRingPath(environment)),
            ("store",
                AntiphonDataPaths.ResolveStoreRoot(
                    environment, Environment.GetEnvironmentVariable("Store__Root"), keyRingConfigured),
                AntiphonDataPaths.ResolveStoreRoot(environment, null, null)),
            ("push key",
                string.IsNullOrWhiteSpace(pushConfigured) ? vapidDefault : pushConfigured,
                vapidDefault),
            ("operator token",
                OperatorTokenFile.ResolvePath(Environment.GetEnvironmentVariable("Operator__TokenPath")),
                OperatorTokenFile.DefaultPath()),
            ("instructions",
                AntiphonDataPaths.ResolveOrchestratorInstructionsPath(
                    environment,
                    Environment.GetEnvironmentVariable(ProductionRunnerGuard.OrchestratorInstructionsPathEnvVar)),
                AntiphonDataPaths.ResolveOrchestratorInstructionsPath(environment, null)),
        ];

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var temp = Path.GetFullPath(Path.GetTempPath());
        if (!temp.EndsWith(Path.DirectorySeparatorChar))
            temp += Path.DirectorySeparatorChar;
        var failures = new List<string>();
        foreach (var (name, path, userDefault) in resolved)
        {
            var full = Path.GetFullPath(path);
            var forbidden = Path.GetFullPath(userDefault);
            if (full.Equals(forbidden, comparison))
                failures.Add($"{name} {path} is the user path");
            var folder = Path.GetFullPath(Path.GetDirectoryName(forbidden)!);
            var prefix = folder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.Equals(folder, comparison) || full.StartsWith(prefix, comparison))
                failures.Add($"{name} {path} is inside {folder}");
            if (!Path.IsPathRooted(path) || !full.StartsWith(temp, comparison))
                failures.Add($"{name} {path} is outside {temp}");
        }

        failures.ShouldBeEmpty(string.Join("; ", failures));
    }
}
