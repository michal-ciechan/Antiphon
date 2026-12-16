using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0099 S3 — the mirror of <see cref="GrokDelegateDispatchTests"/> for Codex, asserting the
/// three decisions that are Codex's own and the compatibility half beside each of them.
///
/// <para>Codex's command line shares nothing with Claude's but the word <c>--model</c>. It has no
/// <c>--name</c> (verified against <c>codex --help</c>, cli 0.147.0), no unversioned model aliases
/// (<c>-m luna</c> is a 400 from the service), no <c>--append-system-prompt</c> or <c>--rules</c>,
/// and a per-model default reasoning effort of <c>low</c> on the FRONTIER slug. Every one of those
/// is a way for a Codex delegate to launch looking healthy and be wrong: nameless is fine, but a
/// bare alias never starts, a dropped bundle runs the delegate under no contract at all, and a
/// Frontier delegate reasoning at <c>low</c> is the tier silently not happening.</para>
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public class CodexDelegateDispatchTests
{
    // ---- launch spec ---------------------------------------------------------------------------

    [Test]
    public void a_codex_delegate_launches_the_codex_definition_with_a_slug_an_effort_and_developer_instructions()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentKind.Codex, AgentModelLevel.High);

        var spec = SpecOf(dispatcher, task);
        var args = spec.Args.ToList();

        spec.DefinitionName.ShouldBe("codex", "resolved by KIND, not the default definition");
        spec.Kind.ShouldBe(AgentKind.Codex);
        // The definition's own template survives — the registry composes it ahead of the extras.
        args.ShouldContain("--no-alt-screen");

        args.ShouldNotContain("--name", customMessage:
            "Codex has no --name flag at all; the launch would die on an unknown argument");
        args[args.IndexOf("--model") + 1].ShouldBe("gpt-6.2-sol");
        args.ShouldNotContain("--append-system-prompt", customMessage:
            "Codex's standing-instruction channel is a -c config override, not Claude's flag");
        args.ShouldNotContain("--rules", customMessage: "--rules is Grok's flag");

        // All -c overrides are present, each as the TWO argv elements Codex expects.
        ConfigValue(args, "model_reasoning_effort").ShouldBe("high");
        ConfigValue(args, "disable_paste_burst").ShouldBe("true");
        ConfigValue(args, "check_for_update_on_startup").ShouldBe("false", "CARD-0777: the update modal blocks the readiness gate");
        args.Count(a => a == "check_for_update_on_startup=false").ShouldBe(1, "CARD-0796: one literal update suppression override");
        args[args.IndexOf("check_for_update_on_startup=false") - 1].ShouldBe("-c");
        args.ShouldNotContain("check_for_update_on_startup=true");
        ConfigValue(args, "developer_instructions").ShouldNotBeNullOrWhiteSpace();
    }

    [Test]
    public void the_bundle_rides_developer_instructions_as_one_unquoted_argv_element()
    {
        // Two failure modes in one assertion. If the bundle were split across argv elements Codex
        // would take only the first as the config value and drop the rest without a word; and if we
        // added quotes of our own they would land INSIDE the instructions, because this is an argv
        // array and there is no shell between here and the process.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentKind.Codex, AgentModelLevel.High, AgentTaskRole.Code);

        var args = SpecOf(dispatcher, task).Args.ToList();
        var value = ConfigValue(args, "developer_instructions").ShouldNotBeNull();

        value.ShouldNotStartWith("\"");
        value.ShouldNotEndWith("\"");
        // The same text a Claude delegate of this role would receive through --append-system-prompt:
        // the CHANNEL is provider-specific, the contract is not.
        var claude = SpecOf(dispatcher, TaskFor(AgentKind.ClaudeCode, AgentModelLevel.High, AgentTaskRole.Code))
            .Args.ToList();
        value.ShouldBe(claude[claude.IndexOf("--append-system-prompt") + 1]);
    }

    [Test]
    [Arguments(AgentModelLevel.Frontier, "gpt-6.3-astra", "xhigh")]
    [Arguments(AgentModelLevel.High, "gpt-6.2-sol", "high")]
    [Arguments(AgentModelLevel.Medium, "gpt-6.2-sol", "medium")]
    [Arguments(AgentModelLevel.Low, "gpt-5.6-luna", "low")]
    public void every_tier_pins_a_full_slug_and_names_its_own_reasoning_effort(
        AgentModelLevel level, string expectedSlug, string expectedEffort)
    {
        // The slug half: there are no unversioned aliases in Codex's catalog — a bare `-m luna` is
        // rejected locally AND with an HTTP 400, so a "family alias" here never starts a session.
        // The effort half: the Astra slugs' own default is `low`, and the operator's ~/.codex/config.toml
        // says xhigh globally, so leaving it unset makes the tier mean whatever a file nothing in
        // this repo owns happens to say.
        var (dispatcher, _) = CreateHarness();
        var args = SpecOf(dispatcher, TaskFor(AgentKind.Codex, level)).Args.ToList();

        var slug = args[args.IndexOf("--model") + 1];
        slug.ShouldBe(expectedSlug);
        slug.ShouldStartWith("gpt-");
        slug.ShouldNotBe("astra");
        ConfigValue(args, "model_reasoning_effort").ShouldBe(expectedEffort);
        ConfigValue(args, "disable_paste_burst").ShouldBe("true");
    }

    [Test]
    [Arguments(AgentModelLevel.High, "high")]
    [Arguments(AgentModelLevel.Frontier, "xhigh")]
    public async Task explicit_gpt_6_2_astra_is_recorded_and_uses_the_selected_effort(
        AgentModelLevel level, string effort)
    {
        // gpt-6.2-astra stays an explicit alias after Frontier moved to gpt-6.3-astra (2026-12-15/16).
        CodexModelLadder.ModelFor(AgentModelLevel.High).ShouldBe("gpt-6.2-sol");
        CodexModelLadder.ModelFor(AgentModelLevel.Frontier).ShouldBe("gpt-6.3-astra");
        ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, ModelAlias.Gpt62Astra)!
            .ToString().ShouldBe("0.169.1");
        ModelAlias.CanonicalHoldAlias("astra").ShouldBeNull();

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var service = CreateServiceWithHolds(db);
        var created = await service.CreateAsync(
            CodexRequest(level, ModelAlias.Gpt62Astra),
            new AgentTaskService.Caller(null, null, workspace.Path),
            CancellationToken.None);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        (await service.GetSummaryAsync(task, [task])).RequestedModelAlias.ShouldBe(ModelAlias.Gpt62Astra);
        var (dispatcher, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var args = SpecOf(dispatcher, task).Args.ToList();
        args.Count(arg => arg == "--model").ShouldBe(1);
        args[args.IndexOf("--model") + 1].ShouldBe("gpt-6.2-astra");
        ConfigValue(args, "model_reasoning_effort").ShouldBe(effort);
        args.Count(arg => arg.StartsWith("model_reasoning_effort=", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    [Arguments(AgentModelLevel.High, "gpt-6.3-astra", "high")]
    [Arguments(AgentModelLevel.Frontier, "GPT-6.3-Astra", "xhigh")]
    public async Task explicit_gpt_6_3_astra_is_accepted_recorded_and_launched_at_the_selected_effort(
        AgentModelLevel level, string requested, string effort)
    {
        // CARD-2437: an explicit --model gpt-6.3-astra was 422 model_alias_unknown before the slug
        // was delegatable. Frontier now resolves to it (2026-12-15/16); High stays on 6.2 Sol.
        CodexModelLadder.ModelFor(AgentModelLevel.Frontier).ShouldBe("gpt-6.3-astra");
        CodexModelLadder.ModelFor(AgentModelLevel.High).ShouldBe("gpt-6.2-sol");

        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var caller = new AgentTaskService.Caller(null, null, workspace.Path);
        var service = CreateServiceWithHolds(db);
        var created = await service.CreateAsync(CodexRequest(level, requested), caller, CancellationToken.None);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        (await service.GetSummaryAsync(task, [task])).RequestedModelAlias.ShouldBe("gpt-6.3-astra");

        var (dispatcher, provider) = CreateHarness();
        await using var ownedProvider = provider;
        var args = SpecOf(dispatcher, task).Args.ToList();
        args.Count(arg => arg == "--model").ShouldBe(1);
        args[args.IndexOf("--model") + 1].ShouldBe("gpt-6.3-astra");
        ConfigValue(args, "model_reasoning_effort").ShouldBe(effort);

        // The slug is Codex's alone: another kind asking for it is still 422.
        var otherKind = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(
                new CreateAgentTaskRequest(
                    "audit this diff",
                    Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode,
                    ModelLevel: AgentModelLevel.High,
                    Workspace: WorkspaceMode.Shared)
                { Model = "gpt-6.3-astra" },
                caller,
                CancellationToken.None));
        otherKind.StatusCode.ShouldBe(422);
        otherKind.Errors["model"][0].ShouldContain("gpt-6.3-astra");
    }

    [Test]
    public async Task explicit_gpt_6_2_astra_unknown_alias_is_422()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var caller = new AgentTaskService.Caller(null, null, workspace.Path);
        var service = CreateServiceWithHolds(db);

        var unknown = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(CodexRequest(AgentModelLevel.High, "not-a-model"), caller, CancellationToken.None));
        unknown.StatusCode.ShouldBe(422);
        unknown.Errors["model"][0].ShouldContain("not-a-model");

        var star = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(CodexRequest(AgentModelLevel.High, "*"), caller, CancellationToken.None));
        star.StatusCode.ShouldBe(422);

        var otherKind = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(
                new CreateAgentTaskRequest(
                    "audit this diff",
                    Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode,
                    ModelLevel: AgentModelLevel.High,
                    Workspace: WorkspaceMode.Shared)
                { Model = ModelAlias.Gpt62Astra },
                caller,
                CancellationToken.None));
        otherKind.StatusCode.ShouldBe(422);
        otherKind.Errors["model"][0].ShouldContain(ModelAlias.Gpt62Astra);
    }

    [Test]
    public async Task explicit_alias_conflicts_with_the_standing_agents_model()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var agentId = Guid.NewGuid();
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = "standing-sol",
            Slug = "standing-sol",
            Kind = AgentKind.Codex,
            ModelLevel = AgentModelLevel.High,
            ModelId = "gpt-6.2-sol",
            WorkingDirectory = workspace.Path,
            Status = AgentStatus.Running,
            IsPoolDelegate = false,
        });
        await db.SaveChangesAsync();
        var ex = await Should.ThrowAsync<ValidationException>(() =>
            CreateServiceWithHolds(db).CreateAsync(
                new CreateAgentTaskRequest(
                    "audit this diff",
                    Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.Codex,
                    ModelLevel: AgentModelLevel.High,
                    AgentId: agentId,
                    Workspace: WorkspaceMode.Shared)
                { Model = ModelAlias.Gpt62Astra },
                new AgentTaskService.Caller(null, null, workspace.Path),
                CancellationToken.None));
        ex.StatusCode.ShouldBe(422);
        ex.Code.ShouldBe("model_alias_conflict");
    }

    [Test]
    public async Task complexity_and_model_together_are_422()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var ex = await Should.ThrowAsync<ValidationException>(() =>
            CreateServiceWithHolds(db).CreateAsync(
                new CreateAgentTaskRequest(
                    "audit this diff",
                    Role: AgentTaskRole.Code,
                    Complexity: TaskComplexity.Hard,
                    Workspace: WorkspaceMode.Shared)
                { Model = ModelAlias.Gpt62Astra },
                new AgentTaskService.Caller(null, null, workspace.Path),
                CancellationToken.None));
        ex.StatusCode.ShouldBe(422);
        ex.Errors["model"][0].ShouldContain("complexity cannot be combined with model");
    }

    [Test]
    public async Task the_astra_6_2_hold_applies_to_explicit_launches_and_the_6_3_hold_to_the_frontier_rung()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(),
            Kind = AgentKind.Codex,
            ModelAlias = ModelAlias.Gpt62Astra,
            Source = ModelAvailabilitySource.Manual,
            DisabledUntil = DateTime.UtcNow.AddHours(1),
            HitAt = DateTime.UtcNow,
            Reason = "manual hold",
        });
        await db.SaveChangesAsync();
        var caller = new AgentTaskService.Caller(null, null, workspace.Path);
        var service = CreateServiceWithHolds(db);

        var refused = await Should.ThrowAsync<ModelDisabledException>(() =>
            service.CreateAsync(CodexRequest(AgentModelLevel.High, ModelAlias.Gpt62Astra), caller, CancellationToken.None));
        refused.StatusCode.ShouldBe(409);
        refused.Code.ShouldBe("model_disabled");
        refused.Message.ShouldContain("gpt-6.2-astra is disabled");

        var sol = await service.CreateAsync(CodexRequest(AgentModelLevel.High, model: null), caller, CancellationToken.None);
        sol.Status.ShouldBe(AgentTaskStatus.Queued);
        // Frontier runs gpt-6.3-astra since 2026-12-15/16, so a 6.2 hold no longer stops the rung.
        var frontierOn63 = await service.CreateAsync(CodexRequest(AgentModelLevel.Frontier, model: null), caller, CancellationToken.None);
        frontierOn63.Status.ShouldBe(AgentTaskStatus.Queued);

        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(),
            Kind = AgentKind.Codex,
            ModelAlias = ModelAlias.Gpt63Astra,
            Source = ModelAvailabilitySource.Manual,
            DisabledUntil = DateTime.UtcNow.AddHours(1),
            HitAt = DateTime.UtcNow,
            Reason = "manual hold",
        });
        await db.SaveChangesAsync();
        var frontier = await Should.ThrowAsync<ModelDisabledException>(() =>
            service.CreateAsync(CodexRequest(AgentModelLevel.Frontier, model: null), caller, CancellationToken.None));
        frontier.StatusCode.ShouldBe(409);
        frontier.Message.ShouldContain("gpt-6.3-astra is disabled");

        var legacy = await service.CreateAsync(
            CodexRequest(AgentModelLevel.Frontier, ModelAlias.Gpt6Astra), caller, CancellationToken.None);
        legacy.Status.ShouldBe(AgentTaskStatus.Queued);
        var task = await db.AgentTasks.SingleAsync(t => t.Id == legacy.Id);
        task.RequestedModelAlias.ShouldBe("gpt-6-astra");
        var (dispatcher, _) = CreateHarness();
        var args = SpecOf(dispatcher, task).Args.ToList();
        args[args.IndexOf("--model") + 1].ShouldBe("gpt-6-astra");
        ConfigValue(args, "model_reasoning_effort").ShouldBe("xhigh");
    }

    [Test]
    public async Task reroute_of_an_alias_task_to_claude_launches_without_the_codex_slug()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var caller = new AgentTaskService.Caller(null, null, workspace.Path);
        var service = CreateServiceWithHolds(db);
        var created = await service.CreateAsync(
            CodexRequest(AgentModelLevel.High, ModelAlias.Gpt62Astra), caller, CancellationToken.None);

        var summary = await service.RerouteAsync(
            created.Id, AgentKind.ClaudeCode, AgentModelLevel.High, CancellationToken.None);

        summary.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        task.RequestedModelAlias.ShouldBeNull();
        var detail = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Rerouted)
            .Select(e => e.Detail)
            .SingleAsync();
        var claude = ModelLevelAliases.For(AgentKind.ClaudeCode, AgentModelLevel.High);
        detail.ShouldContain(claude);
        detail.ShouldNotContain(ModelAlias.Gpt62Astra);
        var (dispatcher, provider) = CreateHarness();
        await using var owned = provider;
        var args = SpecOf(dispatcher, task).Args.ToList();
        args.ShouldNotContain(ModelAlias.Gpt62Astra);
        args[args.IndexOf("--model") + 1].ShouldBe(claude);
    }

    [Test]
    public async Task reroute_of_an_alias_task_from_high_to_medium_launches_the_medium_slug()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var workspace = new TempWorkspace();
        var caller = new AgentTaskService.Caller(null, null, workspace.Path);
        var service = CreateServiceWithHolds(db);
        var created = await service.CreateAsync(
            CodexRequest(AgentModelLevel.High, ModelAlias.Gpt62Astra), caller, CancellationToken.None);

        await service.RerouteAsync(
            created.Id, AgentKind.Codex, AgentModelLevel.Medium, CancellationToken.None);

        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        task.ModelLevel.ShouldBe(AgentModelLevel.Medium);
        task.RequestedModelAlias.ShouldBeNull();
        var detail = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Rerouted)
            .Select(e => e.Detail)
            .SingleAsync();
        detail.ShouldContain("gpt-6.2-sol");
        detail.ShouldNotContain(ModelAlias.Gpt62Astra);
        var (dispatcher, provider) = CreateHarness();
        await using var owned = provider;
        var args = SpecOf(dispatcher, task).Args.ToList();
        args[args.IndexOf("--model") + 1].ShouldBe("gpt-6.2-sol");
        ConfigValue(args, "model_reasoning_effort").ShouldBe("medium");
    }

    private static CreateAgentTaskRequest CodexRequest(AgentModelLevel level, string? model) =>
        new CreateAgentTaskRequest(
            "audit this diff",
            Role: AgentTaskRole.Code,
            AgentKind: AgentKind.Codex,
            ModelLevel: level,
            Workspace: WorkspaceMode.Shared)
        { Model = model };

    [Test]
    [Arguments(AgentModelLevel.Frontier)]
    [Arguments(AgentModelLevel.High)]
    [Arguments(AgentModelLevel.Medium)]
    [Arguments(AgentModelLevel.Low)]
    public void every_tier_carries_a_whole_developer_block_past_the_batch_ceiling(AgentModelLevel level)
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentKind.Codex, level, AgentTaskRole.TestDesign);
        var composed = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(task.Kind, task.Role));
        composed.Text.Length.ShouldBeGreaterThan(8_191);

        var spec = SpecOf(dispatcher, task);
        var args = spec.Args.ToList();
        var value = ConfigValue(args, "developer_instructions").ShouldNotBeNull();
        value.ShouldBe(composed.Text);
        args.Count(a => a.StartsWith("developer_instructions=", StringComparison.Ordinal)).ShouldBe(1);
        args.Count(a => a == "-c").ShouldBeGreaterThanOrEqualTo(3);
        Should.NotThrow(() => InstructionBundleComposer.EnsureWithinCommandLineBudget(
            composed, args.Where(a => !a.StartsWith("developer_instructions=", StringComparison.Ordinal)).ToList(),
            30_000, "codex-tier"));
        args.ShouldContain("--model");
        ConfigValue(args, "model_reasoning_effort").ShouldNotBeNullOrWhiteSpace();
    }

    [Test]
    public void a_claude_delegate_is_launched_exactly_as_it_was_before_codex_existed()
    {
        // The compatibility half, asserted on the argument list itself: --name, --model and
        // --append-system-prompt off the default definition, with no -c anywhere.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentKind.ClaudeCode, AgentModelLevel.Medium, AgentTaskRole.Code);

        var spec = SpecOf(dispatcher, task);
        var args = spec.Args.ToList();

        spec.DefinitionName.ShouldBe("claude");
        args.IndexOf("--name").ShouldBeGreaterThanOrEqualTo(0);
        args[args.IndexOf("--model") + 1].ShouldBe("sonnet");
        args.ShouldContain("--append-system-prompt");
        args.ShouldContain(ClaudeLaunchArgs.EffortFlag);
        args[args.IndexOf(ClaudeLaunchArgs.EffortFlag) + 1]
            .ShouldBe(ClaudeLaunchArgs.Effort(AgentModelLevel.Medium));
        args.ShouldNotContain("-c", customMessage:
            "Codex's config overrides must never leak onto a Claude command line");
        args.ShouldNotContain(GrokLaunchArgs.ReasoningEffortFlag);
        args.ShouldNotContain("gpt-6.2-sol");
    }

    [Test]
    public void a_grok_delegate_is_untouched_by_the_codex_branch()
    {
        var (dispatcher, _) = CreateHarness();
        var args = SpecOf(dispatcher, TaskFor(AgentKind.Grok, AgentModelLevel.High, AgentTaskRole.Check)).Args.ToList();

        args[args.IndexOf("--model") + 1].ShouldBe("grok-4.7");
        args.ShouldNotContain("--rules");
        args.ShouldContain(GrokLaunchArgs.ReasoningEffortFlag);
        args[args.IndexOf(GrokLaunchArgs.ReasoningEffortFlag) + 1]
            .ShouldBe(GrokLaunchArgs.ReasoningEffort(AgentModelLevel.High));
        args.ShouldNotContain("-c");
        args.ShouldNotContain(ClaudeLaunchArgs.EffortFlag);
        args.ShouldNotContain("--name");
    }

    [Test]
    public void a_codex_dispatch_with_no_configured_definition_fails_the_launch_and_names_the_gap()
    {
        // Never a fallback to the default definition: a caller who asked for Codex and quietly got a
        // Claude has no way to tell from the report.
        var (dispatcher, _) = CreateHarness(withCodexDefinition: false);

        var ex = Should.Throw<InvalidOperationException>(
            () => SpecOf(dispatcher, TaskFor(AgentKind.Codex, AgentModelLevel.High)));

        ex.Message.ShouldContain("Codex");
        ex.Message.ShouldContain("Agents:Definitions");
    }

    [Test]
    public void the_command_line_budget_guards_a_codex_launch_the_same_way()
    {
        // The guard runs BEFORE anything is added and is provider-neutral — and it matters MORE for
        // Codex, whose bundle rides inside a single developer_instructions=&lt;text&gt; argv element.
        var (dispatcher, _) = CreateHarness(budgetChars: 200);
        var task = TaskFor(AgentKind.Codex, AgentModelLevel.High, AgentTaskRole.Code);

        var ex = Should.Throw<InvalidOperationException>(() => SpecOf(dispatcher, task));

        ex.Message.ShouldContain(DelegationReportFormatter.Short(task.Id));
        ex.Message.ShouldContain("Nothing was truncated");
    }

    [Test]
    public void a_codex_launch_carries_the_same_provider_neutral_antiphon_environment()
    {
        // Correlation, reply routing and depth accounting all ride the env, and none of it is
        // Claude-shaped — a Codex delegate that could not call home would settle nothing.
        var (dispatcher, _) = CreateHarness();

        var codex = SpecOf(dispatcher, TaskFor(AgentKind.Codex, AgentModelLevel.High));

        foreach (var key in new[] { "ANTIPHON_API", "ANTIPHON_SESSION_ID", "ANTIPHON_AGENT_ID", "ANTIPHON_TASK_ID" })
            codex.Env.ShouldContainKey(key);
        codex.Env.ShouldNotContainKey("CLAUDECODE", customMessage:
            "Claude's nesting markers mean nothing to Codex and are cleared per kind by the registry");
    }

    // ---- escalation (plan section 4 S3's last bullet, verified rather than assumed) -------------

    [Test]
    public async Task escalating_codex_high_to_frontier_changes_model()
    {
        // The Debug role policy reaches Frontier, a real model change.
        using var workspace = new TempWorkspace();
        var task = await SeedSettledTaskAsync(workspace.Path, AgentKind.Codex, AgentModelLevel.High);

        await using var db = CreateContext();
        await CreateService(db).EscalateAsync(task.Id, to: null, CancellationToken.None);

        var detail = await LatestEscalationDetailAsync(task.Id);
        // High Sol -> Frontier Astra.
        detail.ShouldStartWith("Escalated gpt-6.2-sol -> gpt-6.3-astra.");
        detail.ShouldNotContain("FRESH CONTEXT");
        detail.ShouldNotContain("opus", customMessage: "a Codex task never runs a Claude model");
        detail.ShouldNotContain("grok");
    }

    [Test]
    public async Task escalating_a_codex_task_from_low_to_medium_is_a_real_model_change()
    {
        // Low is Luna and Medium is Sol, so this is a model change.
        using var workspace = new TempWorkspace();
        var task = await SeedSettledTaskAsync(workspace.Path, AgentKind.Codex, AgentModelLevel.Low);

        await using var db = CreateContext();
        // Explicit target: the Debug role policy would otherwise jump Low straight to Frontier.
        await CreateService(db).EscalateAsync(task.Id, to: AgentModelLevel.Medium, CancellationToken.None);

        var detail = await LatestEscalationDetailAsync(task.Id);
        detail.ShouldStartWith("Escalated gpt-5.6-luna -> gpt-6.2-sol.");
        detail.ShouldNotContain("FRESH CONTEXT");
        detail.ShouldNotContain("opus", customMessage: "a Codex task never runs a Claude model");
        detail.ShouldNotContain("grok");
    }

    [Test]
    public async Task escalating_codex_medium_to_high_names_same_model_and_deeper_effort()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedSettledTaskAsync(workspace.Path, AgentKind.Codex, AgentModelLevel.Medium);

        await using var db = CreateContext();
        await CreateService(db).EscalateAsync(task.Id, to: AgentModelLevel.High, CancellationToken.None);

        var detail = await LatestEscalationDetailAsync(task.Id);
        detail.ShouldStartWith("Escalated gpt-6.2-sol -> gpt-6.2-sol.");
        detail.ShouldContain("FRESH CONTEXT at the same model at deeper reasoning effort (medium → high)");
    }

    [Test]
    public void codex_high_to_medium_keeps_model_but_changes_effort()
    {
        CodexModelLadder.ModelFor(AgentModelLevel.High).ShouldBe(
            CodexModelLadder.ModelFor(AgentModelLevel.Medium));
        CodexLaunchArgs.ReasoningEffort(AgentModelLevel.High).ShouldBe("high");
        CodexLaunchArgs.ReasoningEffort(AgentModelLevel.Medium).ShouldBe("medium");
    }

    // ---- the dispatch itself -------------------------------------------------------------------

    [Test]
    public async Task a_spawn_on_a_standing_agent_leaves_Kind_alone_and_a_pool_delegate_is_restamped()
    {
        using var workspace = new TempWorkspace();
        var dispatcher = CreateDispatchHarness();
        var standingId = await SeedPinnedAgentAsync(
            workspace.Path, isPoolDelegate: false, kind: AgentKind.Codex);
        var poolId = await SeedPinnedAgentAsync(
            workspace.Path, isPoolDelegate: true, kind: AgentKind.Grok);
        var standingTask = await SeedQueuedTaskAsync(
            workspace.Path, AgentKind.ClaudeCode, pinnedAgentId: standingId);
        var poolTask = await SeedQueuedTaskAsync(
            workspace.Path, AgentKind.ClaudeCode, pinnedAgentId: poolId);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == standingId))
            .Kind.ShouldBe(AgentKind.Codex);
        (await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == poolId))
            .Kind.ShouldBe(AgentKind.ClaudeCode);
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == standingTask.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == poolTask.Id))
            .Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    [Arguments(AgentModelLevel.Medium, null)]
    [Arguments(AgentModelLevel.Frontier, "gpt-6.3-astra")]
    public async Task dispatching_a_codex_task_writes_a_codex_session_and_a_codex_pool_row(
        AgentModelLevel level, string? expectedModelId)
    {
        // The task's kind has to reach the SESSION row (which the brief's spill gate, the tailer and
        // delivery all read) and the pool ROW (which the next task's claim reads) — a warm row with
        // the wrong kind would hand the next Claude task a live Codex process.
        using var workspace = new TempWorkspace();
        var dispatcher = CreateDispatchHarness();
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentKind.Codex, level: level);

        var result = await dispatcher.TickAsync(CancellationToken.None);

        result.Dispatched.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        dispatched.RunnerId.ShouldBeNull("CARD-0796: the cold Codex pool dispatch stays on the desktop");

        var session = await verify.AgentSessions.AsNoTracking()
            .SingleAsync(s => s.Id == dispatched.AgentSessionId!.Value);
        session.AgentKind.ShouldBe(AgentKind.Codex);
        session.DefinitionName.ShouldBe("codex");
        session.EffectiveModelId.ShouldBe(expectedModelId);

        var agent = await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == dispatched.AgentId!.Value);
        agent.Kind.ShouldBe(AgentKind.Codex);
    }

    [Test]
    public async Task a_codex_pool_reuse_of_unrelated_work_types_no_compact()
    {
        // CARD-0117 S3: the Codex reuse shape end to end. One queued message, marked, carrying
        // the refocus line; the rollout must never see a slash command.
        using var workspace = new TempWorkspace();
        var dispatcher = CreateDispatchHarness();
        var (agentId, sessionId) = await SeedWarmCodexAsync(workspace.Path);
        await SeedSettledOnAsync(agentId, sessionId, workspace.Path);
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentKind.Codex);

        await dispatcher.TickAsync(CancellationToken.None);

        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        dispatched.AgentSessionId.ShouldBe(sessionId);
        dispatched.RunnerId.ShouldBeNull("CARD-0783/CARD-0796: warm unrelated work reuses the desktop session");

        var messages = await verify.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sessionId)
            .OrderBy(m => m.Sequence)
            .ToListAsync();
        messages.Count.ShouldBe(1);
        messages[0].Body.ShouldContain(DelegationReportFormatter.TaskMarker(task.Id));
        messages.ShouldNotContain(m => m.Body.StartsWith("/"));
        if (messages[0].Body.Contains("YOUR BRIEF IS NOT IN THIS MESSAGE", StringComparison.Ordinal))
        {
            var spill = Path.Combine(
                workspace.Path, ".antiphon",
                $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
            File.Exists(spill).ShouldBeTrue();
            File.ReadAllText(spill).ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        }
        else
        {
            messages[0].Body.ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        }
    }

    [Test]
    public async Task the_dispatch_event_names_the_codex_model_the_task_actually_runs()
    {
        // The event is what the operator and the check interpreter read. Before ModelLevelAliases
        // grew its Codex arm this line said "sonnet" about a Codex session.
        using var workspace = new TempWorkspace();
        var dispatcher = CreateDispatchHarness();
        var task = await SeedQueuedTaskAsync(workspace.Path, AgentKind.Codex);

        await dispatcher.TickAsync(CancellationToken.None);

        var detail = await LatestDispatchDetailAsync(task.Id);
        detail.ShouldContain("gpt-6.2-sol");
        detail.ShouldNotContain("sonnet");
        await using var verify = CreateContext();
        var dispatched = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        dispatched.RunnerId.ShouldBeNull("CARD-0796: the model event describes an admitted desktop dispatch");
    }

    // ---- helpers -------------------------------------------------------------------------------

    /// <summary>
    /// The value of a <c>-c key=value</c> pair, or null. Reads the pair as Codex does — the flag and
    /// its <c>key=value</c> as two separate argv elements — so a test cannot pass by finding the key
    /// spliced into some other argument.
    /// </summary>
    private static string? ConfigValue(IReadOnlyList<string> args, string key)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (args[i] != "-c") continue;
            if (args[i + 1].StartsWith(key + "=", StringComparison.Ordinal))
                return args[i + 1][(key.Length + 1)..];
        }

        return null;
    }

    private static async Task<string> LatestDispatchDetailAsync(Guid taskId)
    {
        await using var db = CreateContext();
        var detail = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Dispatched)
            .OrderByDescending(e => e.At)
            .Select(e => e.Detail)
            .FirstOrDefaultAsync();
        return detail.ShouldNotBeNull();
    }

    private static async Task<string> LatestEscalationDetailAsync(Guid taskId)
    {
        await using var db = CreateContext();
        var detail = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Escalated)
            .OrderByDescending(e => e.At)
            .Select(e => e.Detail)
            .FirstOrDefaultAsync();
        return detail.ShouldNotBeNull();
    }

    private static AgentLaunchSpec SpecOf(AgentTaskDispatcher dispatcher, AgentTask task)
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"task-{DelegationReportFormatter.Short(task.Id)}",
            Slug = $"task-{DelegationReportFormatter.Short(task.Id)}",
            WorkingDirectory = task.WorkingDirectory,
            Kind = task.AgentKind,
            IsPoolDelegate = true,
        };
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = task.AgentKind switch
            {
                AgentKind.Codex => "codex",
                AgentKind.Grok => "grok",
                _ => "claude",
            },
            AgentKind = task.AgentKind,
            Status = SessionStatus.Starting,
            Cwd = task.WorkingDirectory,
            Cols = 120,
            Rows = 30,
        };
        return dispatcher.BuildLaunchSpec(task, agent, session);
    }

    private static AgentTask TaskFor(
        AgentKind agentKind,
        AgentModelLevel level,
        AgentTaskRole role = AgentTaskRole.Docs) => new()
        {
            Id = Guid.NewGuid(),
            Kind = AgentTaskKind.Worker,
            Role = role,
            AgentKind = agentKind,
            ModelLevel = level,
            Status = AgentTaskStatus.Queued,
            Goal = "make the composed launch arguments observable",
            WorkingDirectory = Path.GetTempPath(),
            Workspace = WorkspaceMode.Shared,
            CreatedAt = DateTime.UtcNow,
        };

    private static async Task<AgentTask> SeedSettledTaskAsync(
        string directory, AgentKind agentKind, AgentModelLevel level)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "escalate me",
            Goal = "escalate me",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Debug,
            AgentKind = agentKind,
            ModelLevel = level,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = directory,
            // Queued, so the escalation needs no session to stop — the tier bump and its event are
            // the whole subject here.
            Status = AgentTaskStatus.Queued,
            CreatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static async Task<(Guid AgentId, Guid SessionId)> SeedWarmCodexAsync(string directory)
    {
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "codex",
            AgentKind = AgentKind.Codex,
            Status = SessionStatus.Running,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now.AddHours(-1),
            StartedAt = now.AddHours(-1),
            LastSeenAt = now,
        });
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = $"task-{agentId:N}"[..13],
            Slug = $"task-{agentId:N}"[..13],
            WorkingDirectory = directory,
            Details = "Warm Codex pool delegate.",
            Status = AgentStatus.Idle,
            Kind = AgentKind.Codex,
            ModelLevel = AgentModelLevel.Medium,
            IsPoolDelegate = true,
            PoolIdleSince = now.AddMinutes(-3),
            PersistentSessionId = sessionId.ToString("D"),
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return (agentId, sessionId);
    }

    private static async Task SeedSettledOnAsync(Guid agentId, Guid sessionId, string directory)
    {
        var id = Guid.NewGuid();
        await using var db = CreateContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "the previous work",
            Goal = "the previous work",
            Role = AgentTaskRole.Docs,
            AgentKind = AgentKind.Codex,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = directory,
            AgentId = agentId,
            AgentSessionId = sessionId,
            Status = AgentTaskStatus.Succeeded,
            CreatedAt = DateTime.UtcNow.AddMinutes(-20),
            DispatchedAt = DateTime.UtcNow.AddMinutes(-19),
            CompletedAt = DateTime.UtcNow.AddMinutes(-10),
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedPinnedAgentAsync(
        string directory, bool isPoolDelegate, AgentKind kind)
    {
        var agentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext();
        db.Agents.Add(new Agent
        {
            Id = agentId,
            Name = isPoolDelegate ? $"task-{agentId:N}"[..13] : $"standing-{agentId:N}"[..20],
            Slug = isPoolDelegate ? $"task-{agentId:N}"[..13] : $"standing-{agentId:N}"[..20],
            WorkingDirectory = directory,
            Details = isPoolDelegate ? "Pool delegate for restamp." : "Standing agent for restamp.",
            Status = AgentStatus.Idle,
            Kind = kind,
            IsPoolDelegate = isPoolDelegate,
            AlwaysOn = false,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return agentId;
    }

    private static async Task<AgentTask> SeedQueuedTaskAsync(
        string directory, AgentKind agentKind, Guid? pinnedAgentId = null,
        AgentModelLevel level = AgentModelLevel.Medium)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "do the next piece of work",
            Goal = "do the next piece of work",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            AgentKind = agentKind,
            ModelLevel = level,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = directory,
            AgentId = pinnedAgentId,
            Ephemeral = true,
            Status = AgentTaskStatus.Queued,
            CreatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static AgentTaskService CreateService(AppDbContext db) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(new DelegationSettings { AllowedRoots = [] }),
        new MockEventBus(),
        new RecordingSessionStopper(),
        TimeProvider.System,
        NullLogger<AgentTaskService>.Instance);

    private static AgentTaskService CreateServiceWithHolds(AppDbContext db) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(new DelegationSettings { AllowedRoots = [] }),
        new MockEventBus(),
        new RecordingSessionStopper(),
        TimeProvider.System,
        NullLogger<AgentTaskService>.Instance,
        modelAvailability: new ModelAvailability(new Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore(db), TimeProvider.System, NullLogger<ModelAvailability>.Instance));

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) CreateHarness(
        int? budgetChars = null, bool withCodexDefinition = true)
        => BuildHarness(budgetChars, withCodexDefinition);

    private static AgentTaskDispatcher CreateDispatchHarness()
        => BuildHarness(null, withCodexDefinition: true).Dispatcher;

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) BuildHarness(
        int? budgetChars, bool withCodexDefinition)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        var delegation = new DelegationSettings
        {
            PoolReservedForCallerMinutes = 0,
            PoolIdleRetireMinutes = 600,
            // The fixture database is shared across suites; leftover Dispatched/Working rows from
            // other tests must never eat this harness's dispatch budget.
            MaxConcurrentTasks = 512,
            // These tests are about which PROGRAM a task launches, and several of them dispatch two
            // Shared tasks into one directory in a single tick to compare the two stamps. CARD-0063
            // D3 holds the second of those by design (two shared writers share one working tree);
            // the lease has its own tests, so it is turned off here rather than reshaping these.
            SerialiseSharedWriters = false,
        };
        if (budgetChars is int budget)
            delegation.CommandLineBudgetChars = budget;
        services.AddSingleton(Options.Create(delegation));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.GrokCredentialProbeEnabled = false;
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
            s.Definitions["grok"] = new AgentDefinition
            {
                Kind = "Grok",
                Exe = "grok",
                ArgsTemplate = ["--always-approve", "--no-alt-screen"],
            };
            if (withCodexDefinition)
            {
                s.Definitions["codex"] = new AgentDefinition
                {
                    Kind = "Codex",
                    // Bare and unresolvable, so the background launch queue can never actually spawn
                    // a real Codex from these tests; the argv is the whole subject here.
                    Exe = "codex",
                    ArgsTemplate = ["--no-alt-screen", "--dangerously-bypass-approvals-and-sandbox"],
                };
            }
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper());
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-codex-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        var provider = services.BuildServiceProvider();
        return (
            provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
            provider);
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    /// <summary>A real directory on disk — the resolver verifies existence, so a fake path won't do.</summary>
    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-codex-dispatch").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a delegate's stray file lock must not fail the test */ }
        }
    }
}