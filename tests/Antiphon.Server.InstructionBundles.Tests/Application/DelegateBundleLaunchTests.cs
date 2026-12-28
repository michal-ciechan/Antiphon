using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0058 slice 2 — a delegate's role decides which instruction bundles ride its launch.
///
/// <para>Driven through the REAL <c>AgentTaskDispatcher.BuildLaunchSpec</c>, which is the only place
/// a delegate's <c>--append-system-prompt</c> is composed, so these are the actual launch arguments
/// and not a copy of the composition. Nothing is spawned: building the spec is a pure step of the
/// dispatch path, deliberately separated from the launch queue that executes it.</para>
/// </summary>
[Category("Integration")]
public class DelegateBundleLaunchTests
{
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2851_landing_changes_both_contracts_only_for_the_permitted_task(AgentKind kind)
    {
        var (dispatcher, provider) = CreateHarness(() => "Host=unused.invalid");
        await using var services = provider;
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);
        task.Workspace = WorkspaceMode.Worktree;
        task.WorktreeBranch = "feat/card-task-12345678";
        task.WorktreeBaseSha = new string('a', 40);
        task.WorktreePath = @"C:\fixture\checkout";
        task.RemoteWorktreePath = "/work/worktrees/ws-12-d2";
        task.RunnerId = "fixture-linux";
        var settings = new DelegationSettings();
        string Instructions()
        {
            var spec = SpecOf(dispatcher, task, kind: kind);
            spec.Env["ANTIPHON_CHECKPOINT_WORKTREE"].ShouldBe(task.RemoteWorktreePath);
            var args = spec.Args.ToList();
            return kind switch
            {
                AgentKind.Codex => ConfigValue(args, "developer_instructions").ShouldNotBeNull(),
                AgentKind.Grok => spec.GrokRulesPayload.ShouldNotBeNull().Content,
                _ => args[args.IndexOf("--append-system-prompt") + 1],
            };
        }

        var original = Instructions();
        original.ShouldContain("[fragment:git-common v6423a37a]");
        original.ShouldContain("Use only the assigned branch");
        var brief = DelegationReportFormatter.BuildBrief(task, settings);
        brief.ShouldContain("Commit on this branch only and push after every slice");
        brief.ShouldContain("Never build a second checkout here or in temp.");
        brief.ShouldNotContain("HEAD:refs/heads/master");
        task.MayPushMaster = false;
        Instructions().ShouldBe(original);
        DelegationReportFormatter.BuildBrief(task, settings).ShouldBe(brief);

