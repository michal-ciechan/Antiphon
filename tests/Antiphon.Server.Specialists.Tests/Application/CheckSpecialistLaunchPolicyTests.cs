using System.Text.Json.Nodes;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class CheckSpecialistLaunchPolicyTests
{
    [Test]
    public void C2918_all_specialists_render_for_the_seat_on_either_server()
    {
        SpecialistSpec[] specialists =
        [
            CheckInterpreterProvisioner.Spec(new()), DiagnoseProvisioner.Spec(new()),
            OutputDistillerProvisioner.Spec(new()),
        ];
        foreach (var spec in specialists)
        {
            var windows = spec with { WorkingDirectory = @"C:\agents\seat" };
            var unc = spec with { WorkingDirectory = @"\\desktop\agents\seat" };
            var linux = spec with { WorkingDirectory = "/work/agents/seat" };
            var original = $$"""
                {
                  "hooks": {
                    "PreToolUse": [
                      {
                        "matcher": "*",
                        "hooks": [
                          {
                            "type": "command",
                            "command": "powershell -NoProfile -Command \"[Console]::Error.WriteLine('{{spec.DenyHookStderr}}'); exit 2\""
                          }
                        ]
                      }
                    ]
                  }
                }
                """;
            windows.DenyAllToolsSettingsJson.ShouldBe(original);
            unc.DenyAllToolsSettingsJson.ShouldBe(original);
            var command = Command(linux.DenyAllToolsSettingsJson);
            command.ShouldStartWith("printf ");
            command.ShouldContain(spec.DenyHookStderr);
            command.ShouldEndWith("exit 2");
        }
    }

    [Test]
    public void C2918_check_pins_the_runner_and_denies_even_without_a_working_hook()
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        var launch = CheckSpecialistLaunchPolicy.Apply(Launch(spec), spec, SessionBackend.PtyHost);
        launch.RequiredPlatform.ShouldBe(OperatingSystem.IsWindows() ? "windows" : "linux");
        launch.Args.ShouldContain("--disallowedTools=*");
        var project = File.ReadAllText(Path.Combine(scratch.Path, SpecialistSpec.DenyHookRelativePath));
        var path = launch.Args[^1];
        var armed = JsonNode.Parse(File.ReadAllText(path))!;
        Command(armed.ToJsonString()).ShouldBe(Command(project));
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeTrue();
        var other = spec with { WorkingDirectory = OperatingSystem.IsWindows() ? "/seat" : @"D:\seat" };
        armed["hooks"] = JsonNode.Parse(other.DenyAllToolsSettingsJson)!["hooks"]!.DeepClone();
        File.WriteAllText(path, armed.ToJsonString());
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeFalse();
        Should.Throw<ConflictException>(() => CheckSpecialistLaunchPolicy.Apply(
            Launch(spec) with { RequiredPlatform = launch.RequiredPlatform == "windows" ? "linux" : "windows" },
            spec, SessionBackend.PtyHost));
    }

    private static string Command(string settings) =>
        JsonNode.Parse(settings)!["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();

    [Test]
    [Arguments("check-tool-policy-v1.json")]
    [Arguments("check-no-mcp-v1.json")]
    public void Card0415_V08_changed_owned_policy_file_invalidates_arming(string file)
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        CheckSpecialistLaunchPolicy.Apply(Launch(spec), spec, SessionBackend.PtyHost);
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeTrue();
        var path = Path.Combine(scratch.Path, ".antiphon", file);
        File.WriteAllText(path, "{}");
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeFalse();
        CheckSpecialistLaunchPolicy.Apply(Launch(spec), spec, SessionBackend.PtyHost);
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeTrue();
    }

    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "antiphon-c415-launch", Guid.NewGuid().ToString("N"));
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, true);
        }
    }

    private static AgentLaunchSpec Launch(SpecialistSpec spec, params string[] extra) => new(
        "synthetic-claude", AgentKind.ClaudeCode, "claude", ["--append-system-prompt", spec.Contract, ..extra],
        new Dictionary<string, string> { ["CLAUDE_CODE_SIMPLE"] = "0", ["CLAUDE_CODE_SAFE_MODE"] = "false" },
        spec.WorkingDirectory, 120, 30);

    [Test]
    public void C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt()
    {
        // CARD-2402 S0: --setting-sources "" hides the operator's accepted bypass setting, so the
        // armed check file carries it; a file without the key is not armed.
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        var protectedLaunch = CheckSpecialistLaunchPolicy.Apply(Launch(spec), spec, SessionBackend.PtyHost);
        var path = protectedLaunch.Args[^1];
        var settings = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        settings["skipDangerousModePermissionPrompt"]!.GetValue<bool>().ShouldBeTrue();

        settings.Remove("skipDangerousModePermissionPrompt").ShouldBeTrue();
        File.WriteAllText(path, settings.ToJsonString());
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeFalse();

        CheckSpecialistLaunchPolicy.Apply(Launch(spec), spec, SessionBackend.PtyHost);
        CheckSpecialistLaunchPolicy.IsArmed(scratch.Path).ShouldBeTrue();

        // The deny-all hook document is the policy fingerprint input; it gains no key.
        SpecialistSpec.BuildDenyAllToolsSettingsJson(CheckInterpretation.DenyHookStderr, scratch.Path)
            .ShouldNotContain("skipDangerousModePermissionPrompt");
        CheckInterpretation.DenyAllToolsSettingsJson(scratch.Path).ShouldNotContain("skipDangerousModePermissionPrompt");
        spec.DenyAllToolsSettingsJson.ShouldNotContain("skipDangerousModePermissionPrompt");
    }

    [Test]
    public void Card0415_V05_launch_rearms_explicit_hooks_without_claiming_certification()
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        var launch = Launch(spec, "--resume", "synthetic-native-session");
        var protectedLaunch = CheckSpecialistLaunchPolicy.Apply(launch, spec, SessionBackend.PtyHost);
        protectedLaunch.Args.Take(launch.Args.Count).ShouldBe(launch.Args);
        protectedLaunch.Args[^2].ShouldBe("--settings");
        var path = protectedLaunch.Args[^1];
        Path.GetFullPath(path).ShouldStartWith(Path.GetFullPath(scratch.Path) + Path.DirectorySeparatorChar);
        var settings = JsonNode.Parse(File.ReadAllText(path))!;
        settings["disableAllHooks"]!.GetValue<bool>().ShouldBeFalse();
        settings["remoteControlAtStartup"]!.GetValue<bool>().ShouldBeFalse();
        settings["hooks"]!["PreToolUse"]![0]!["matcher"]!.GetValue<string>().ShouldBe("*");
        settings["hooks"]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>().ShouldContain("exit 2");
        File.WriteAllText(path, "{\"disableAllHooks\":true}");
        CheckSpecialistLaunchPolicy.Apply(launch, spec, SessionBackend.PtyHost);
        JsonNode.Parse(File.ReadAllText(path))!["disableAllHooks"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Test]
    [Arguments("--bare")]
    [Arguments("--safe")]
    [Arguments("--settings=foreign.json")]
    [Arguments("--setting-sources")]
    [Arguments("--system-prompt")]
    [Arguments("--append-system-prompt-file")]
    [Arguments("--system-prompt-snapshot=on")]
    [Arguments("--agent")]
    [Arguments("--mcp-config")]
    [Arguments("--plugin-dir")]
    [Arguments("--tools")]
    public void Card0415_V05_inherited_policy_overrides_refuse_launch(string arg)
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        Should.Throw<ConflictException>(() => CheckSpecialistLaunchPolicy.Apply(Launch(spec, arg), spec, SessionBackend.PtyHost));
    }

    [Test]
    [Arguments("CLAUDE_CODE_SIMPLE")]
    [Arguments("CLAUDE_CODE_SAFE_MODE")]
    public void Card0415_V05_hook_disabling_environment_refuses_launch(string name)
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        var launch = Launch(spec) with { Env = new Dictionary<string, string> { [name] = "1" } };
        Should.Throw<ConflictException>(() => CheckSpecialistLaunchPolicy.Apply(launch, spec, SessionBackend.PtyHost));
    }

    [Test]
    [Arguments(AgentKind.Codex, SessionBackend.PtyHost)]
    [Arguments(AgentKind.ClaudeCode, SessionBackend.Herdr)]
    [Arguments(AgentKind.Grok, SessionBackend.PtyHost)]
    public void Card0415_V05_uncertified_provider_or_backend_refuses_launch(AgentKind kind, SessionBackend backend)
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        Should.Throw<ConflictException>(() => CheckSpecialistLaunchPolicy.Apply(Launch(spec) with { Kind = kind }, spec, backend));
    }

    [Test]
    public void Card0415_V05_missing_current_contract_refuses_launch()
    {
        using var scratch = new TempWorkspace();
        var spec = CheckInterpreterProvisioner.Spec(new()) with { WorkingDirectory = scratch.Path };
        Should.Throw<ConflictException>(() => CheckSpecialistLaunchPolicy.Apply(Launch(spec) with { Args = [] }, spec, SessionBackend.PtyHost));
    }
}
