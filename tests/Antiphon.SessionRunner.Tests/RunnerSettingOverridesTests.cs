using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #264 slice 3: the runner's side of database setting overrides through the real <see cref="PhoneHomeCommandDispatcher"/>. A push
/// replaces the whole set; the herdr protocol keys apply at once through the options monitor, other keys wait for a restart; secrets and
/// the keys that would cut the runner off from the server are refused; the set is kept on disk, so a restarted runner starts with it.
/// </summary>
[Category("Unit")]
public sealed class RunnerSettingOverridesTests
{
    [Test]
    public async Task A_push_applies_herdr_keys_live_refuses_secrets_and_bootstrap_keys_and_names_what_waits_for_a_restart(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var (configuration, source) = Configuration(scratch.Path);
        var monitor = Monitor(configuration);
        monitor.CurrentValue.AllowUnverifiedProtocol.ShouldBeTrue("appsettings say true");
        var dispatcher = Dispatcher(scratch.Path, source);
        (dispatcher.Capabilities().Features ?? []).ShouldContain(RunnerCapabilityFeatures.SettingOverridesV1);

        var result = Read(await dispatcher.DispatchAsync(Push(new Dictionary<string, string>
        {
            ["SessionRunner:Herdr:AllowUnverifiedProtocol"] = "false",
            ["SessionRunner:Herdr:MinProtocol"] = "22",
            ["SessionRunner:MaxSessions"] = "3",
            ["SessionRunner:Herdr:ApiToken"] = "x",
            ["PhoneHome:ServerUrl"] = "https://elsewhere.example",
        }, "d1"), ct));

        result.Digest.ShouldBe("d1");
        result.Applied.ShouldBe(["SessionRunner:Herdr:AllowUnverifiedProtocol", "SessionRunner:Herdr:MinProtocol", "SessionRunner:MaxSessions"]);
        result.Refused.Select(r => r.Key).ShouldBe(["SessionRunner:Herdr:ApiToken", "PhoneHome:ServerUrl"]);
        result.Refused[0].Refusal.ShouldContain("secret");
        result.PendingRestart.ShouldBe(["SessionRunner:MaxSessions"], "the herdr protocol keys are read live; the rest at start");
        (monitor.CurrentValue.AllowUnverifiedProtocol, monitor.CurrentValue.MinProtocol).ShouldBe((false, 22), "the options monitor sees the push at once");
        configuration["PhoneHome:ServerUrl"].ShouldBe("https://antiphon.example", "a refused key keeps its configured value");
        configuration["SessionRunner:Herdr:ApiToken"].ShouldBeNull();

        // The whole set is replaced: a push without a key clears it, back to the configured value.
        var cleared = Read(await dispatcher.DispatchAsync(Push(new Dictionary<string, string> { ["SessionRunner:MaxSessions"] = "3" }, "d2"), ct));
        cleared.Applied.ShouldBe(["SessionRunner:MaxSessions"]);
        monitor.CurrentValue.AllowUnverifiedProtocol.ShouldBeTrue();
        monitor.CurrentValue.MinProtocol.ShouldBe(20);
    }

    [Test]
    public async Task A_restarted_runner_starts_with_the_last_set_and_nothing_waits_for_a_restart_any_more(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var (_, source) = Configuration(scratch.Path);
        await Dispatcher(scratch.Path, source).DispatchAsync(Push(new Dictionary<string, string>
        {
            ["SessionRunner:MaxSessions"] = "3", ["SessionRunner:Herdr:MinProtocol"] = "22",
        }, "d1"), ct);
        File.Exists(Path.Combine(scratch.Path, RunnerSettingOverridesSource.FileName)).ShouldBeTrue("kept beside the store id");

        var (restarted, again) = Configuration(scratch.Path);
        (restarted["SessionRunner:MaxSessions"], Monitor(restarted).CurrentValue.MinProtocol).ShouldBe(("3", 22));
        again.Provider.Digest.ShouldBe("d1");
        var same = Read(await Dispatcher(scratch.Path, again).DispatchAsync(Push(new Dictionary<string, string>
        {
            ["SessionRunner:MaxSessions"] = "3", ["SessionRunner:Herdr:MinProtocol"] = "22",
        }, "d1"), ct));
        same.PendingRestart.ShouldBeEmpty("the runner started with this set");
    }

    [Test]
    public async Task Overrides_turned_off_advertise_nothing_read_no_file_and_refuse_the_operation(CancellationToken ct)
    {
        using var scratch = new Scratch();
        File.WriteAllText(Path.Combine(scratch.Path, RunnerSettingOverridesSource.FileName),
            """{"digest":"d0","values":{"SessionRunner:MaxSessions":"9"}}""");
        var (configuration, source) = Configuration(scratch.Path, enabled: false);
        configuration["SessionRunner:MaxSessions"].ShouldBeNull("the file is not read while overrides are off");
        var dispatcher = Dispatcher(scratch.Path, source);
        (dispatcher.Capabilities().Features ?? []).ShouldNotContain(RunnerCapabilityFeatures.SettingOverridesV1);
        var reply = await dispatcher.DispatchAsync(Push(new Dictionary<string, string>(), "d1"), ct);
        (reply.Kind, reply.StatusCode, reply.ErrorCode).ShouldBe((PhoneHomeFrameKind.Error, 501, PhoneHomeProblemTypes.UnsupportedOperation));
        (await Dispatcher(scratch.Path, null).DispatchAsync(Push(new Dictionary<string, string>(), "d1"), ct)).StatusCode.ShouldBe(501);
    }

