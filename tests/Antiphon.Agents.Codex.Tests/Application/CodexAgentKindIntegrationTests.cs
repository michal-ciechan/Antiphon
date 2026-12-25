using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Codex boundary (docs/agent-kinds.md "Codex boundary"): the Codex integration composes exactly the
/// argv the launch composer and the dispatcher spelled out before the boundary, and the registry
/// gives every other kind the neutral default.
/// </summary>
[Category("Unit")]
public class CodexAgentKindIntegrationTests
{
    [Test]
    [Arguments(AgentModelLevel.Frontier)]
    [Arguments(AgentModelLevel.High)]
    [Arguments(AgentModelLevel.Medium)]
    [Arguments(AgentModelLevel.Low)]
    public void ComposeLaunch_is_the_effort_paste_burst_and_update_check_overrides(AgentModelLevel level)
    {
        var contribution = AgentKindIntegrations.Default.For(AgentKind.Codex).ComposeLaunch(new AgentKindLaunchContext(level));

        contribution.Args.ShouldBe(
        [
            "-c", "model_reasoning_effort=" + CodexLaunchArgs.ReasoningEffort(level),
            "-c", "disable_paste_burst=true",
            "-c", CodexLaunchArgs.DisableUpdateCheck,
        ]);
        contribution.OmitsSessionName.ShouldBeTrue();
        contribution.TakesComposedInstructions.ShouldBeTrue();
    }