        task.MayPushMaster = true;
        var permitted = Instructions();
        permitted.ShouldNotContain("Use only the assigned branch");
        permitted.ShouldContain("A branch under Review is frozen");
        var runner = DelegationReportFormatter.BuildBrief(task, settings);
        runner.ShouldContain("git push origin HEAD:refs/heads/feat/card-task-12345678");
        runner.ShouldContain($"[antiphon-progress:{task.Id:D} commit=<that sha>]");
        runner.ShouldNotContain("Never build a second checkout");
        runner.ShouldNotContain("landing rebases onto the target itself");
        task.RunnerId = null;
        task.RemoteWorkspaceSlotId = "slot-1";
        var desktop = DelegationReportFormatter.BuildBrief(task, settings);
        desktop.ShouldContain("--- desktop slot branch contract ---");
        const string progress = "If you pushed master, put the pushed master SHA into this line instead; send only one line.";
        brief.ShouldNotContain(progress);
        brief.ShouldContain("Conflicting or malformed claims confer no credit.");
        foreach (var text in new[] { runner, desktop })
        {
            text.ShouldContain(progress);
            text.ShouldNotContain("Conflicting or malformed claims confer no credit.");
            text.Split($"[antiphon-progress:{task.Id:D} ").Length.ShouldBe(2);
        }
        const string recovery = "If the push is refused, repeat fetch, rebase and push, at most three times, then report blocked. "
            + "Remove the landing checkout afterwards.";
        runner.ShouldContain(recovery);
        desktop.ShouldContain(recovery);
        permitted.ShouldNotContain(recovery);
        brief.ShouldNotContain(recovery);
        foreach (var text in new[] { permitted, runner, desktop })
        {
            text.ShouldNotContain("Commit on this branch only");
            foreach (var step in new[] { "detached", "origin/master", "cherry-pick", "content commits",
                "regenerate-derived-impact-index", "once", "land-graph-audit --check", "one warm build",
                "affected tests", "git fetch", "rebase", "git push origin HEAD:refs/heads/master",
                "fast-forward only", "never force", "skip a hook", "tags", "release refs", "any third branch",
                "rewrite", "report the SHA" })
                text.ShouldContain(step, Case.Insensitive);
        }
    }

    [Test]
    public async Task C2269_worktree_launch_carries_checkpoint_policy()
    {
        const string runner = "fixture-linux", mirror = "/work/worktrees/ws-12-d2";
        const string root = "ANTIPHON_CHECKPOINT_WORKTREE", hold = "ANTIPHON_CHECKPOINT_HOLD_GIB";
        var settings = new WorkspaceDiskAlarmSettings { HoldFreeGiB = 23, Runners = { [runner] = "/work" } };
        var (dispatcher, provider) = CreateHarness(() => "Host=unused.invalid", disk: settings);
        await using var services = provider;
        var policy = new PhoneHomeLaunchPolicy(Options.Create(new PhoneHomeRunnerSettings
        {
            Enabled = true, AllowedRunnerId = runner, CallbackOrigin = "http://callback.invalid",
        }));
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Review);
        task.Workspace = WorkspaceMode.Worktree;
        task.WorktreePath = task.WorkingDirectory = @"C:\fixture\checkout";
        task.WorktreeBranch = "feat/card-task-12345678";
        task.WorktreeBaseSha = new string('b', 40);
        task.RemoteWorktreePath = mirror;
        task.RunnerId = runner;
        task.CommitOnSettle = CommitOnSettlePolicy.Never;

        AgentLaunchSpec Launch(bool pool = true) => SpecOf(dispatcher, task, projection: policy, pool: pool);
        string Check(string expected)
        {
            var spec = Launch();
            spec.Cwd.ShouldBe(mirror);
            spec.Env["ANTIPHON_API"].ShouldBe("http://callback.invalid");
            spec.Env.ContainsKey(root).ShouldBeTrue();
            spec.Env[root].ShouldBe(mirror);
            spec.Env[hold].ShouldBe(expected);
            spec.Env["ANTIPHON_TASK_ID"].ShouldBe(task.Id.ToString());
            return spec.Env["ANTIPHON_SESSION_ID"];
        }
        void Brief(bool publish)
        {
            var text = DelegationReportFormatter.BuildBrief(task, new DelegationSettings()).ReplaceLineEndings("\n");
            text.Contains("git push origin").ShouldBe(publish);
            text.Contains("runner branch contract").ShouldBe(publish);
            text.Split('\n').Count(line => line.StartsWith("Assigned checkout: runner mirror " + mirror)).ShouldBe(1);
            text.ShouldContain("files only");
            text.ShouldContain(".antiphon/review/");
            text.ShouldContain("separate verification task");
            if (!publish) text.ShouldContain(DelegationReportFormatter.DoNotCommitLine);
        }
        void Excluded(bool pool = true)
        {
            var spec = Launch(pool);
            spec.Env.ContainsKey(root).ShouldBeFalse(task.Role.ToString());
            spec.Env.ContainsKey(hold).ShouldBeFalse();
        }

        Check("23").ShouldNotBe(Check("23"));
        Brief(false);
        task.CommitOnSettle = CommitOnSettlePolicy.Always;
        foreach (var role in new[] { AgentTaskRole.Code, AgentTaskRole.Debug, AgentTaskRole.Test, AgentTaskRole.Custom })
        {
            task.Role = role;
            Check("23");
            Brief(true);
        }
        settings.Enabled = false;
        Check("0");
        settings.Enabled = true;
        settings.Runners[runner] = "/other";
        Check("0");
        settings.Runners[runner] = "/work";
        task.Role = AgentTaskRole.Merge;
        Excluded();
        task.Role = AgentTaskRole.Mutation;
        Excluded();
        task.Role = AgentTaskRole.Code;
        task.SourceLandingOperationId = Guid.NewGuid();
        Excluded();
        task.SourceLandingOperationId = null;
        task.RepairSourceTaskId = Guid.NewGuid();
        Excluded();
        task.RepairSourceTaskId = null;
        Excluded(pool: false);
        task.Workspace = WorkspaceMode.Shared;
        Excluded();
        task.Workspace = WorkspaceMode.Worktree;
        task.ObservedPlatform = RunnerPlatformWire.Windows;
        Excluded();
        task.ObservedPlatform = null;
        task.RunnerId = null;
        Excluded();
    }

    [Test]
    [Arguments(AgentTaskRole.Code)]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Diagnose)]
    [Arguments(AgentTaskRole.Distill)]
    public async Task Phone_delegate_launch_and_brief_keep_stage_contracts(AgentTaskRole role)
    {
        var (dispatcher, provider) = CreateHarness();
        await using var owned = provider;
        var task = TaskFor(AgentTaskKind.Worker, role);
        var normal = SpecOf(dispatcher, task, [InstructionBundles.BoardApi]).Args.ToList();
        var phone = SpecOf(dispatcher, task, [InstructionBundles.BoardApi],
            style: AgentReplyStyle.Phone, append: "PHONE SENTINEL").Args.ToList();
        if (role == AgentTaskRole.Code)
        {
            var text = phone[phone.IndexOf("--append-system-prompt") + 1];
            text.ShouldBe(normal[normal.IndexOf("--append-system-prompt") + 1]);
            foreach (var key in new[] { InstructionBundles.StageCode, InstructionBundles.DelegateBasics })
            {
                // CARD-1213: delegate-basics holds Code's first {{GIT-COMMON}}.
                text.ShouldContain(C1213Expected.FirstUse(InstructionBundles.TextOf(key)));
                text.Split("[bundle:" + key).Length.ShouldBe(2);
            }
            text.ShouldNotContain("style-phone");
            text.ShouldNotContain("PHONE SENTINEL");
        }
        else phone.ShouldNotContain("--append-system-prompt");
        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.ShouldContain(task.Goal);
        brief.ShouldNotContain("Reply style: phone");
        brief.ShouldNotContain("Apply only to human Telegram or Slack replies");
        if (role == AgentTaskRole.Code) brief.ShouldContain("--- next stage ---");
    }

    [Test]
    public void Phone_mixed_composition_exempts_internal_reports()
    {
        var text = InstructionBundleComposer.Compose(
            [InstructionBundles.StageCode, InstructionBundles.DelegateBasics], "style-phone", "Write the complete internal report.").Text;
        text.ShouldContain(InstructionBundles.TextOf(InstructionBundles.StageCode));
        text.ShouldContain("report every ID and actual outcome");
        text.ShouldContain("Run required V-n/R-n");
        text.ShouldContain("Report every PC-n/variant pending for Mutation");
        text.ShouldContain("next: review when implementation and ordinary V/R are complete");
        text.ShouldContain("""
            checks, and scheduled prompts. Worker/delegate reports, briefs, stage artifacts,
            specialist outputs, and terminal-only replies follow their own contracts. Do not
            pass this style to delegates.
            """.ReplaceLineEndings("\n"));
        text.ShouldEndWith("Write the complete internal report.");
    }

    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Codex)]
    public async Task C470_mutation_claude_and_codex_launch_contract(AgentKind kind)
    {
        var (dispatcher, provider) = CreateHarness();
        await using var owned = provider;
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Mutation);
        task.Workspace = WorkspaceMode.Shared;
        task.WorkingDirectory = Path.Combine(Path.GetTempPath(), "retained", "card-task-aabbccdd");
        var spec = SpecOf(dispatcher, task, kind: kind);
        spec.Cwd.ShouldBe(task.WorkingDirectory);
        var args = spec.Args.ToList();
        // CodexLaunchArgs passes raw text after the config key, without JSON quoting.
        var text = kind == AgentKind.Codex
            ? ConfigValue(args, "developer_instructions").ShouldNotBeNull()
            : args[args.IndexOf("--append-system-prompt") + 1];
        text.ShouldContain("[bundle:stage-mutation v");
        text.Split("[bundle:stage-mutation v").Length.ShouldBe(2);
        text.IndexOf("[bundle:stage-mutation", StringComparison.Ordinal)
            .ShouldBeLessThan(text.IndexOf("[bundle:delegate-basics", StringComparison.Ordinal));
        text.ShouldNotContain("[bundle:stage-code");
        text.ShouldNotContain("[bundle:stage-review");
        text.ShouldNotContain("[bundle:orchestrator");
        args.ShouldNotContain("--permission-mode");
        args.ShouldNotContain("read-only");
        args.ShouldNotContain("--sandbox");
        ConfigValue(args, "sandbox_mode").ShouldBeNull();
        args.Where((_, index) => index > 0 && args[index - 1] == "-c")
            .ShouldNotContain(value => value.Contains("read-only", StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public void a_worker_launches_with_the_delegate_basics_bundle_under_its_versioned_header()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);

        var append = AppendedSystemPrompt(dispatcher, task);

        var stage = InstructionBundles.Get(InstructionBundles.StageCode);
        var basics = InstructionBundles.Get(InstructionBundles.DelegateBasics);
        append.ShouldStartWith($"[bundle:stage-code v{stage.Version}]");
        append.ShouldContain($"[bundle:delegate-basics v{basics.Version}]");
        append.ShouldContain("RUN EVERY COMMAND IN THE FOREGROUND");
        append.ShouldContain("A custom output is an MSBuild error");
        append.ShouldNotContain("[bundle:orchestrator", customMessage:
            "a worker is not an orchestrator — the role map is what decides, not the launch path");
    }

    [Test]
    public void a_sub_orchestrator_launches_with_its_own_contract_first_then_the_basics_each_once()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Orchestrator, AgentTaskRole.Plan);

        var append = AppendedSystemPrompt(dispatcher, task);

        var orchestrator = append.IndexOf("[bundle:orchestrator", StringComparison.Ordinal);
        var basics = append.IndexOf("[bundle:delegate-basics", StringComparison.Ordinal);
        orchestrator.ShouldBe(0);
        basics.ShouldBeGreaterThan(orchestrator);
        // The whole moved contract, not a paraphrase: this is what says the CARD-0058 forward is
        // faithful on the path that actually uses it. Before the move this text was a const inlined
        // here; the launch must still carry it verbatim.
        append.ShouldContain(DelegationReportFormatter.OrchestratorContract);
        append.ShouldContain(C1213Expected.FirstUse(InstructionBundles.TextOf(InstructionBundles.DelegateBasics)));
        append.IndexOf("[bundle:delegate-basics", basics + 1, StringComparison.Ordinal)
            .ShouldBe(-1, "each bundle exactly once");
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public void a_specialist_task_launches_with_no_system_prompt_at_all(AgentTaskRole role)
    {
        // A standing specialist has no tools and a deny-all PreToolUse hook, and its own
        // contract is reconciled onto its agent row. "Commit and push each slice" is an instruction it
        // cannot obey — and it would arrive on the path nobody watches, because the dispatcher only
        // builds a launch spec for a pinned agent when that agent's session is NOT already up.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, role);

        var args = ArgsOf(dispatcher, task);

        args.ShouldNotContain("--append-system-prompt");
        args.ShouldContain("--name", customMessage: "the rest of the launch is untouched");
        args.ShouldContain("haiku");
    }

    [Test]
    public void an_over_budget_composition_fails_the_launch_and_names_the_task()
    {
        // Throws rather than truncates, and throws BEFORE the spec exists — so a delegate never runs
        // under half a contract. The budget is squeezed here; in production the measured worst case
        // uses under a third of it (InstructionBundleTests).
        var (dispatcher, _) = CreateHarness(budgetChars: 200);
        var task = TaskFor(AgentTaskKind.Orchestrator, AgentTaskRole.Plan);

        var ex = Should.Throw<InvalidOperationException>(() => ArgsOf(dispatcher, task));

        ex.Message.ShouldContain(DelegationReportFormatter.Short(task.Id));
        ex.Message.ShouldContain("Orchestrator/Plan");
        ex.Message.ShouldContain("Nothing was truncated");
    }

    [Test]
    public void bundles_ride_the_launch_and_never_the_brief()
    {
        // Which is why a warm-pool reuse composes nothing: reuse delivers a brief into a session that
        // is already up (AgentTaskPoolTests pins "the LIVE session — no launch happened"), so there is
        // no launch for a bundle to ride. A bundle leaking into the brief would be typed into the pty,
        // where it would blow every CARD-0027/0037 ceiling the brief is measured against.
        var task = TaskFor(AgentTaskKind.Orchestrator, AgentTaskRole.Plan);
        var settings = new DelegationSettings();

        var brief = DelegationReportFormatter.BuildBrief(task, settings);

        brief.ShouldNotContain("[bundle:");
        brief.ShouldNotContain(C1213Expected.FirstUse(InstructionBundles.TextOf(InstructionBundles.DelegateBasics)));
        brief.ShouldContain(task.Goal, customMessage: "the brief carries the goal and the ephemeral state");
    }

    // ---- per-agent attachments (CARD-0058 slice 6) -----------------------------------------------

    [Test]
    public void a_pinned_agents_attachments_ride_its_launch_on_top_of_its_role()
    {
        // The card, stated as a launch: board-api is on NO role, so a delegate working the card API
        // never received it and widening the role map would have handed it to every delegate of that
        // role. An attachment reaches exactly the one agent — and the role's own bundle still comes
        // first, because the role says what this shape of work always needs.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);

        var append = AppendedSystemPrompt(dispatcher, task, [InstructionBundles.BoardApi]);

        append.ShouldStartWith("[bundle:stage-code v");
        append.ShouldContain("[bundle:delegate-basics v");
        append.ShouldContain($"[bundle:board-api v{InstructionBundles.Get(InstructionBundles.BoardApi).Version}]");
        append.ShouldContain(InstructionBundles.TextOf(InstructionBundles.BoardApi));
        append.IndexOf("[bundle:stage-code", StringComparison.Ordinal)
            .ShouldBeLessThan(append.IndexOf("[bundle:board-api", StringComparison.Ordinal));
    }

    [Test]
    public void attaching_a_bundle_the_role_already_grants_composes_it_once()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);

        var append = AppendedSystemPrompt(dispatcher, task, [InstructionBundles.DelegateBasics]);

        append.ShouldStartWith("[bundle:stage-code v");
        var first = append.IndexOf("[bundle:delegate-basics", StringComparison.Ordinal);
        first.ShouldBeGreaterThan(0);
        append.IndexOf("[bundle:delegate-basics", first + 1, StringComparison.Ordinal)
            .ShouldBe(-1, "the composer dedupes by key, so attaching a role default is harmless");
    }

    [Test]
    public void a_worker_launch_sets_task_kind_worker_alongside_task_id()
    {
        // CARD-0247 S2: the investigation hook unarms on ANTIPHON_TASK_ID (rule 3) for
        // every worker; Kind is still exported so a future discriminator can key on it.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);

        var env = EnvOf(dispatcher, task);

        env["ANTIPHON_TASK_ID"].ShouldBe(task.Id.ToString("D"));
        env["ANTIPHON_TASK_KIND"].ShouldBe(nameof(AgentTaskKind.Worker));
        env.ShouldNotContainKey("ANTIPHON_ORCHESTRATOR");
    }

    [Test]
    public void an_orchestrator_task_sets_task_kind_orchestrator_so_the_hook_arms()
    {
        // Plan §3.1 rule 2: ANTIPHON_TASK_KIND=Orchestrator arms the hook even though
        // ANTIPHON_TASK_ID is also set (rule 3 would otherwise unarm a worker).
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Orchestrator, AgentTaskRole.Plan);

        var env = EnvOf(dispatcher, task);

        env["ANTIPHON_TASK_KIND"].ShouldBe(nameof(AgentTaskKind.Orchestrator));
        env.ShouldContainKey("ANTIPHON_TASK_ID");
    }

    [Test]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Distill)]
    [Arguments(AgentTaskRole.Diagnose)]
    public void a_specialist_task_still_launches_with_nothing_even_when_its_agent_carries_attachments(AgentTaskRole role)
    {
        // A standing specialist is the agent most likely to be PINNED, and therefore the one most
        // likely to have an attachment. The carve-out is about what it can obey — no tools, a
        // deny-all PreToolUse hook — not about which map the instruction came through.
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, role);

        ArgsOf(dispatcher, task, [InstructionBundles.BoardApi]).ShouldNotContain("--append-system-prompt");
    }

    // ---- CARD-0146 S3: stage bundles reach Grok --rules and Codex -c -----------------------------

    [Test]
    public void a_grok_investigate_launch_carries_the_stage_bundle_in_the_typed_payload()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Investigate);

        var spec = SpecOf(dispatcher, task, kind: AgentKind.Grok);
        spec.Args.ShouldNotContain("--rules");

        var composed = InstructionBundleComposer.Compose(
            InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Investigate));
        spec.GrokRulesPayload.ShouldNotBeNull().Content.ShouldBe(composed.Text);
        var bundle = InstructionBundles.Get(InstructionBundles.StageInvestigate);
        composed.Text.ShouldContain($"[bundle:stage-investigate v{bundle.Version}]");
        composed.Text.ShouldContain(bundle.Text);
        composed.Text.ShouldContain("[bundle:delegate-basics v");
    }

    [Test]
    public void a_codex_investigate_launch_carries_the_stage_bundle_on_developer_instructions()
    {
        var (dispatcher, _) = CreateHarness();
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Investigate);

        var args = ArgsOf(dispatcher, task, kind: AgentKind.Codex);

        args.ShouldNotContain("--append-system-prompt");
        args.ShouldNotContain("--rules", customMessage: "--rules is Grok's flag");
        var value = ConfigValue(args, "developer_instructions").ShouldNotBeNull();
        var bundle = InstructionBundles.Get(InstructionBundles.StageInvestigate);
        value.ShouldContain($"[bundle:stage-investigate v{bundle.Version}]");
        value.ShouldContain(bundle.Text);
        value.ShouldContain("[bundle:delegate-basics v");
    }

    /// <summary>CARD-1213 S2 (V-9): every provider transport carries the expanded composition.</summary>
    [Test]
    public async Task C1213_ProvidersReceiveExpandedInstructions()
    {
        var (dispatcher, provider) = CreateHarness();
        await using var owned = provider;
        var fragment = InstructionFragments.Get(InstructionFragments.GitCommon);
        var task = TaskFor(AgentTaskKind.Worker, AgentTaskRole.Code);
        var expected = InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(task.Kind, task.Role)).Text;
        expected.ShouldContain(fragment.Render(), Case.Sensitive, "provider-payload-expected");

        var claude = AppendedSystemPrompt(dispatcher, task);
        var codex = ConfigValue(ArgsOf(dispatcher, task, kind: AgentKind.Codex), "developer_instructions").ShouldNotBeNull();
        var grok = SpecOf(dispatcher, task, kind: AgentKind.Grok).GrokRulesPayload.ShouldNotBeNull().Content;
        foreach (var (label, payload) in new[] { ("claude", claude), ("codex", codex), ("grok", grok) })
        {
            payload.ShouldContain(fragment.Render(), Case.Sensitive, "provider-payload " + label);
            payload.ShouldNotContain("{{", Case.Sensitive, "provider-payload-no-token " + label);
        }
        claude.ShouldBe(expected, "provider-payload-claude-exact");
        grok.ShouldBe(expected, "provider-payload-grok-exact");
    }

    // ---- harness -------------------------------------------------------------------------------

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

    private static string AppendedSystemPrompt(
        AgentTaskDispatcher dispatcher, AgentTask task, IReadOnlyList<string>? attached = null)
    {
        var args = ArgsOf(dispatcher, task, attached);
        var flag = args.IndexOf("--append-system-prompt");
        flag.ShouldBeGreaterThanOrEqualTo(0, $"args were [{string.Join(", ", args)}]");
        return args[flag + 1];
    }

    private static List<string> ArgsOf(
        AgentTaskDispatcher dispatcher, AgentTask task, IReadOnlyList<string>? attached = null,
        AgentKind kind = AgentKind.ClaudeCode)
        => [.. SpecOf(dispatcher, task, attached, kind).Args];

    private static IReadOnlyDictionary<string, string> EnvOf(
        AgentTaskDispatcher dispatcher, AgentTask task, IReadOnlyList<string>? attached = null)
        => SpecOf(dispatcher, task, attached).Env;

    private static AgentLaunchSpec SpecOf(
        AgentTaskDispatcher dispatcher, AgentTask task, IReadOnlyList<string>? attached = null,
        AgentKind kind = AgentKind.ClaudeCode, AgentReplyStyle style = AgentReplyStyle.Normal, string? append = null,
        PhoneHomeLaunchPolicy? projection = null, bool pool = true)
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"task-{DelegationReportFormatter.Short(task.Id)}",
            Slug = $"task-{DelegationReportFormatter.Short(task.Id)}",
            WorkingDirectory = task.WorkingDirectory,
            Kind = kind,
            IsPoolDelegate = pool,
            RunnerId = task.RunnerId,
            ReplyStyle = style,
            SystemPromptAppend = append,
        };
        var session = new AgentSession
        {
            Id = Guid.NewGuid(),
            DefinitionName = kind switch
            {
                AgentKind.Grok => "grok",
                AgentKind.Codex => "codex",
                _ => "claude",
            },
            AgentKind = kind,
            Status = SessionStatus.Starting,
            Cwd = task.WorkingDirectory,
            RunnerId = task.RunnerId,
            Cols = 120,
            Rows = 30,
        };

        var spec = dispatcher.BuildLaunchSpec(task, agent, session, attached);
        return projection?.Project(spec, agent, task.RemoteWorktreePath) ?? spec;
    }

    private static AgentTask TaskFor(AgentTaskKind kind, AgentTaskRole role) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        Role = role,
        // Check is haiku work; the others do not matter here beyond being a resolvable alias.
        ModelLevel = AgentTaskRoles.IsSpecialist(role) ? AgentModelLevel.Low : AgentModelLevel.High,
        Status = AgentTaskStatus.Queued,
        Goal = "make the composed launch arguments observable",
        WorkingDirectory = Path.GetTempPath(),
        Workspace = WorkspaceMode.Shared,
        CreatedAt = DateTime.UtcNow,
    };

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) CreateHarness(
        int? budgetChars = null) => CreateHarness(() => TestDbFixture.ConnectionString, budgetChars);

    private static (AgentTaskDispatcher Dispatcher, ServiceProvider Provider) CreateHarness(
        Func<string> connection, int? budgetChars = null, WorkspaceDiskAlarmSettings? disk = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connection()));
        if (disk is not null)
            services.AddSingleton(new WorkspaceDiskPressure(new HostStatsCache(new HostStatsSettings(), TimeProvider.System),
                Options.Create(disk), TimeProvider.System));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        var delegation = new DelegationSettings();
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
            s.Definitions["codex"] = new AgentDefinition
            {
                Kind = "Codex",
                Exe = "codex",
                ArgsTemplate = ["--no-alt-screen", "--dangerously-bypass-approvals-and-sandbox"],
            };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-bundle-wt"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();

        var provider = services.BuildServiceProvider();
        return (provider.CreateScope().ServiceProvider.GetRequiredService<AgentTaskDispatcher>(), provider);
    }
}
