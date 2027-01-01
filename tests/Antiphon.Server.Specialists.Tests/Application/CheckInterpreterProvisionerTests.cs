using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0047 slice 4B — the standing check interpreter exists, is supervised, and carries a
/// contract that lives in code.
///
/// <para>Supervision itself is NOT re-tested here: the AlwaysOn machinery already owns it and has
/// its own suite. What is tested is the handful of row properties the rest of the design leans on —
/// <c>AlwaysOn</c> (so the supervisor adopts it), <c>IsPoolDelegate = false</c> (so the pool janitor
/// can never retire it out from under the feature), its own working directory (so it gets its own
/// Claude transcript root, which is the CARD-0006 hazard removed by construction), and the contract
/// being reconciled from the constant rather than trusted from the row.</para>
///
/// <para>Every test uses its own slug, its own scratch directory, and its own in-memory agent store
/// (CARD-1729 Phase 9; the EF store has its own Postgres test): the standing-seat fallback cannot
/// adopt another Check owner, and <see cref="Agent.Slug"/> remains unique.</para>
/// </summary>
[Category("Unit")]
public class CheckInterpreterProvisionerTests
{
    [Test]
    public async Task the_first_call_creates_the_specialist_with_the_shape_the_design_depends_on()
    {
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);

        var created = await EnsureAsync(settings, scratch);