    [Test]
    public void InstructionArgs_ride_developer_instructions_and_effort_and_key_name_are_codex_facts()
    {
        var codex = AgentKindIntegrations.Default.For(AgentKind.Codex);

        codex.InstructionArgs("line one\nline \"two\"").ShouldBe(["-c", "developer_instructions=line one\nline \"two\""]);
        codex.LaunchEffort(AgentModelLevel.Frontier).ShouldBe("xhigh");
        codex.RequiresProviderKeyName.ShouldBeTrue();
        codex.MergeStartupFailureReason("Process exited.", "Codex could not load the account.", 1)
            .ShouldBe(CodexAccountBootstrap.MergeFailureReason("Process exited.", "Codex could not load the account.", 1));
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.OpenCode)]
    [Arguments(AgentKind.Raw)]
    public void Other_kinds_get_the_neutral_default(AgentKind kind)
    {
        var neutral = AgentKindIntegrations.Default.For(kind);

        neutral.ShouldBeOfType<NeutralAgentKindIntegration>();
        neutral.Kind.ShouldBe(kind);
        neutral.ComposeLaunch(new AgentKindLaunchContext(AgentModelLevel.High)).ShouldBeSameAs(AgentKindLaunchContribution.None);
        neutral.InstructionArgs("x").ShouldBeNull();
        neutral.LaunchEffort(AgentModelLevel.High).ShouldBeNull();
        neutral.RequiresProviderKeyName.ShouldBeFalse();
    }

    [Test]
    public void Delivery_evidence_is_pointer_delivery_the_working_indicator_and_the_mcp_boot_clause()
    {
        var evidence = AgentKindIntegrations.Default.For(AgentKind.Codex).DeliveryEvidence;
        const string working = "\u2022 Working (12s \u2022 esc to interrupt)\n\u203a ";
        const string mcp = "Starting MCP server (1/2)\n\u203a ";
        const string body = "[ANTIPHON TASK abc] read the brief";

        evidence.UsesPointerDelivery.ShouldBeTrue();
        evidence.JudgesSubmitFromComposer.ShouldBeTrue();
        evidence.IsWorking(working).ShouldBeTrue();
        evidence.IsWorking(mcp).ShouldBeFalse();
        evidence.BootWedgeHint(mcp).ShouldBe("MCP boot line still visible");
        evidence.BootWedgeHint(working).ShouldBeNull();
        foreach (var screen in new[] { working, mcp, "\u203a " + body, "" })
        {
            evidence.PointerComposerIsComplete(screen, body).ShouldBe(CodexPointerComposerEvidence.IsComplete(screen, body));
            evidence.PointerComposerPrefixLength(screen, body).ShouldBe(CodexPointerComposerEvidence.MatchingPrefixLength(screen, body));
        }
    }

    [Test]
    public void Usage_panel_cleaning_and_reading_are_the_codex_rules()
    {
        var codex = AgentKindIntegrations.Default.For(AgentKind.Codex);
        const string raw = "Weekly\u001b[3Climit:\u001b[1C3% left (resets 22:13 on 24 Aug)";

        var stripped = codex.CleanUsageScreen(raw);
        stripped.ShouldBe(CodexOutputText.Clean(raw));
        var panel = codex.ReadUsagePanel(stripped).ShouldNotBeNull();
        panel.Percent.ShouldBe(3);
        panel.PercentIsRemaining.ShouldBeTrue();
        panel.PlanLabel.ShouldBeNull();
        panel.ResetsAtRaw.ShouldBe("22:13 on 24 Aug");
        codex.ReadUsagePanel("no usage here").ShouldBeNull();
    }

    [Test]
    public void Cli_version_display_and_endpoint_projection_are_codex_facts()
    {
        var codex = AgentKindIntegrations.Default.For(AgentKind.Codex);
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        Antiphon.SessionRunner.Contracts.RunnerCodexCliVersionDto?[] samples =
        [
            null,
            new("0.170.0", now.AddMinutes(-30), null, null),
            new("0.170.0", now.AddMinutes(-1), "stderr_output", null),
            new(null, now, "weird", null),
            new("0.170.0", now.AddMinutes(5), null, null),
        ];
        foreach (var sample in samples)
        {
            codex.CliVersionDisplayError(sample, now).ShouldBe(CodexCliObservation.DisplayError(sample, now));
            codex.CliVersionDisplayStale(sample, now).ShouldBe(CodexCliObservation.DisplayStale(sample, now));
        }

        var projected = codex.ProjectProviderEndpoint("https://llm.example.test", "{{key:K}}").ShouldNotBeNull();
        projected.Env.Keys.ShouldBe([ProviderEndpointProjection.CodexKeyVariable]);
        projected.Args.Count.ShouldBe(10);
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.OpenCode)]
    [Arguments(AgentKind.Raw)]
    public void Other_kinds_have_no_delivery_usage_cli_or_endpoint_members(AgentKind kind)
    {
        var neutral = AgentKindIntegrations.Default.For(kind);

        neutral.ProjectProviderEndpoint("https://llm.example.test", null).ShouldBeNull();
        neutral.DeliveryEvidence.ShouldBeSameAs(NeutralDeliveryEvidence.Instance);
        neutral.DeliveryEvidence.UsesPointerDelivery.ShouldBeFalse();
        neutral.DeliveryEvidence.JudgesSubmitFromComposer.ShouldBeFalse();
        neutral.DeliveryEvidence.IsWorking("\u2022 Working (1s \u2022 esc to interrupt)").ShouldBeFalse();
        neutral.DeliveryEvidence.BootWedgeHint("Starting MCP server").ShouldBeNull();
        neutral.CleanUsageScreen("a\u001b[1mb\u001b[0m").ShouldBe(AnsiStripper.Clean("a\u001b[1mb\u001b[0m"));
        neutral.CleanUsageScreen(null).ShouldBe(string.Empty);
        neutral.ReadUsagePanel("Weekly limit: 3% left").ShouldBeNull();
        neutral.CliVersionDisplayError(new("0.170.0", null, "timeout", null), DateTimeOffset.UnixEpoch).ShouldBeNull();
        neutral.CliVersionDisplayStale(new("0.170.0", DateTimeOffset.UnixEpoch, null, null), DateTimeOffset.UtcNow).ShouldBeNull();
    }

    [Test]
    public void Runner_sign_in_credential_custody_transcript_and_version_line_are_codex_facts()
    {
        var codex = AgentKindIntegrations.Default.For(AgentKind.Codex);
        var entry = new Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry { ChildCodexHome = "/state/codex-x" };

        // E: the probe asks the runner about "codex", follows the entry's switch, and refuses with
        // the CARD-0660 D-9 409 that names the runner's Codex home and the device-login remedy.
        codex.RunnerAuthProvider.ShouldBe("codex");
        codex.RunnerAuthProbeEnabled(entry).ShouldBeTrue();
        codex.RunnerAuthProbeEnabled(new() { CodexAuthProbeEnabled = false }).ShouldBeFalse();
        var refusal = codex.RunnerSignInRequired(entry, "server2").ShouldNotBeNull();
        refusal.StatusCode.ShouldBe(409);
        refusal.Code.ShouldBe("provider_sign_in_required");
        refusal.Message.ShouldBe(ProviderSignInRequiredExceptionMessage("/state/codex-x", "server2"));
        refusal.Extensions.ShouldNotBeNull()["remedy"].ShouldBe("codex login --device-auth");
        refusal.CodexHome.ShouldBe("/state/codex-x");

        // E: the same three refused names and the runner's own CODEX_HOME.
        codex.RunnerRefusedCredentialEnvNames.ShouldBe(["OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN"]);
        codex.RunnerHome(entry).ShouldBe(new AgentKindRunnerHome("CODEX_HOME", "/state/codex-x"));

        // G and I.
        codex.TranscriptFormat.ShouldBe(Antiphon.SessionRunner.Contracts.TranscriptFormats.Codex);
        var line = codex.RunnerVersionLine.ShouldNotBeNull();
        line.DisplayName.ShouldBe("Codex");
        line.Pattern.ToString().ShouldBe(
            @"^codex(?:-cli)?(?:\s+version)?\s+v?(?<version>[0-9]+(?:\.[0-9]+){1,3}(?:[-+][0-9A-Za-z.-]+)?)$");
        line.Pattern.Options.ShouldBe(
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        line.Pattern.Match("codex-cli 0.147.0").Groups["version"].Value.ShouldBe("0.147.0");
        line.Pattern.Match("Codex version v1.2.3-beta.1").Groups["version"].Value.ShouldBe("1.2.3-beta.1");
        line.Pattern.IsMatch("claude 1.2.3").ShouldBeFalse();
    }

    private static string ProviderSignInRequiredExceptionMessage(string codexHome, string runnerId) =>
        "Codex is not signed in on runner '" + runnerId + "' (CODEX_HOME=" + codexHome
        + "). An operator must run `codex login --device-auth` inside that runner as its session user, "
        + "pick another agentKind, or re-send with allowUnauthenticatedProvider=true to queue anyway.";

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.OpenCode)]
    [Arguments(AgentKind.Raw)]
    public void Other_kinds_have_no_runner_sign_in_custody_transcript_or_version_line(AgentKind kind)
    {
        var neutral = AgentKindIntegrations.Default.For(kind);
        var entry = new Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry();

        neutral.RunnerAuthProvider.ShouldBeNull();
        neutral.RunnerAuthProbeEnabled(entry).ShouldBeFalse();
        neutral.RunnerSignInRequired(entry, "server2").ShouldBeNull();
        neutral.RunnerRefusedCredentialEnvNames.ShouldBeEmpty();
        neutral.RunnerHome(entry).ShouldBeNull();
        neutral.TranscriptFormat.ShouldBeNull();
        neutral.RunnerVersionLine.ShouldBeNull();
    }

    [Test]
    public void The_launch_only_default_creates_no_adapter_and_the_runner_form_is_what_the_factory_falls_back_to()
    {
        AgentKindIntegrations.Default.For(AgentKind.Codex).ShouldBeOfType<CodexAgentKindIntegration>();
        // Slice 13b: the runner form is registered into AgentKindIntegrations.RunnerDefault (the
        // assembly's CodexAgentKindTestRegistration module initializer, as the server's composition does).
        AgentKindIntegrations.RunnerDefault.For(AgentKind.Codex).ShouldBeOfType<CodexRunnerAgentKindIntegration>();
        // Registration is idempotent for the same kinds and refuses a different set.
        CodexAgentKindRegistration.RegisterDefaults();
        AgentKindIntegrations.Default.For(AgentKind.Codex).ShouldBeOfType<CodexAgentKindIntegration>();
        Should.Throw<InvalidOperationException>(() => AgentKindIntegrations.RegisterDefaults([], []));
        Should.Throw<InvalidOperationException>(() =>
            new AgentKindIntegrations([new CodexAgentKindIntegration(), new CodexRunnerAgentKindIntegration()]));
    }

    [Test]
    public void Registering_the_same_kinds_with_different_instances_is_refused_and_keeps_the_first_registration()
    {
        // Slice 17b: idempotence compares the instance per kind, not only the kind set. The module initializer has
        // already registered the shared static instances (CodexAgentKindRegistration).
        CodexAgentKindRegistration.RegisterDefaults();
        var registeredLaunch = AgentKindIntegrations.Default.For(AgentKind.Codex);
        var registeredRunner = AgentKindIntegrations.RunnerDefault.For(AgentKind.Codex);

        var launch = Should.Throw<InvalidOperationException>(() =>
            AgentKindIntegrations.RegisterDefaults([new CodexAgentKindIntegration()], [registeredRunner]));
        launch.Message.ShouldContain("different integration instance");
        var runner = Should.Throw<InvalidOperationException>(() =>
            AgentKindIntegrations.RegisterDefaults([registeredLaunch], [new CodexRunnerAgentKindIntegration()]));
        runner.Message.ShouldContain("different integration instance");

        // The same instances stay a no-op, and the first registration still answers.
        AgentKindIntegrations.RegisterDefaults([registeredLaunch], [registeredRunner]);
        AgentKindIntegrations.Default.For(AgentKind.Codex).ShouldBeSameAs(registeredLaunch);
        AgentKindIntegrations.RunnerDefault.For(AgentKind.Codex).ShouldBeSameAs(registeredRunner);
    }
}