    [Test]
    public void An_unreadable_file_is_an_empty_set_and_stored_refused_keys_are_dropped()
    {
        using var scratch = new Scratch();
        var file = Path.Combine(scratch.Path, RunnerSettingOverridesSource.FileName);
        File.WriteAllText(file, "{not json");
        Configuration(scratch.Path).Configuration["SessionRunner:MaxSessions"].ShouldBeNull();

        File.WriteAllText(file, """{"digest":"d0","values":{"PhoneHome:ServerUrl":"https://elsewhere.example","SessionRunner:MaxSessions":"4"}}""");
        var (configuration, _) = Configuration(scratch.Path);
        (configuration["PhoneHome:ServerUrl"], configuration["SessionRunner:MaxSessions"]).ShouldBe(("https://antiphon.example", "4"));
    }

    [Test]
    public void The_runner_rules_refuse_secrets_bootstrap_keys_and_malformed_keys_and_know_the_live_keys()
    {
        SettingOverrideRules.RunnerRefusal("SessionRunner:Herdr:AllowUnverifiedProtocol").ShouldBeNull();
        SettingOverrideRules.RunnerRefusal("SessionRunner:MaxTokens").ShouldBeNull("MaxTokens is not a secret");
        SettingOverrideRules.RunnerRefusal("Grok:ApiKey")!.ShouldContain("secret");
        SettingOverrideRules.RunnerRefusal("PhoneHome:Token")!.ShouldContain("secret");
        SettingOverrideRules.RunnerRefusal("PhoneHome:ServerUrl")!.ShouldContain("cut the runner off");
        SettingOverrideRules.RunnerRefusal("Kestrel:Endpoints:Http:Url")!.ShouldContain("cut the runner off");
        SettingOverrideRules.RunnerRefusal("SessionRunner:BuildSlotsOnly")!.ShouldContain("cut the runner off");
        SettingOverrideRules.RunnerRefusal("SessionRunner:BuildSlotsOnlyLimit").ShouldBeNull("whole segments only");
        SettingOverrideRules.RunnerRefusal("Section::Key").ShouldBe("not a configuration key");
        SettingOverrideRules.IsRunnerLive("sessionrunner:herdr:minprotocol").ShouldBeTrue();
        SettingOverrideRules.IsRunnerLive("SessionRunner:Herdr:SocketPath").ShouldBeFalse();
    }

    private static (IConfigurationRoot Configuration, RunnerSettingOverridesSource Source) Configuration(string state, bool enabled = true)
    {
        var manager = new ConfigurationManager();
        manager.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PhoneHome:ServerUrl"] = "https://antiphon.example",
            ["PhoneHome:StoreIdPath"] = Path.Combine(state, "runner-store-id"),
            ["Settings:DatabaseOverrides:Enabled"] = enabled ? "true" : "false",
            ["SessionRunner:Herdr:AllowUnverifiedProtocol"] = "true",
            ["SessionRunner:Herdr:MinProtocol"] = "20",
        });
        var source = RunnerSettingOverridesSource.AddTo(manager);
        source.Path.ShouldBe(Path.Combine(state, RunnerSettingOverridesSource.FileName));
        return (manager, source);
    }

    private static IOptionsMonitor<HerdrSettings> Monitor(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.Configure<HerdrSettings>(configuration.GetSection("SessionRunner:Herdr"));
        return services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<HerdrSettings>>();
    }

    private static PhoneHomeCommandDispatcher Dispatcher(string scratch, RunnerSettingOverridesSource? source) =>
        new(new C0824StoreRuntime(Guid.NewGuid()), new PhoneHomeSettings
        {
            Enabled = true, AllowedCwd = scratch.Replace('\\', '/'), Capacity = 2,
            CapacityStatePath = Path.Combine(scratch, "capacity"), StoreIdPath = Path.Combine(scratch, "runner-store-id"),
        }, settingOverrides: source);

    private static PhoneHomeFrame Push(Dictionary<string, string> values, string digest) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.ApplySettings,
            JsonSerializer.SerializeToElement(new PhoneHomeApplySettingsRequest(values, digest), PhoneHomeFraming.Json));

    private static PhoneHomeApplySettingsResult Read(PhoneHomeFrame frame)
    {
        frame.Kind.ShouldBe(PhoneHomeFrameKind.Result, frame.ErrorDetail);
        return frame.Payload!.Value.Deserialize<PhoneHomeApplySettingsResult>(PhoneHomeFraming.Json)!;
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "runner-setting-overrides-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