        created.ShouldNotBeNull();
        var agent = await ReloadAsync(scratch, created.Id);
        agent.Slug.ShouldBe(settings.CheckInterpreterAgentSlug);
        agent.Name.ShouldBe(settings.CheckInterpreterAgentSlug);
        agent.AlwaysOn.ShouldBeTrue(
            "the existing supervisor sweep is what restarts it — no new supervision code is written");
        agent.IsPoolDelegate.ShouldBeFalse("the pool janitor filters on this before retiring anything");
        agent.ModelLevel.ShouldBe(
            AgentModelLevel.Low, "reading a bundle and picking one of five words is haiku work");
        agent.RemoteControlEnabled.ShouldBeFalse();
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.WorkingDirectory.ShouldBe(scratch.Path, "its own cwd is its own transcript root (CARD-0006)");
        agent.SystemPromptAppend.ShouldBe(CheckInterpretation.Contract);
        agent.PersistentSessionId.ShouldBeNull("nothing was started — no control service is wired here");
    }

    [Test]
    public async Task the_deny_all_tool_hook_is_written_into_its_scratch_directory()
    {
        // The contract SAYS use no tools; this is what refuses one. Wider than the orchestrator's
        // edit-only hook on purpose — the specialist reads a bundle it was handed and needs nothing.
        await using var scratch = await TempWorkspace.CreateAsync();

        await EnsureAsync(SettingsFor(scratch.Path), scratch);

        var hookPath = Path.Combine(scratch.Path, ".claude", "settings.json");
        File.Exists(hookPath).ShouldBeTrue();
        var content = await File.ReadAllTextAsync(hookPath);
        content.ShouldBe(CheckInterpretation.DenyAllToolsSettingsJson(scratch.Path));
        content.ShouldContain("\"PreToolUse\"");
        content.ShouldContain(
            "\"matcher\": \"*\"",
            customMessage: "a matcher naming specific tools would leave every other tool allowed");
        content.ShouldContain("exit 2", customMessage: "exit 2 is what feeds the refusal back to the model");
    }

    [Test]
    public async Task a_second_call_changes_nothing()
    {
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);

        var first = await EnsureAsync(settings, scratch);
        first.ShouldNotBeNull();
        var stampAfterCreate = (await ReloadAsync(scratch, first.Id)).UpdatedAt;

        var second = await EnsureAsync(settings, scratch);

        second.ShouldNotBeNull();
        second.Id.ShouldBe(first.Id, "found by slug, not created again");
        (await ReloadAsync(scratch, first.Id)).UpdatedAt.ShouldBe(stampAfterCreate, "and not written to either");
        scratch.Store.Agents.Snapshot().Count(a => a.Slug == settings.CheckInterpreterAgentSlug).ShouldBe(1);
    }

    [Test]
    public async Task deleting_the_agent_is_recoverable_the_next_call_recreates_it()
    {
        // Deleting the specialist must not be a permanent loss of the feature: the check that finds
        // it gone degrades to a digest, and the one after that has a warm agent again.
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);
        var first = await EnsureAsync(settings, scratch);
        first.ShouldNotBeNull();

        scratch.Store.Agents.Delete(first.Id).ShouldBeTrue();

        var recreated = await EnsureAsync(settings, scratch);

        recreated.ShouldNotBeNull();
        recreated.Id.ShouldNotBe(first.Id, "a new row");
        recreated.SystemPromptAppend.ShouldBe(CheckInterpretation.Contract);
        recreated.AlwaysOn.ShouldBeTrue();
    }

    [Test]
    public async Task a_hand_edited_contract_is_reconciled_back_to_the_constant()
    {
        // The code is the source of truth and the row is its projection: edit the constant in a PR
        // and the live agent updates itself; edit the row in the UI and it does not stick.
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);
        var agent = await EnsureAsync(settings, scratch);
        agent.ShouldNotBeNull();

        scratch.Store.Agents.Edit(agent.Id,
            row => row.SystemPromptAppend = "You are a helpful assistant. Feel free to investigate.");

        await EnsureAsync(settings, scratch);

        var reconciled = await ReloadAsync(scratch, agent.Id);
        reconciled.SystemPromptAppend.ShouldBe(CheckInterpretation.Contract);
        reconciled.SystemPromptAppend!.ShouldContain("NEVER say the **checked** task is complete");
        reconciled.SystemPromptAppend!.ShouldContain($"contract v{CheckInterpretation.ContractVersion}");
        reconciled.SystemPromptAppend!.ShouldContain("contract v5");
        reconciled.SystemPromptAppend!.ShouldContain("task-owned");
        reconciled.SystemPromptAppend!.ShouldContain("shared-checkout disclaimer");
    }

    [Test]
    public async Task a_workspace_that_was_cleaned_up_is_healed_on_the_next_call()
    {
        // Temp paths get swept and directories get deleted by hand. A specialist that silently
        // regained tool access because its hook file vanished is the one failure prose cannot cover.
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);
        await EnsureAsync(settings, scratch);
        Directory.Delete(Path.Combine(scratch.Path, ".claude"), recursive: true);

        await EnsureAsync(settings, scratch);

        File.Exists(Path.Combine(scratch.Path, ".claude", "settings.json")).ShouldBeTrue();
    }

    [Test]
    public async Task the_feature_switch_provisions_nothing_at_all()
    {
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);
        settings.CheckInterpreterEnabled = false;

        (await EnsureAsync(settings, scratch)).ShouldBeNull();

        scratch.Store.Agents.Any(a => a.Slug == settings.CheckInterpreterAgentSlug).ShouldBeFalse();
        Directory.Exists(Path.Combine(scratch.Path, ".claude")).ShouldBeFalse("not even the hook file");
    }

    [Test]
    public async Task the_specialists_working_directory_is_seeded_as_trusted_in_claude_json()
    {
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);

        var created = await EnsureAsync(settings, scratch);

        created.ShouldNotBeNull();
        ClaudeProjectTrust.IsTrusted(scratch.Path, scratch.ClaudeConfigPath).ShouldBeTrue();
        var key = ClaudeProjectTrust.ProjectKey(scratch.Path);
        var json = await File.ReadAllTextAsync(scratch.ClaudeConfigPath);
        json.ShouldContain(key);
        json.ShouldContain("hasTrustDialogAccepted");
    }

    [Test]
    public async Task a_missing_claude_json_is_tolerated_and_logged()
    {
        await using var scratch = await TempWorkspace.CreateAsync(writeClaudeConfig: false);
        var settings = SettingsFor(scratch.Path);
        File.Exists(scratch.ClaudeConfigPath).ShouldBeFalse();
        var logs = new List<string>();

        var created = await EnsureAsync(settings, scratch, new ListLogger<CheckInterpreterProvisioner>(logs));

        created.ShouldNotBeNull();
        File.Exists(scratch.ClaudeConfigPath).ShouldBeFalse();
        logs.ShouldContain(l => l.Contains("NoConfigFile", StringComparison.Ordinal));
    }

    // ---- the derived working directory ----------------------------------------------------------

    [Test]
    public void the_contract_forbids_git_authorship_from_a_shared_checkout_disclaimer()
    {
        // CARD-0227: the interpreter must not read the Shared-checkout digest line as PRODUCED.
        // The digest itself is the safety boundary (DelegateCheckProbeTests); this pins that the
        // standing contract the specialist is reconciled onto agrees with that fact shape.
        CheckInterpretation.ContractVersion.ShouldBe("5");
        CheckInterpretation.Contract.ShouldContain($"contract v{CheckInterpretation.ContractVersion}");
        CheckInterpretation.Contract.ShouldContain("exactly one physical line, at most 240 characters");
        CheckInterpretation.Contract.ShouldNotContain("3-5 lines");
        CheckInterpretation.Contract.ShouldContain("NEVER say the **checked** task is complete");
        CheckInterpretation.Contract.ShouldContain("Closing *this* Check task with `done`");
        CheckInterpretation.Contract.ShouldContain("USE NO TOOLS");
        CheckInterpretation.Contract.ShouldContain("task-owned");
        CheckInterpretation.Contract.ShouldContain("shared-checkout disclaimer");
        CheckInterpretation.Contract.ShouldContain(
            "never infer authorship",
            customMessage: "a Shared disclaimer is not evidence the checked task wrote a commit or file");
        CheckInterpretation.OutputFormatReminder.ShouldContain("exactly one physical line, at most 240 characters");
        CheckInterpretation.OutputFormatReminder.ShouldNotContain("3-5 lines");
        CheckInterpretation.OutputFormatReminder.ShouldContain("never `blocked`");
        var reporting = DelegationReportFormatter.CheckReportingContract(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), 20_000);
        reporting.ShouldContain("exactly one physical line, at most 240 characters");
        reporting.ShouldNotContain("3-5 lines");
        reporting.ShouldContain("Never emit a `blocked` report token");
        reporting.ShouldContain(DelegationReportFormatter.ReportToken(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "done"));
    }

    [Test]
    public void an_unconfigured_directory_is_derived_from_the_first_allowed_root()
    {
        var settings = new DelegationSettings { AllowedRoots = ["C:\\src\\Example", "C:\\src\\Other"] };

        CheckInterpreterProvisioner.ResolveWorkingDirectory(settings)
            .ShouldBe(Path.Combine("C:\\src\\Example", ".antiphon", "check-interpreter"));
    }

    [Test]
    public void with_no_allowed_roots_it_still_lands_somewhere_of_its_own()
    {
        // The requirement is not WHERE, it is "not a directory the operator or another agent also
        // runs Claude in" — that is what keeps its transcript root its own.
        var settings = new DelegationSettings();

        CheckInterpreterProvisioner.ResolveWorkingDirectory(settings)
            .ShouldBe(Path.Combine(Path.GetTempPath(), "antiphon", "check-interpreter"));
    }

    [Test]
    public async Task the_configured_specialist_claude_config_receives_the_trust_seed()
    {
        // CARD-1797: with no explicit path, the setting alone routes the seed, so a test host can keep
        // it out of the runner user's real .claude.json.
        await using var scratch = await TempWorkspace.CreateAsync();
        var settings = SettingsFor(scratch.Path);
        settings.SpecialistClaudeConfigPath = scratch.ClaudeConfigPath;
        var provisioner = new CheckInterpreterProvisioner(
            scratch.Store, Options.Create(settings), TimeProvider.System, NullLogger<CheckInterpreterProvisioner>.Instance);

        (await provisioner.EnsureAsync(CancellationToken.None)).ShouldNotBeNull();

        ClaudeProjectTrust.IsTrusted(scratch.Path, scratch.ClaudeConfigPath).ShouldBeTrue();
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static DelegationSettings SettingsFor(string directory) => new()
    {
        // Unique per test: the store is per test; unique slug still documents the unique index.
        CheckInterpreterAgentSlug = $"check-interp-{Guid.NewGuid():N}"[..24],
        CheckInterpreterWorkingDirectory = directory,
    };

    private static async Task<Agent?> EnsureAsync(
        DelegationSettings settings,
        TempWorkspace scratch,
        ILogger<CheckInterpreterProvisioner>? logger = null)
    {
        var provisioner = new CheckInterpreterProvisioner(
            scratch.Store, Options.Create(settings), TimeProvider.System,
            logger ?? NullLogger<CheckInterpreterProvisioner>.Instance,
            claudeConfigJsonPath: scratch.ClaudeConfigPath);
        return await provisioner.EnsureAsync(CancellationToken.None);
    }

    private static Task<Agent> ReloadAsync(TempWorkspace scratch, Guid agentId) =>
        Task.FromResult(scratch.Store.Reload(agentId));

    private sealed class ListLogger<T>(List<string> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (sink)
                sink.Add(formatter(state, exception));
        }
    }

    private sealed class TempWorkspace : IAsyncDisposable
    {
        private readonly string _configDir;

        public InMemoryStandingSpecialistStore Store { get; } = new();
        public string Path { get; }
        public string ClaudeConfigPath { get; }

        public static Task<TempWorkspace> CreateAsync(bool writeClaudeConfig = true) =>
            Task.FromResult(new TempWorkspace(writeClaudeConfig));

        private TempWorkspace(bool writeClaudeConfig)
        {
            Path = Directory.CreateTempSubdirectory("antiphon-interp-test").FullName;
            _configDir = Directory.CreateTempSubdirectory("antiphon-claude-cfg").FullName;
            ClaudeConfigPath = System.IO.Path.Combine(_configDir, ".claude.json");
            if (writeClaudeConfig)
                File.WriteAllText(ClaudeConfigPath, """{"projects":{}}""");
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            try { Directory.Delete(_configDir, recursive: true); }
            catch (IOException) { }
            return ValueTask.CompletedTask;
        }
    }
}
