using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class PolicyRefreshContractTests
{
    [Test]
    public void default_instruction_files_are_the_plan_list()
    {
        var settings = new PolicyRefreshSettings();
        settings.IdleMinutes.ShouldBe(2);
        settings.CooldownMinutes.ShouldBe(30);
        settings.Enabled.ShouldBeTrue();
        settings.InstructionFiles.ShouldBe(PolicyRefreshSettings.DefaultInstructionFiles);
    }

    [Test]
    public void validator_rejects_idle_below_one_and_cooldown_below_five()
    {
        var validator = new SupervisionSettingsValidator();

        var result = validator.Validate(null, new SupervisionSettings
        {
            PolicyRefresh = new PolicyRefreshSettings { IdleMinutes = 0, CooldownMinutes = 4 },
        });

        result.Failed.ShouldBeTrue();
        result.Failures.ShouldContain(f => f.Contains("IdleMinutes"));
        result.Failures.ShouldContain(f => f.Contains("CooldownMinutes"));
    }

    [Test]
    public void validator_rejects_absolute_paths_and_parent_segments()
    {
        var validator = new SupervisionSettingsValidator();

        var result = validator.Validate(null, new SupervisionSettings
        {
            PolicyRefresh = new PolicyRefreshSettings
            {
                // CARD-0681: an absolute path in the host's own form; off Windows a drive-letter path is a relative name.
                InstructionFiles = ["AGENTS.md", OperatingSystem.IsWindows() ? "C:\\Windows\\win.ini" : "/etc/hosts", "docs/../secrets.md"],
            },
        });

        result.Failed.ShouldBeTrue();
        result.Failures.ShouldContain(f => f.Contains("relative"));
        result.Failures.ShouldContain(f => f.Contains(".."));
    }

    [Test]
    public void validator_accepts_the_shipped_defaults()
    {
        var validator = new SupervisionSettingsValidator();

        validator.Validate(null, new SupervisionSettings()).Succeeded.ShouldBeTrue();
    }

    [Test]
    public void json_round_trips_camel_case_and_enum_names()
    {
        var drift = new PolicyDrift(
            ["orchestrator"],
            ["AGENTS.md"],
            PolicyRefreshMode.Notify,
            new DateTime(2026, 9, 3, 18, 0, 0, DateTimeKind.Utc));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        options.Converters.Add(new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));

        var json = JsonSerializer.Serialize(drift, options);
        json.ShouldContain("\"bundles\":[\"orchestrator\"]");
        json.ShouldContain("\"files\":[\"AGENTS.md\"]");
        json.ShouldContain("\"mode\":\"Notify\"");

        var back = JsonSerializer.Deserialize<PolicyDrift>(json, options);
        back!.Bundles.ShouldBe(["orchestrator"]);
        back.Files.ShouldBe(["AGENTS.md"]);
        back.Mode.ShouldBe(PolicyRefreshMode.Notify);
        back.LastRefreshedAt.ShouldBe(drift.LastRefreshedAt);
    }

    [Test]
    public void an_update_that_omits_policyRefreshMode_leaves_it_alone()
    {
        new UpdateAgentRequest("A", "C:\\tmp", null, null, AgentAssignmentPolicy.AutoPick)
            .PolicyRefreshMode.ShouldBeNull();
    }
}
