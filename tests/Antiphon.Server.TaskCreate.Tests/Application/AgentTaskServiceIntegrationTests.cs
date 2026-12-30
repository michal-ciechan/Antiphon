using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Delegated-task creation against a real database: the tier ladder, the recursion boundary
/// (a worker cannot delegate — the only thing keeping a recursive tree bounded), cross-repo
/// targeting, and the fan-out caps.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public class AgentTaskServiceIntegrationTests
{
    // ---- the tier ladder ------------------------------------------------------------------

    [Test]
    [Arguments(AgentTaskRole.Investigate, AgentModelLevel.High)]
    [Arguments(AgentTaskRole.Plan, AgentModelLevel.Frontier)]
    [Arguments(AgentTaskRole.TestDesign, AgentModelLevel.Frontier)]
    [Arguments(AgentTaskRole.Code, AgentModelLevel.Frontier)]
    [Arguments(AgentTaskRole.Review, AgentModelLevel.Frontier)]
    [Arguments(AgentTaskRole.Debug, AgentModelLevel.High)]
    [Arguments(AgentTaskRole.Coverage, AgentModelLevel.High)]
    [Arguments(AgentTaskRole.Merge, AgentModelLevel.High)]
    [Arguments(AgentTaskRole.Docs, AgentModelLevel.Medium)]
    [Arguments(AgentTaskRole.Commit, AgentModelLevel.Medium)]
    [Arguments(AgentTaskRole.Test, AgentModelLevel.Low)]
    [Arguments(AgentTaskRole.Deploy, AgentModelLevel.Low)]
    public async Task each_role_resolves_to_its_configured_tier(AgentTaskRole role, AgentModelLevel expected)
    {
        // The user-facing promise of the whole design: plan/code on frontier, debug on opus,
        // docs/git on sonnet, run-the-tests on haiku.
        await using var db = CreateContext();
        var service = CreateService(db);

        service.ResolveLevel(AgentTaskKind.Worker, role, null).ShouldBe(expected);
    }

    [Test]
    public async Task an_explicit_level_overrides_the_role_policy_and_is_recorded()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var created = await service.CreateAsync(
            NewRequest("run the suite", role: AgentTaskRole.Test, level: AgentModelLevel.Frontier),
            ManualCaller(workspace.Path),
            CancellationToken.None);

        created.ModelLevel.ShouldBe(AgentModelLevel.Frontier);

        await using var verify = CreateContext();
        var events = await verify.AgentTaskEvents.Where(e => e.AgentTaskId == created.Id).ToListAsync();
        events.ShouldContain(e => e.Detail.Contains("explicit override"));
    }

    [Test]
    public async Task a_sub_orchestrator_is_never_dispatched_below_the_orchestrator_floor()
    {
        // Decomposition is the expensive kind of thinking; a cheap orchestrator produces a bad tree
        // and every delegate under it pays for that.
        await using var db = CreateContext();
        var service = CreateService(db);

        var level = service.ResolveLevel(AgentTaskKind.Orchestrator, AgentTaskRole.Test, null);

        ((int)level).ShouldBeLessThanOrEqualTo((int)AgentModelLevel.High);
    }

    [Test]
    public void IsStage_is_investigate_plan_test_design_code_review()
    {
        foreach (var role in Enum.GetValues<AgentTaskRole>())
        {
            var expected = role is AgentTaskRole.Investigate
                or AgentTaskRole.Plan
                or AgentTaskRole.TestDesign
                or AgentTaskRole.Code
                or AgentTaskRole.Review
                or AgentTaskRole.Mutation;
            AgentTaskRoles.IsStage(role).ShouldBe(expected, role.ToString());
        }
    }

    // ---- CARD-0304 advisory in-flight recommendations --------------------------------------

    [Test]
    [Arguments(AgentTaskRole.Investigate)]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.TestDesign)]
    [Arguments(AgentTaskRole.Debug)]
    [Arguments(AgentTaskRole.Coverage)]
    [Arguments(AgentTaskRole.Docs)]
    [Arguments(AgentTaskRole.Commit)]
    [Arguments(AgentTaskRole.Test)]
    [Arguments(AgentTaskRole.Deploy)]
    [Arguments(AgentTaskRole.Merge)]
    public void shipped_roles_recommend_one_in_flight(AgentTaskRole role)
    {
        var settings = new DelegationSettings();
        settings.RecommendedInFlightFor(role).ShouldBe(1);
        settings.MaxConcurrentTasks.ShouldBe(2, "the desktop delegated-task cap is independent of the recommendation");
    }

    [Test]
    [Arguments(AgentTaskRole.Code)]
    [Arguments(AgentTaskRole.Review)]
    public void code_and_review_recommend_two_in_flight(AgentTaskRole role)
    {
        var settings = new DelegationSettings();
        settings.RecommendedInFlightFor(role).ShouldBe(2);
        settings.MaxConcurrentTasks.ShouldBe(2, "the desktop delegated-task cap is independent of the recommendation");
    }

    [Test]
    public void custom_and_check_have_no_recommendation_unless_configured()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy.ContainsKey(nameof(AgentTaskRole.Custom)).ShouldBeFalse();
        settings.RolePolicy.ContainsKey(nameof(AgentTaskRole.Check)).ShouldBeFalse();
        settings.RecommendedInFlightFor(AgentTaskRole.Custom).ShouldBeNull();
        settings.RecommendedInFlightFor(AgentTaskRole.Check).ShouldBeNull();
    }

    [Test]
    public void a_role_policy_override_replaces_the_shipped_recommendation()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Code"].RecommendedInFlight = 3;
        settings.RecommendedInFlightFor(AgentTaskRole.Code).ShouldBe(3);

        settings.RolePolicy["Custom"] = new DelegationSettings.RolePolicyEntry { RecommendedInFlight = null };
        settings.RecommendedInFlightFor(AgentTaskRole.Custom).ShouldBeNull();
    }

    [Test]
    public void adding_a_custom_role_policy_entry_defaults_the_recommendation_to_one()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Custom"] = new DelegationSettings.RolePolicyEntry { Level = AgentModelLevel.High };
        settings.RecommendedInFlightFor(AgentTaskRole.Custom).ShouldBe(1);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public void recommended_in_flight_rejects_zero_and_negatives(int value)
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Plan"].RecommendedInFlight = value;
        var result = new DelegationSettingsValidator().Validate(null, settings);
        result.Failed.ShouldBeTrue();
        result.Failures.ShouldContain(f => f.Contains("RecommendedInFlight") && f.Contains("Plan"));
    }

    [Test]
    public void land_sweep_settings_reject_out_of_range_values()
    {
        var tooFast = new DelegationSettings { LandSweepSeconds = 0 };
        var sweep = new DelegationSettingsValidator().Validate(null, tooFast);
        sweep.Failed.ShouldBeTrue();
        sweep.Failures.ShouldContain(f => f.Contains("LandSweepSeconds"));

        var tooMany = new DelegationSettings { LandMaxAttempts = 11 };
        var attempts = new DelegationSettingsValidator().Validate(null, tooMany);
        attempts.Failed.ShouldBeTrue();
        attempts.Failures.ShouldContain(f => f.Contains("LandMaxAttempts"));
    }

    [Test]
    public void recommended_in_flight_accepts_null_and_positive_values()
    {
        var settings = new DelegationSettings();
        settings.RolePolicy["Plan"].RecommendedInFlight = null;
        settings.RolePolicy["Code"].RecommendedInFlight = 4;
        new DelegationSettingsValidator().Validate(null, settings).Failed.ShouldBeFalse();
    }

    [Test]
    public void recommendation_does_not_change_the_hard_process_cap()
    {
        var settings = new DelegationSettings();
        foreach (var entry in settings.RolePolicy.Values)
            entry.RecommendedInFlight = 1;
        settings.MaxConcurrentTasks.ShouldBe(2);
        settings.MaxConcurrentTasks = 4;
        settings.RecommendedInFlightFor(AgentTaskRole.Code).ShouldBe(1);
        settings.MaxConcurrentTasks.ShouldBe(4);
    }

    // ---- the recursion boundary -----------------------------------------------------------

    [Test]
    public async Task a_worker_cannot_delegate()
    {
        // THE test that must never be skipped. A worker's token carries no create scope, so a
        // worker cannot start a fan-out even if it decides it wants to. If this leaks, the cost
        // ceiling is the only thing between the fleet and a fork bomb.
        using var workspace = new TempWorkspace();
        var worker = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path);

        await using var db = CreateContext();
        var service = CreateService(db);
        var caller = new AgentTaskService.Caller(worker, Guid.NewGuid(), workspace.Path);

        caller.MayDelegate.ShouldBeFalse();
        var ex = await Should.ThrowAsync<ForbiddenException>(
            () => service.CreateAsync(NewRequest("do more work"), caller, CancellationToken.None));
        ex.Message.ShouldContain("Workers cannot delegate");

        await using var verify = CreateContext();
        (await verify.AgentTasks.CountAsync(t => t.ParentTaskId == worker.Id))
            .ShouldBe(0, "the rejected task must not exist at all");
        (await verify.AgentTaskEvents.CountAsync(
                e => e.AgentTaskId == worker.Id && e.Type == AgentTaskEventType.Rejected))
            .ShouldBe(1, "a refused delegation is worth an audit row");
    }

    [Test]
    public async Task a_sub_orchestrator_can_delegate_and_its_child_carries_the_lineage()
    {
        using var workspace = new TempWorkspace();
        var orchestrator = await SeedTaskAsync(AgentTaskKind.Orchestrator, workspace.Path);

        await using var db = CreateContext();
        var service = CreateService(db);
        var parentSession = Guid.NewGuid();

        var child = await service.CreateAsync(
            NewRequest("write the code", role: AgentTaskRole.Code),
            new AgentTaskService.Caller(orchestrator, parentSession, workspace.Path),
            CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == child.Id);
        stored.ParentTaskId.ShouldBe(orchestrator.Id);
        stored.RootTaskId.ShouldBe(orchestrator.RootTaskId, "the whole run shares one root");
        stored.Depth.ShouldBe(orchestrator.Depth + 1);
        stored.ParentSessionId.ShouldBe(parentSession, "the report goes to the sub-orchestrator, not the root");
        stored.ReplyTo.ShouldBe(AgentTaskReplyTo.Session);
    }

    [Test]
    public async Task an_unknown_token_is_refused()
    {
        await using var db = CreateContext();
        var service = CreateService(db);

        await Should.ThrowAsync<ForbiddenException>(
            () => service.AuthenticateAsync("not-a-real-token", CancellationToken.None));
    }

    [Test]
    public async Task a_missing_token_is_refused()
    {
        await using var db = CreateContext();
        var service = CreateService(db);

        await Should.ThrowAsync<ForbiddenException>(
            () => service.AuthenticateAsync(null, CancellationToken.None));
    }

    [Test]
    public async Task the_raw_token_is_never_stored()
    {
        // A leaked database row must not be replayable as a credential.
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var created = await service.CreateAsync(
            NewRequest("do a thing"), ManualCaller(workspace.Path), CancellationToken.None);
        AgentTaskService.RawTokens.TryGetValue(created.Id, out var raw).ShouldBeTrue();

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == created.Id);
        stored.TokenHash.ShouldNotBeNull();
        stored.TokenHash.ShouldNotBe(raw);

        // ...and the hash is what authentication matches on.
        var caller = await CreateService(verify).AuthenticateAsync(raw!, CancellationToken.None);
        caller.Task!.Id.ShouldBe(created.Id);
    }

    // ---- workspace defaults and cross-repo targeting ---------------------------------------

    [Test]
    public async Task a_task_inherits_the_callers_directory_when_none_is_given()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var created = await service.CreateAsync(
            NewRequest("do a thing"), ManualCaller(workspace.Path), CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == created.Id))
            .WorkingDirectory.ShouldBe(workspace.Path);
    }

    [Test]
    public async Task a_task_can_target_a_different_repo_when_its_root_is_allowed()
    {
        // Agent-per-repo orchestration: the directory is a property of the TASK.
        using var caller = new TempWorkspace();
        using var otherRoot = new TempWorkspace();
        var otherRepo = Directory.CreateDirectory(Path.Combine(otherRoot.Path, "am-service"));

        await using var db = CreateContext();
        var service = CreateService(db, allowedRoots: [otherRoot.Path]);

        var created = await service.CreateAsync(
            NewRequest("roll out the gateway build", role: AgentTaskRole.Deploy) with
            {
                WorkingDirectory = otherRepo.FullName,
            },
            ManualCaller(caller.Path),
            CancellationToken.None);

        await using var verify = CreateContext();
        (await verify.AgentTasks.SingleAsync(t => t.Id == created.Id))
            .WorkingDirectory.ShouldBe(otherRepo.FullName);
    }

    [Test]
    public async Task a_directory_outside_the_allowed_roots_is_refused()
    {
        using var caller = new TempWorkspace();
        using var stranger = new TempWorkspace();

        await using var db = CreateContext();
        var service = CreateService(db);

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("do a thing") with { WorkingDirectory = stranger.Path },
                ManualCaller(caller.Path),
                CancellationToken.None));

        ex.Errors.Keys.ShouldContain(nameof(CreateAgentTaskRequest.WorkingDirectory));
    }

    [Test]
    public async Task a_worktree_task_in_a_non_git_directory_is_refused_with_a_usable_message()
    {
        // There is nothing to branch. Fail at creation with an explanation rather than crashing
        // in the dispatcher.
        using var workspace = new TempWorkspace(gitRepository: false);
        await using var db = CreateContext();
        var service = CreateService(db, workspace: RealGit());

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("write the code", role: AgentTaskRole.Code) with { Workspace = WorkspaceMode.Worktree },
                ManualCaller(workspace.Path),
                CancellationToken.None));

        ex.Errors[nameof(CreateAgentTaskRequest.Workspace)][0].ShouldContain("not a git repository");
    }

    [Test]
    public async Task a_worktree_dir_outside_the_roots_names_the_source_repository_shape()
    {
        using var caller = new TempWorkspace();
        using var stranger = new TempWorkspace();

        await using var db = CreateContext();
        var service = CreateService(db);

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("write the code", role: AgentTaskRole.Code) with
                {
                    Workspace = WorkspaceMode.Worktree,
                    WorkingDirectory = stranger.Path,
                },
                ManualCaller(caller.Path),
                CancellationToken.None));

        var detail = ex.Errors[nameof(CreateAgentTaskRequest.WorkingDirectory)][0];
        detail.ShouldContain("outside the allowed roots");
        detail.ShouldContain("Delegation:AllowedRoots");
        detail.ShouldContain("--dir <repo> --worktree");
        detail.ShouldContain(stranger.Path);
    }

    [Test]
    public async Task a_shared_dir_outside_the_roots_does_not_gain_worktree_guidance()
    {
        using var caller = new TempWorkspace();
        using var stranger = new TempWorkspace();

        await using var db = CreateContext();
        var service = CreateService(db);

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("do a thing") with { WorkingDirectory = stranger.Path },
                ManualCaller(caller.Path),
                CancellationToken.None));

        ex.Errors[nameof(CreateAgentTaskRequest.WorkingDirectory)][0]
            .ShouldNotContain("--dir <repo> --worktree");
    }

    // ---- CARD-0256 / CARD-0286: launch-failure repeat guard ----------------------------------

    [Test]
    [Arguments(AgentTaskFailureCode.StoppedBeforeFirstPrompt)]
    [Arguments(AgentTaskFailureCode.AuthenticationRequired)]
    [Arguments(AgentTaskFailureCode.CompletedWithoutProgress)]
    public async Task a_second_identical_grok_dispatch_is_blocked_without_starting_work(
        AgentTaskFailureCode failureCode)
    {
        using var workspace = new TempWorkspace();
        var goal = $"CARD-0286 grok repeat {failureCode} {Guid.NewGuid():N}";
        var parentSessionId = Guid.NewGuid();
        var prior = await SeedFailedEmptyStopAsync(
            workspace.Path, goal, AgentKind.Grok, parentSessionId, failureCode);

        await using var db = CreateContext();
        await SeedParentSessionAsync(db, parentSessionId, workspace.Path);
        var eventBus = new MockEventBus();
        var created = await CreateService(db, eventBus: eventBus).CreateAsync(
            NewRequest(goal, role: AgentTaskRole.Code) with { AgentKind = AgentKind.Grok },
            new AgentTaskService.Caller(null, parentSessionId, workspace.Path),
            CancellationToken.None);

        try
        {
            created.Status.ShouldBe(AgentTaskStatus.Blocked);
            created.Warning.ShouldNotBeNull();
            created.Warning.ShouldContain(failureCode.ToString());
            created.Warning.ShouldContain(DelegationReportFormatter.Short(prior.Id));

            await using var verify = CreateContext();
            var row = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
            row.Status.ShouldBe(AgentTaskStatus.Blocked);
            row.AgentSessionId.ShouldBeNull();
            row.WorktreePath.ShouldBeNull();
            row.AgentId.ShouldBeNull();
            row.FailureReason.ShouldContain(failureCode.ToString());
            row.FailureReason.ShouldContain("no Grok process or worktree was started");

            (await verify.AgentTaskEvents.CountAsync(
                    e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Blocked))
                .ShouldBe(1);
            (await verify.SessionQueuedMessages.CountAsync(
                    m => m.AgentSessionId == parentSessionId
                         && m.SourceTaskId == created.Id
                         && m.Body.Contains(failureCode.ToString())))
                .ShouldBe(1);
            eventBus.PublishedEvents.ShouldContain(e => e.EventName == "AgentTaskChanged");

            var attentionDb = CreateContext();
            var attention = new AttentionService(new AttentionStore(attentionDb), new RefusingSessionRunnerClient(),
                Options.Create(new SupervisionSettings()),
                Options.Create(new DelegationSettings()),
                TimeProvider.System,
                NullLogger<AttentionService>.Instance);
            var item = (await attention.GetAsync(CancellationToken.None)).Items
                .Single(i => i.TaskId == created.Id);
            item.Kind.ShouldBe(AttentionKind.BlockedQuestion);
            item.Severity.ShouldBe(AlertSeverity.Critical);
        }
        finally
        {
            await DeleteTaskTreeAsync(created.Id, prior.Id, parentSessionId);
        }
    }

    [Test]
    [Arguments(AgentTaskFailureCode.StoppedBeforeFirstPrompt)]
    [Arguments(AgentTaskFailureCode.AuthenticationRequired)]
    [Arguments(AgentTaskFailureCode.CompletedWithoutProgress)]
    public async Task an_otherwise_identical_ClaudeCode_dispatch_is_not_blocked(
        AgentTaskFailureCode failureCode)
    {
        using var workspace = new TempWorkspace();
        var goal = $"CARD-0286 claude alternative {failureCode} {Guid.NewGuid():N}";
        var prior = await SeedFailedEmptyStopAsync(workspace.Path, goal, AgentKind.Grok, failureCode: failureCode);

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest(goal, role: AgentTaskRole.Code) with { AgentKind = AgentKind.ClaudeCode },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        try
        {
            created.Status.ShouldBe(AgentTaskStatus.Queued);
            await using var verify = CreateContext();
            (await verify.AgentTasks.SingleAsync(t => t.Id == created.Id))
                .Status.ShouldBe(AgentTaskStatus.Queued);
        }
        finally
        {
            await DeleteTaskTreeAsync(created.Id, prior.Id);
        }
    }

    [Test]
    [Arguments(AgentTaskFailureCode.StoppedBeforeFirstPrompt)]
    [Arguments(AgentTaskFailureCode.AuthenticationRequired)]
    [Arguments(AgentTaskFailureCode.CompletedWithoutProgress)]
    public async Task retrying_a_guardable_launch_failure_is_blocked(AgentTaskFailureCode failureCode)
    {
        using var workspace = new TempWorkspace();
        var goal = $"CARD-0286 retry block {failureCode} {Guid.NewGuid():N}";
        var prior = await SeedFailedEmptyStopAsync(workspace.Path, goal, AgentKind.Grok, failureCode: failureCode);

        await using var db = CreateContext();
        var summary = await CreateService(db).RetryAsync(prior.Id, CancellationToken.None);

        try
        {
            summary.Status.ShouldBe(AgentTaskStatus.Blocked);
            summary.AgentSessionId.ShouldBeNull();
            await using var verify = CreateContext();
            var row = await verify.AgentTasks.SingleAsync(t => t.Id == prior.Id);
            row.Status.ShouldBe(AgentTaskStatus.Blocked);
            row.FailureReason.ShouldContain(failureCode.ToString());
            (await verify.AgentTaskEvents.CountAsync(
                    e => e.AgentTaskId == prior.Id && e.Type == AgentTaskEventType.Blocked))
                .ShouldBe(1);
        }
        finally
        {
            await DeleteTaskTreeAsync(prior.Id);
        }
    }

    // ---- fan-out caps ----------------------------------------------------------------------

    [Test]
    public async Task a_task_past_the_depth_limit_is_refused()
    {
        using var workspace = new TempWorkspace();
        var deep = await SeedTaskAsync(AgentTaskKind.Orchestrator, workspace.Path, depth: 5);

        await using var db = CreateContext();
        var service = CreateService(db);

        var ex = await Should.ThrowAsync<ConflictException>(
            () => service.CreateAsync(
                NewRequest("go deeper"),
                new AgentTaskService.Caller(deep, Guid.NewGuid(), workspace.Path),
                CancellationToken.None));

        ex.Message.ShouldContain("depth limit");
    }

    [Test]
    public async Task a_run_that_has_burned_its_budget_stops_accepting_new_tasks()
    {
        // The REAL runaway guard: a recursive tree can only run away by spending, so spend is what
        // is bounded. Depth is only a backstop.
        using var workspace = new TempWorkspace();
        var orchestrator = await SeedTaskAsync(AgentTaskKind.Orchestrator, workspace.Path, costUsd: 6.00m);

        await using var db = CreateContext();
        var service = CreateService(db);

        var ex = await Should.ThrowAsync<ConflictException>(
            () => service.CreateAsync(
                NewRequest("more work"),
                new AgentTaskService.Caller(orchestrator, Guid.NewGuid(), workspace.Path),
                CancellationToken.None));

        ex.Message.ShouldContain("cost ceiling");
    }

    [Test]
    public async Task a_goal_is_required()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                new CreateAgentTaskRequest(Goal: "   "), ManualCaller(workspace.Path), CancellationToken.None));
    }

    [Test]
    public async Task authority_lands_on_the_row_trimmed_and_in_the_brief()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var created = await service.CreateAsync(
            NewRequest("do the remaining epics") with
            {
                Authority = "  start the remaining Coesite downloader epics one after another  ",
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var stored = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
        stored.StandingAuthority.ShouldBe("start the remaining Coesite downloader epics one after another");
        stored.AutoContinueOnWait.ShouldBeFalse();

        var brief = DelegationReportFormatter.BuildBrief(stored, new DelegationSettings());
        brief.ShouldContain("--- standing authority from your caller ---");
        brief.ShouldContain("\"start the remaining Coesite downloader epics one after another\"");
        var contractAt = brief.IndexOf("--- how to report back ---", StringComparison.Ordinal);
        brief.IndexOf("--- standing authority from your caller ---", StringComparison.Ordinal)
            .ShouldBeLessThan(contractAt);
    }

    [Test]
    public async Task authority_over_2000_characters_is_422()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("do the remaining epics") with { Authority = new string('x', 2001) },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Errors.ShouldContainKey("Authority");
    }

    [Test]
    public async Task auto_continue_without_authority_is_422()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("do the remaining epics") with { AutoContinue = true },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Code.ShouldBe("auto_continue_not_available");
        ex.Errors["AutoContinue"].Single().ShouldContain("Omit autoContinue");
    }

    [Test]
    public async Task a_merge_child_copies_authority_not_the_auto_continue_flag()
    {
        using var workspace = new TempWorkspace();
        var parent = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path);

        await using var db = CreateContext();
        var conflicted = await db.AgentTasks.SingleAsync(t => t.Id == parent.Id);
        conflicted.WorktreePath = workspace.Path;
        conflicted.WorktreeBranch = "feat/card-task-x";
        conflicted.MergeTargetRef = "master";
        conflicted.StandingAuthority = "start the remaining epics";
        conflicted.AutoContinueOnWait = true;
        await db.SaveChangesAsync();

        var merge = await CreateService(db).CreateMergeTaskAsync(
            conflicted, ["conflicted.cs"], CancellationToken.None);

        merge.ShouldNotBeNull();
        merge!.StandingAuthority.ShouldBe("start the remaining epics");
        merge.AutoContinueOnWait.ShouldBeFalse();
        merge.InternalDecisionPolicyJson.ShouldBeNull();
        merge.InternalDecisionPolicyHash.ShouldBeNull();
    }

    [Test]
    public async Task auto_continue_with_authority_is_refused_and_stores_nothing()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();
        var title = "refused-auto-continue-" + Guid.NewGuid().ToString("N");

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(
                NewRequest("do the remaining epics") with
                {
                    Title = title,
                    Authority = "start the remaining epics one after another",
                    AutoContinue = true,
                },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Code.ShouldBe("auto_continue_not_available");
        ex.Errors["AutoContinue"].Single().ShouldContain("Omit autoContinue");
        // The release group shares antiphon_test. A refused create stores nothing of its own.
        var reserved = WorkspaceReservationKey.ForTask(null, workspace.Path, null, null);
        var own = db.AgentTasks.Where(t => t.Title == title);
        (await own.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskEvents.AnyAsync(e => own.Any(t => t.Id == e.AgentTaskId))).ShouldBeFalse();
        (await db.WorkspaceUseReservations.AnyAsync(r =>
            r.CanonicalPath == reserved.CanonicalPath
            || r.CommonDirectory == reserved.CommonDirectory
            || r.CommonDirectory == reserved.CanonicalPath
            || own.Any(t => r.TaskId == t.Id))).ShouldBeFalse();
    }

    [Test]
    public async Task Internal_policy_create_role_matrix()
    {
        var eligible = new HashSet<AgentTaskRole>
        {
            AgentTaskRole.Code, AgentTaskRole.Debug, AgentTaskRole.Custom, AgentTaskRole.Deploy,
            AgentTaskRole.Plan, AgentTaskRole.TestDesign, AgentTaskRole.Coverage, AgentTaskRole.Docs,
            AgentTaskRole.Commit, AgentTaskRole.Merge,
        };
        var roles = Enum.GetValues<AgentTaskRole>();
        roles.Length.ShouldBe(17, "every current AgentTaskRole must be classified");
        eligible.Count.ShouldBe(10);

        using var workspace = new TempWorkspace();
        using var repo = new TempWorkspace();
        var created = new List<Guid>();
        try
        {
            foreach (var role in roles)
            {
                await using var db = CreateContext();
                var service = CreateService(db);
                var grantFree = await service.CreateAsync(
                    NewRequest($"grant-free {role} {Guid.NewGuid():N}", role: role),
                    ManualCaller(workspace.Path),
                    CancellationToken.None);
                created.Add(grantFree.Id);
                (await db.AgentTasks.SingleAsync(t => t.Id == grantFree.Id))
                    .InternalDecisionPolicyJson.ShouldBeNull(role.ToString());

                if (eligible.Contains(role))
                {
                    var shared = await service.CreateAsync(
                        NewRequest($"grant-shared {role} {Guid.NewGuid():N}", role: role) with
                        {
                            Workspace = WorkspaceMode.Shared,
                            InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                        },
                        ManualCaller(workspace.Path),
                        CancellationToken.None);
                    created.Add(shared.Id);
                    var sharedRow = await db.AgentTasks.SingleAsync(t => t.Id == shared.Id);
                    sharedRow.InternalDecisionPolicyJson.ShouldNotBeNull(role.ToString());
                    sharedRow.InternalDecisionPolicyHash.ShouldNotBeNull();
                    sharedRow.InternalDecisionAuditBaselineJson.ShouldBeNull();

                    var worktree = await service.CreateAsync(
                        NewRequest($"grant-wt {role} {Guid.NewGuid():N}", role: role) with
                        {
                            Workspace = WorkspaceMode.Worktree,
                            InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                        },
                        ManualCaller(repo.Path),
                        CancellationToken.None);
                    created.Add(worktree.Id);
                    (await db.AgentTasks.SingleAsync(t => t.Id == worktree.Id))
                        .Workspace.ShouldBe(WorkspaceMode.Worktree);

                    var readOnly = await Should.ThrowAsync<ValidationException>(() =>
                        service.CreateAsync(
                            NewRequest($"grant-ro {role} {Guid.NewGuid():N}", role: role) with
                            {
                                Workspace = WorkspaceMode.ReadOnly,
                                InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                            },
                            ManualCaller(workspace.Path),
                            CancellationToken.None));
                    readOnly.Code.ShouldBe("internal_decision_readonly");
                }
                else
                {
                    var rejected = await Should.ThrowAsync<ValidationException>(() =>
                        service.CreateAsync(
                            NewRequest($"grant-ineligible {role} {Guid.NewGuid():N}", role: role) with
                            {
                                InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                            },
                            ManualCaller(workspace.Path),
                            CancellationToken.None));
                    rejected.Code.ShouldBe("internal_decision_role_ineligible");
                }
            }

            var unknown = await Should.ThrowAsync<ValidationException>(() =>
                CreateService(CreateContext()).CreateAsync(
                    NewRequest("unknown-role grant", role: (AgentTaskRole)999) with
                    {
                        InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                    },
                    ManualCaller(workspace.Path),
                    CancellationToken.None));
            unknown.Code.ShouldBe("internal_decision_role_ineligible");

            var coverageRo = await Should.ThrowAsync<ValidationException>(() =>
                CreateService(CreateContext()).CreateAsync(
                    NewRequest("coverage readonly", role: AgentTaskRole.Coverage) with
                    {
                        Workspace = WorkspaceMode.ReadOnly,
                        InternalDecisionPolicy = InternalDecisionFixtures.Sample(),
                    },
                    ManualCaller(workspace.Path),
                    CancellationToken.None));
            coverageRo.Code.ShouldBe("internal_decision_readonly");
        }
        finally
        {
            await DeleteTaskTreeAsync(created.ToArray());
        }
    }

    [Test]
    public async Task Create_rejects_invalid_policy_before_task_creation()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();
        var goal = $"invalid-policy-{Guid.NewGuid():N}";
        var before = await db.AgentTasks.CountAsync(t => t.Goal == goal);

        var ex = await Should.ThrowAsync<ValidationException>(() =>
            service.CreateAsync(
                NewRequest(goal, role: AgentTaskRole.Code) with
                {
                    InternalDecisionPolicy = InternalDecisionFixtures.Sample(
                        categories: [InternalDecisionCategory.LineEndings],
                        paths: ["C:\\abs\\file.ps1"],
                        attributeTargets: null),
                },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.StatusCode.ShouldBe(422);
        (await db.AgentTasks.CountAsync(t => t.Goal == goal)).ShouldBe(before);
        (await db.AgentTaskEvents.CountAsync()).ShouldBeGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Scope_warnings_do_not_create_internal_grants()
    {
        await using var db = CreateContext();
        var service = CreateService(db);
        using var workspace = new TempWorkspace();

        var created = await service.CreateAsync(
            NewRequest("scoped but no grant", role: AgentTaskRole.Code) with
            {
                Scope = "not-an-area-name-xyz",
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var stored = await db.AgentTasks.SingleAsync(t => t.Id == created.Id);
        stored.Scope.ShouldBe("not-an-area-name-xyz");
        stored.InternalDecisionPolicyJson.ShouldBeNull();
        stored.InternalDecisionPolicyHash.ShouldBeNull();
    }

    // ---- projection ------------------------------------------------------------------------

    [Test]
    public async Task subtree_cost_rolls_up_through_the_whole_tree()
    {
        // The board chip shows a sub-orchestrator's whole subtree spend — a grandchild's cost must
        // reach the root, not stop one level up.
        using var workspace = new TempWorkspace();
        var root = await SeedTaskAsync(AgentTaskKind.Orchestrator, workspace.Path, costUsd: 0.01m);
        var mid = await SeedTaskAsync(
            AgentTaskKind.Orchestrator, workspace.Path, costUsd: 0.02m, parent: root);
        await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path, costUsd: 0.04m, parent: mid);

        await using var db = CreateContext();
        var detail = await CreateService(db).GetAsync(root.Id, CancellationToken.None);

        detail.Summary.CostUsd.ShouldBe(0.01m, "the row's own cost is unchanged");
        detail.Summary.SubtreeCostUsd.ShouldBe(0.07m, "0.01 + 0.02 + 0.04 across two levels");
        detail.Summary.ChildCount.ShouldBe(1, "child count is direct children only");
    }

    [Test]
    public async Task list_subtree_cost_keeps_a_scope_excluded_child_and_drops_filtered_rows()
    {
        // ListAsync at 2b471b21c rolled up candidates: the rows left after status, specialist,
        // since and land-pending. Scope partitioned that set afterwards, so a scope-excluded
        // child still counted. A child removed by those earlier filters did not.
        using var workspace = new TempWorkspace();
        var projectX = Guid.NewGuid();
        var projectY = Guid.NewGuid();
        var windowStart = DateTime.UtcNow.AddHours(-1);

        var root = await SeedTaskAsync(AgentTaskKind.Orchestrator, workspace.Path, costUsd: 1.00m);
        var inScope = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 0.20m, parent: root);
        var scopeExcluded = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 0.40m, parent: root);
        var grandchild = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 0.08m, parent: scopeExcluded);
        var statusExcluded = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 0.80m, parent: root,
            status: AgentTaskStatus.Failed);
        var specialist = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 1.60m, parent: root,
            role: AgentTaskRole.Check);
        var windowExcluded = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, costUsd: 3.20m, parent: root,
            status: AgentTaskStatus.Succeeded);

        await using (var db = CreateContext())
        {
            var now = DateTime.UtcNow;
            db.Projects.Add(new Project
            {
                Id = projectX,
                Name = "card1622-x-" + projectX.ToString("N"),
                GitRepositoryUrl = "https://example.test/card1622-" + projectX.ToString("N") + ".git",
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            });
            db.Projects.Add(new Project
            {
                Id = projectY,
                Name = "card1622-y-" + projectY.ToString("N"),
                GitRepositoryUrl = "https://example.test/card1622-" + projectY.ToString("N") + ".git",
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            });
            var rows = await db.AgentTasks.Where(t => t.RootTaskId == root.Id).ToListAsync();
            foreach (var row in rows)
                row.ProjectId = row.Id == scopeExcluded.Id ? projectY : projectX;
            (await db.AgentTasks.SingleAsync(t => t.Id == statusExcluded.Id)).CompletedAt =
                windowStart.AddMinutes(10);
            (await db.AgentTasks.SingleAsync(t => t.Id == windowExcluded.Id)).CompletedAt =
                windowStart.AddHours(-2);
            await db.SaveChangesAsync();
        }

        await using var read = CreateContext();
        var listed = await CreateService(read).ListAsync(
            root.Id,
            statuses: [AgentTaskStatus.Queued, AgentTaskStatus.Working, AgentTaskStatus.Succeeded],
            includeChecks: false,
            since: windowStart,
            scope: new AgentTaskScopeRequest(projectX, null, AgentTaskUnscopedMode.Exclude),
            ct: CancellationToken.None);

        listed.Items.Select(t => t.Id).OrderBy(id => id).ShouldBe(
            new[] { root.Id, inScope.Id, grandchild.Id }.OrderBy(id => id));
        listed.Excluded.Total.ShouldBe(1, "only the other project is withheld after the candidate filters");

        var listedRoot = listed.Items.Single(t => t.Id == root.Id);
        listedRoot.CostUsd.ShouldBe(1.00m);
        listedRoot.SubtreeCostUsd.ShouldBe(1.68m, "1.00 + 0.20 + the scope-excluded 0.40 + grandchild 0.08");
        listedRoot.ChildCount.ShouldBe(2, "the scope-excluded child is a direct child; filtered rows are not");
        listed.Items.Single(t => t.Id == inScope.Id).SubtreeCostUsd.ShouldBe(0.20m);
        listed.Items.Single(t => t.Id == grandchild.Id).SubtreeCostUsd.ShouldBe(0.08m);
    }

    // ---- completion-note poll provenance ---------------------------------------------------

    [Test]
    public async Task a_parent_session_poll_of_a_settled_task_stamps_the_result_hash()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded,
            result: "Landed the change.", parentSessionId: parentSessionId);

        await using var db = CreateContext();
        await CreateService(db).GetAsync(task.Id, CancellationToken.None, parentSessionId);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.LastPolledResultHash.ShouldBe(DelegationNoteDigest.Compute(task.Result));
        stored.LastPolledResultAt.ShouldNotBeNull();
    }

    [Test]
    public async Task a_poll_of_an_unsettled_task_stamps_nothing()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working,
            result: "Still working.", parentSessionId: Guid.NewGuid());

        await using var db = CreateContext();
        await CreateService(db).GetAsync(task.Id, CancellationToken.None, task.ParentSessionId);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.LastPolledResultHash.ShouldBeNull();
        stored.LastPolledResultAt.ShouldBeNull();
    }

    [Test]
    public async Task a_token_less_poll_stamps_nothing()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded,
            result: "Landed the change.", parentSessionId: Guid.NewGuid());

        await using var db = CreateContext();
        await CreateService(db).GetAsync(task.Id, CancellationToken.None);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.LastPolledResultHash.ShouldBeNull();
        stored.LastPolledResultAt.ShouldBeNull();
    }

    [Test]
    public async Task a_poll_by_a_session_that_is_not_the_parent_stamps_nothing()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded,
            result: "Landed the change.", parentSessionId: Guid.NewGuid());

        await using var db = CreateContext();
        await CreateService(db).GetAsync(task.Id, CancellationToken.None, Guid.NewGuid());

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.LastPolledResultHash.ShouldBeNull();
        stored.LastPolledResultAt.ShouldBeNull();
    }

    [Test]
    public async Task a_poll_does_not_bump_the_concurrency_token_or_publish()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded,
            result: "Landed the change.", parentSessionId: parentSessionId);
        var events = new MockEventBus();

        await using var db = CreateContext();
        await CreateService(db, eventBus: events).GetAsync(task.Id, CancellationToken.None, parentSessionId);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.ConcurrencyToken.ShouldBe(task.ConcurrencyToken);
        events.PublishedEvents.Count.ShouldBe(0);
    }

    [Test]
    public async Task a_failed_task_hashes_its_failure_reason()
    {
        using var workspace = new TempWorkspace();
        var parentSessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed,
            failureReason: "The test environment did not start.", parentSessionId: parentSessionId);

        await using var db = CreateContext();
        await CreateService(db).GetAsync(task.Id, CancellationToken.None, parentSessionId);

        await using var verify = CreateContext();
        var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
        stored.LastPolledResultHash.ShouldBe(DelegationNoteDigest.Compute(task.FailureReason));
        stored.LastPolledResultAt.ShouldNotBeNull();
    }

    [Test]
    public async Task cancelling_a_queued_task_settles_it()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path);

        await using var db = CreateContext();
        var summary = await CreateService(db).CancelAsync(task.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Canceled);
    }

    [Test]
    public async Task a_settled_task_cannot_be_cancelled_twice()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded);

        await using var db = CreateContext();

        await Should.ThrowAsync<ConflictException>(
            () => CreateService(db).CancelAsync(task.Id, CancellationToken.None));
    }

    [Test]
    public async Task cancelling_a_running_task_stops_its_delegate()
    {
        // A cancel that only relabels the row leaves a Claude running against the run's cost
        // ceiling while the board claims the work stopped.
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: sessionId);

        await using var db = CreateContext();
        var stopper = new RecordingSessionStopper();
        await CreateService(db, stopper: stopper).CancelAsync(task.Id, CancellationToken.None);

        stopper.Killed.ShouldBe([sessionId]);
    }

    [Test]
    public async Task a_task_still_cancels_when_its_session_is_already_gone()
    {
        // The runner losing a session must not strand the task as un-cancellable.
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: Guid.NewGuid());

        await using var db = CreateContext();
        var stopper = new RecordingSessionStopper { Throws = new InvalidOperationException("session gone") };
        var summary = await CreateService(db, stopper: stopper).CancelAsync(task.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Canceled);
    }

    // ---- CARD-0537 S3: cancel retires only what the task owned ------------------------------

    [Test]
    public async Task cancelling_a_queued_follow_up_keeps_the_shared_pool_agent_and_its_incidents()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(),
                AgentId = agentId,
                Kind = AgentIncidentKind.TranscriptBoundByDiscovery,
                Severity = AlertSeverity.Info,
                Message = "bound by discovery",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var blocked = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Blocked, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(blocked.Id, agentId, cs);
        var followUp = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Queued, connectionString: cs);
        await PinTaskAgentAsync(followUp.Id, agentId, cs);

        await using var cancelDb = CreateContext(cs);
        var stopper = new RecordingSessionStopper();
        var summary = await CreateService(cancelDb, stopper: stopper)
            .CancelAsync(followUp.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Canceled);
        stopper.Killed.ShouldBeEmpty();
        await using var verify = CreateContext(cs);
        var kept = await verify.Agents.SingleAsync(a => a.Id == agentId);
        kept.Status.ShouldBe(AgentStatus.Running);
        (await verify.AgentIncidents.CountAsync(i => i.AgentId == agentId)).ShouldBe(1);
    }

    [Test]
    public async Task cancelling_a_queued_follow_up_on_a_warm_agent_leaves_it_for_the_janitor()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        DateTime idleSince;
        await using (var db = CreateContext(cs))
            idleSince = (await db.Agents.SingleAsync(a => a.Id == agentId)).PoolIdleSince!.Value;

        var followUp = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Queued, connectionString: cs);
        await PinTaskAgentAsync(followUp.Id, agentId, cs);

        await using var cancelDb = CreateContext(cs);
        await CreateService(cancelDb).CancelAsync(followUp.Id, CancellationToken.None);

        await using var verify = CreateContext(cs);
        var agent = await verify.Agents.SingleAsync(a => a.Id == agentId);
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldBe(idleSince);
    }

    [Test]
    public async Task cancelling_a_running_task_keeps_its_agent_while_another_open_task_pins_it()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        AgentStatus beforeStatus;
        await using (var db = CreateContext(cs))
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId);
            agent.Status = AgentStatus.Running;
            beforeStatus = agent.Status;
            await db.SaveChangesAsync();
        }

        var running = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(running.Id, agentId, cs);
        var followUp = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Queued, connectionString: cs);
        await PinTaskAgentAsync(followUp.Id, agentId, cs);

        await using var cancelDb = CreateContext(cs);
        var stopper = new RecordingSessionStopper();
        await CreateService(cancelDb, stopper: stopper).CancelAsync(running.Id, CancellationToken.None);

        stopper.Killed.ShouldBe([sessionId]);
        await using var verify = CreateContext(cs);
        var kept = await verify.Agents.SingleAsync(a => a.Id == agentId);
        kept.Status.ShouldBe(beforeStatus);
        (await verify.AgentTasks.SingleAsync(t => t.Id == followUp.Id)).Status
            .ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task cancelling_the_sole_owner_still_retires_the_pool_agent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded, connectionString: cs);
        await PinTaskAgentAsync(prior.Id, agentId, cs);
        var running = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(running.Id, agentId, cs);

        await using var cancelDb = CreateContext(cs);
        await CreateService(cancelDb).CancelAsync(running.Id, CancellationToken.None);

        await using var verify = CreateContext(cs);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse();
    }

    [Test]
    public async Task retrying_an_ephemeral_task_keeps_an_agent_another_task_pins()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var failed = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, sessionId: sessionId,
            connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == failed.Id);
            row.AgentId = agentId;
            row.Ephemeral = true;
            await db.SaveChangesAsync();
        }

        var followUp = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Queued, connectionString: cs);
        await PinTaskAgentAsync(followUp.Id, agentId, cs);

        await using var retryDb = CreateContext(cs);
        var summary = await CreateService(retryDb).RetryAsync(failed.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Queued);
        var stored = await retryDb.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == failed.Id);
        stored.AgentId.ShouldBeNull();
        await using var verify = CreateContext(cs);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeTrue();
    }

    [Test]
    public async Task retrying_a_sole_owner_ephemeral_task_retires_its_pool_agent()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded, connectionString: cs);
        await PinTaskAgentAsync(prior.Id, agentId, cs);
        var failed = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, sessionId: sessionId,
            connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == failed.Id);
            row.AgentId = agentId;
            row.Ephemeral = true;
            await db.SaveChangesAsync();
        }

        await using var retryDb = CreateContext(cs);
        var summary = await CreateService(retryDb).RetryAsync(failed.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Queued);
        summary.AgentId.ShouldBeNull();
        summary.AgentSessionId.ShouldBeNull();
        await using var verify = CreateContext(cs);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse();
    }

    // ---- CARD-0691 D-3: a pool row is removed only once its session is terminal ---------------

    [Test]
    public async Task RemoveEphemeralAgentAsync_marks_a_live_session_row_idle_instead_of_deleting_it()
    {
        // The overdue-deadline and dead-session writers fail the task WITHOUT a kill and then call
        // this; deleting the row there left the session running with no owner at all.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        await MarkAgentWorkingOnAsync(agentId, sessionId, cs);
        var failed = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(failed.Id, agentId, cs);

        await using (var db = CreateContext(cs))
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == failed.Id);
            await CreateService(db).RemoveEphemeralAgentAsync(task, agentId, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var verify = CreateContext(cs);
        var agent = await verify.Agents.SingleOrDefaultAsync(a => a.Id == agentId);
        agent.ShouldNotBeNull("the session is still Running, so the row is its only owner");
        agent.Status.ShouldBe(AgentStatus.Idle);
        agent.PoolIdleSince.ShouldNotBeNull("left for the janitor");
        agent.PoolReservedForRootTaskId.ShouldBeNull();
    }

    [Test]
    public async Task RemoveEphemeralAgentAsync_removes_the_row_when_the_session_is_terminal()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Stopped, cs);
        await MarkAgentWorkingOnAsync(agentId, sessionId, cs);
        var failed = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(failed.Id, agentId, cs);

        await using (var db = CreateContext(cs))
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == failed.Id);
            await CreateService(db).RemoveEphemeralAgentAsync(task, agentId, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var verify = CreateContext(cs);
        (await verify.Agents.AnyAsync(a => a.Id == agentId)).ShouldBeFalse();
    }

    private static async Task MarkAgentWorkingOnAsync(Guid agentId, Guid sessionId, string cs)
    {
        await using var db = CreateContext(cs);
        await db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Status, AgentStatus.Running)
            .SetProperty(a => a.PoolIdleSince, (DateTime?)null)
            .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));
    }

    // ---- workspace defaults: an orchestrator owns something ---------------------------------

    [Test]
    public async Task an_unspecified_orchestrator_gets_its_own_worktree()
    {
        // It fans out writers, so it must own something — here, a worktree in the caller's repo.
        using var repo = new ScratchGitRepo("antiphon-task-ws");
        await repo.CommitFileAsync("README.md", "base\n");

        await using var db = CreateContext();
        var created = await CreateService(db, workspace: RealGit()).CreateAsync(
            NewRequest("own the upgrade", kind: AgentTaskKind.Orchestrator),
            ManualCaller(repo.Path),
            CancellationToken.None);

        created.Warning.ShouldBeNull();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id))
            .Workspace.ShouldBe(WorkspaceMode.Worktree);
    }

    [Test]
    public async Task forcing_an_orchestrator_into_its_callers_directory_is_honoured_but_warned()
    {
        // Explicit choices win — but the caller hears about the risk AT CREATION, when it can
        // still reconsider, not from a timeline after the collision.
        using var workspace = new TempWorkspace();

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest("orchestrate in place", kind: AgentTaskKind.Orchestrator) with
            {
                Workspace = WorkspaceMode.Shared,
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        created.Warning.ShouldNotBeNull();
        created.Warning!.ShouldContain("overwrite each other");
        (await db.AgentTaskEvents.AsNoTracking()
                .AnyAsync(e => e.AgentTaskId == created.Id && e.Type == AgentTaskEventType.Warning))
            .ShouldBeTrue("the timeline records what the caller was told");
    }

    [Test]
    public async Task a_child_of_a_worktree_parent_merges_into_the_parents_task_branch()
    {
        // Integration once per level: a sub-orchestrator in a worktree collects its children's work
        // on ITS branch and merges one level up when the subtree is done. If children targeted the
        // parent's TARGET instead, a dozen workers would race to integrate against a moving branch.
        using var repo = new ScratchGitRepo("antiphon-task-inherit");
        await repo.CommitFileAsync("README.md", "base\n");

        var parent = await SeedTaskAsync(AgentTaskKind.Orchestrator, repo.Path);
        await using (var setup = CreateContext())
        {
            var row = await setup.AgentTasks.SingleAsync(t => t.Id == parent.Id);
            row.RepoPath = repo.Path;
            row.WorktreeBranch = "feat/card-task-parent";
            row.MergeTargetRef = "master";
            parent = row;
            await setup.SaveChangesAsync();
        }

        await using var db = CreateContext();
        var created = await CreateService(db, workspace: RealGit()).CreateAsync(
            NewRequest("write the docs half"),
            new AgentTaskService.Caller(parent, Guid.NewGuid(), repo.Path),
            CancellationToken.None);

        var child = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        child.MergeTargetRef.ShouldBe("feat/card-task-parent", "children integrate into the parent's branch, not past it");
    }

    // ---- follow-up: same agent, same context -------------------------------------------------

    [Test]
    public async Task a_follow_up_pins_the_prior_tasks_agent_and_inherits_its_context()
    {
        // The point of a follow-up is the agent's CONTEXT — so it must land on that agent, in
        // that agent's directory, at that agent's tier (the model is already running; a role
        // policy cannot change it mid-session).
        using var workspace = new TempWorkspace();
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded);
        await PinTaskAgentAsync(prior.Id, agentId);

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            // Role says Code (fable by policy) — the agent's tier must win anyway.
            NewRequest("now add the edge cases", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        task.AgentId.ShouldBe(agentId);
        task.WorkingDirectory.ShouldBe(workspace.Path);
        task.ModelLevel.ShouldBe(AgentModelLevel.Low, "the running model IS the tier");
        task.Workspace.ShouldBe(WorkspaceMode.Shared);
        task.Ephemeral.ShouldBeFalse("pinned — a requeue must go back to the same agent");
        created.FollowUpMessage.ShouldBe("follow-up on the live agent");
    }

    [Test]
    public async Task a_follow_up_on_a_retired_agent_degrades_to_a_fresh_delegate_with_inherited_context()
    {
        using var workspace = new TempWorkspace();
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded,
            result: "Changed the service and committed abc123.");
        await PinTaskAgentAsync(prior.Id, Guid.NewGuid()); // an agent that no longer exists

        await using var db = CreateContext();
        var storedPrior = await db.AgentTasks.SingleAsync(task => task.Id == prior.Id);
        storedPrior.Goal = "Implement the settled-task path.";
        storedPrior.AgentKind = AgentKind.Grok;
        storedPrior.ModelLevel = AgentModelLevel.Low;
        storedPrior.RepoPath = workspace.Path;
        storedPrior.WorktreePath = workspace.Path;
        storedPrior.WorktreeBranch = "feat/prior-work";
        var parentSessionId = Guid.NewGuid();
        await SeedParentSessionAsync(db, parentSessionId, workspace.Path);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(),
            AgentSessionId = parentSessionId,
            SourceTaskId = prior.Id,
            Body = "completion note",
            NoteHeader = $"[task {DelegationReportFormatter.Short(prior.Id)} done] git=uncommitted:2 · drift=server · overlapping-running=12345678",
            Status = QueuedMessageStatus.Sent,
            Sequence = 1,
            Origin = QueuedMessageOrigin.Delegation,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var created = await CreateService(db).CreateAsync(
            NewRequest("Follow up from the report.", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = prior.Id.ToString("D"),
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var fresh = await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == created.Id);
        fresh.AgentId.ShouldBeNull("the retired agent must not be revived or pinned");
        fresh.WorkingDirectory.ShouldBe(workspace.Path, "a degraded follow-up uses normal fresh-dispatch resolution");
        fresh.Workspace.ShouldBe(WorkspaceMode.Worktree, "a retired Shared predecessor takes the fresh Worktree default");
        fresh.WorktreeBaseRequestedRef.ShouldBeNull();
        fresh.AgentKind.ShouldBe(AgentKind.ClaudeCode, "the prior session's program does not constrain a fresh delegate");
        fresh.ModelLevel.ShouldBe(AgentModelLevel.Frontier, "the prior session's tier does not constrain a fresh delegate");
        fresh.Goal.ShouldStartWith("--- inherited context from settled task");
        fresh.Goal.ShouldContain("Implement the settled-task path.");
        fresh.Goal.ShouldContain("Changed the service and committed abc123.");
        fresh.Goal.ShouldContain("git=uncommitted:2");
        fresh.Goal.ShouldContain("drift=server");
        fresh.Goal.ShouldContain("overlapping-running=12345678");
        fresh.Goal.ShouldContain(workspace.Path);
        fresh.Goal.ShouldContain("feat/prior-work");
        fresh.Goal.ShouldContain("Prior card binding:");
        fresh.Goal.ShouldEndWith("Follow up from the report.");
        created.FollowUpMessage.ShouldBe("agent retired - fresh delegate with inherited context");
    }

    // CARD-0644 review repair / CARD-0636. A retired Worktree predecessor has no live checkout.
    // Omission must not fall through to Shared in the caller's tree; an explicit Shared still may.
    [Test]
    public async Task retired_worktree_follow_up_omitted_workspace_is_refused()
    {
        using var callerCheckout = new TempWorkspace();
        using var agentCheckout = new TempWorkspace();
        const string tip = "feat/card-task-prior0644";
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, callerCheckout.Path, status: AgentTaskStatus.Succeeded,
            result: "Committed on the task branch.");
        await PinTaskAgentAsync(prior.Id, Guid.NewGuid());

        await using var db = CreateContext();
        var storedPrior = await db.AgentTasks.SingleAsync(task => task.Id == prior.Id);
        storedPrior.Workspace = WorkspaceMode.Worktree;
        storedPrior.WorktreeBranch = tip;
        await db.SaveChangesAsync();

        var title = "refused-retired-follow-up-" + Guid.NewGuid().ToString("N");
        var reserved = WorkspaceReservationKey.ForTask(null, callerCheckout.Path, null, null);
        var refused = await Should.ThrowAsync<ValidationException>(() => CreateService(db).CreateAsync(
            NewRequest("continue the branch", role: AgentTaskRole.Code) with
            {
                Title = title,
                FollowUpOnTask = prior.Id.ToString("D"),
            },
            ManualCaller(callerCheckout.Path),
            CancellationToken.None));

        refused.Code.ShouldBe("follow_up_source_unavailable");
        var message = string.Join(" ", refused.Errors[nameof(CreateAgentTaskRequest.FollowUpOnTask)]);
        message.ShouldContain(DelegationReportFormatter.Short(prior.Id));
        message.ShouldContain(tip, Case.Sensitive);
        message.ShouldContain("--start-ref", Case.Sensitive);
        // Shared antiphon_test. The refusal must store nothing of this request.
        var own = db.AgentTasks.Where(t => t.Title == title);
        (await own.AnyAsync()).ShouldBeFalse();
        (await db.AgentTaskEvents.AnyAsync(e => own.Any(t => t.Id == e.AgentTaskId))).ShouldBeFalse();
        (await db.WorkspaceUseReservations.AnyAsync(r =>
            r.CanonicalPath == reserved.CanonicalPath
            || r.CommonDirectory == reserved.CommonDirectory
            || r.CommonDirectory == reserved.CanonicalPath
            || own.Any(t => r.TaskId == t.Id))).ShouldBeFalse();

        var shared = await CreateService(db).CreateAsync(
            NewRequest("share the caller checkout on purpose", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = prior.Id.ToString("D"),
                Workspace = WorkspaceMode.Shared,
            },
            ManualCaller(callerCheckout.Path),
            CancellationToken.None);
        shared.Warning.ShouldNotBeNull().ShouldContain("does not continue");
        var sharedRow = await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == shared.Id);
        sharedRow.Workspace.ShouldBe(WorkspaceMode.Shared);
        sharedRow.WorkingDirectory.ShouldBe(callerCheckout.Path);
        sharedRow.WorktreeBaseRequestedRef.ShouldBeNull();

        // A live agent whose checkout is the predecessor worktree, not the caller, still continues there.
        var liveAgentId = await SeedPoolAgentAsync(agentCheckout.Path, AgentModelLevel.Low);
        var livePrior = await SeedTaskAsync(
            AgentTaskKind.Worker, callerCheckout.Path, status: AgentTaskStatus.Succeeded);
        await PinTaskAgentAsync(livePrior.Id, liveAgentId);
        await using (var liveDb = CreateContext())
        {
            var liveStored = await liveDb.AgentTasks.SingleAsync(task => task.Id == livePrior.Id);
            liveStored.Workspace = WorkspaceMode.Worktree;
            liveStored.WorktreeBranch = "feat/card-task-live0644";
            liveStored.WorktreePath = agentCheckout.Path;
            await liveDb.SaveChangesAsync();
        }

        // The predecessor worktree sits outside the caller's directory, the way a real task
        // worktree does, so it has to be an allowed root or resolution rejects it first.
        var continued = await CreateService(db, [agentCheckout.Path]).CreateAsync(
            NewRequest("keep going on the live agent", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(livePrior.Id),
            },
            ManualCaller(callerCheckout.Path),
            CancellationToken.None);
        var continuedRow = await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == continued.Id);
        continuedRow.Workspace.ShouldBe(WorkspaceMode.Shared);
        continuedRow.WorkingDirectory.ShouldBe(agentCheckout.Path);
        continuedRow.AgentId.ShouldBe(liveAgentId);

        // A live agent parked in the caller's checkout keeps that process. The retired case above
        // is the one that must not become Shared there.
        var callerAgentId = await SeedPoolAgentAsync(callerCheckout.Path, AgentModelLevel.Low);
        var callerPrior = await SeedTaskAsync(
            AgentTaskKind.Worker, callerCheckout.Path, status: AgentTaskStatus.Succeeded);
        await PinTaskAgentAsync(callerPrior.Id, callerAgentId);
        var callerStored = await db.AgentTasks.SingleAsync(task => task.Id == callerPrior.Id);
        callerStored.Workspace = WorkspaceMode.Worktree;
        callerStored.WorktreeBranch = "feat/card-task-caller0644";
        await db.SaveChangesAsync();
        var kept = await CreateService(db).CreateAsync(
            NewRequest("keep the live caller checkout", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(callerPrior.Id),
            },
            ManualCaller(callerCheckout.Path),
            CancellationToken.None);
        var keptRow = await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == kept.Id);
        keptRow.Workspace.ShouldBe(WorkspaceMode.Shared);
        keptRow.WorkingDirectory.ShouldBe(callerCheckout.Path);
        keptRow.AgentId.ShouldBe(callerAgentId);
        kept.FollowUpMessage.ShouldBe("follow-up on the live agent");
    }

    [Test]
    public async Task a_follow_up_on_a_task_that_never_ran_degrades_to_a_fresh_delegate()
    {
        using var workspace = new TempWorkspace();
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed,
            result: "The launch failed before a delegate started.");

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest("Try this with a new delegate.", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var fresh = await db.AgentTasks.AsNoTracking().SingleAsync(task => task.Id == created.Id);
        fresh.AgentId.ShouldBeNull();
        fresh.Workspace.ShouldBe(WorkspaceMode.Worktree);
        fresh.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        fresh.ModelLevel.ShouldBe(AgentModelLevel.Frontier);
        fresh.Goal.ShouldStartWith("--- inherited context from settled task");
        fresh.Goal.ShouldContain("The launch failed before a delegate started.");
        fresh.Goal.ShouldContain("[No completion header was recorded.]");
        created.FollowUpMessage.ShouldBe("agent retired - fresh delegate with inherited context");
    }

    // ---- CARD-0537 S2: create refuses a follow-up onto a Blocked agent ----------------------

    [Test]
    public async Task a_follow_up_onto_an_agent_parked_on_a_blocked_task_is_refused()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded, connectionString: cs);
        await PinTaskAgentAsync(prior.Id, agentId, cs);
        var blocked = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Blocked, sessionId: sessionId,
            connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == blocked.Id);
            row.AgentId = agentId;
            row.DispatchedAt = DateTime.UtcNow.AddMinutes(-5);
            row.CompletedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await using var createDb = CreateContext(cs);
        var before = await createDb.AgentTasks.CountAsync();
        var agentName = (await createDb.Agents.SingleAsync(a => a.Id == agentId)).Name;
        var ex = await Should.ThrowAsync<ConflictException>(
            () => CreateService(createDb).CreateAsync(
                NewRequest("now add the edge cases") with
                {
                    FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
                },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Code.ShouldBe("follow_up_agent_blocked");
        ex.Message.ShouldContain(DelegationReportFormatter.Short(blocked.Id));
        ex.Message.ShouldContain(agentName);
        ex.Message.ShouldContain("delegate reply");
        (await createDb.AgentTasks.CountAsync()).ShouldBe(before);
    }

    [Test]
    public async Task names_cancel_when_the_blocked_tasks_session_is_dead()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Stopped, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded, connectionString: cs);
        await PinTaskAgentAsync(prior.Id, agentId, cs);
        var blocked = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Blocked, sessionId: sessionId,
            connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == blocked.Id);
            row.AgentId = agentId;
            row.CompletedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await using var createDb = CreateContext(cs);
        var ex = await Should.ThrowAsync<ConflictException>(
            () => CreateService(createDb).CreateAsync(
                NewRequest("retry on the parked agent") with
                {
                    FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
                },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Code.ShouldBe("follow_up_agent_blocked");
        ex.Message.ShouldContain("/cancel");
        ex.Message.ShouldContain("inherited context");
        ex.Message.ShouldNotContain("delegate reply");
    }

    [Test]
    public async Task a_follow_up_on_a_prior_task_that_is_itself_blocked_is_refused()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Blocked, sessionId: sessionId,
            connectionString: cs);
        await using (var db = CreateContext(cs))
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == prior.Id);
            row.AgentId = agentId;
            row.CompletedAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await using var createDb = CreateContext(cs);
        var ex = await Should.ThrowAsync<ConflictException>(
            () => CreateService(createDb).CreateAsync(
                NewRequest("follow the blocked prior") with
                {
                    FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
                },
                ManualCaller(workspace.Path),
                CancellationToken.None));
        ex.Code.ShouldBe("follow_up_agent_blocked");
        ex.Message.ShouldContain(DelegationReportFormatter.Short(prior.Id));
        ex.Message.ShouldContain("delegate reply");
    }

    [Test]
    public async Task a_follow_up_behind_a_working_task_still_queues()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var cs = schema.ConnectionString;
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low, cs);
        var sessionId = await SeedLiveSessionAsync(workspace.Path, SessionStatus.Running, cs);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded, connectionString: cs);
        await PinTaskAgentAsync(prior.Id, agentId, cs);
        var working = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: sessionId,
            connectionString: cs);
        await PinTaskAgentAsync(working.Id, agentId, cs);

        await using var db = CreateContext(cs);
        var created = await CreateService(db).CreateAsync(
            NewRequest("next slice on the live agent") with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        created.Status.ShouldBe(AgentTaskStatus.Queued);
        created.FollowUpMessage.ShouldBe("follow-up on the live agent");
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        stored.AgentId.ShouldBe(agentId);
    }

    // ---- CARD-0272 S2: role → orchestration stage, FollowUpOfTaskId -------------------------

    [Test]
    [Arguments(AgentTaskRole.Review, OrchestrationStage.Review)]
    [Arguments(AgentTaskRole.Test, OrchestrationStage.Verify)]
    [Arguments(AgentTaskRole.Merge, OrchestrationStage.Rebase)]
    [Arguments(AgentTaskRole.Deploy, OrchestrationStage.Deploy)]
    public async Task role_defaults_to_its_orchestration_stage(
        AgentTaskRole role, OrchestrationStage expected)
    {
        using var workspace = new TempWorkspace();
        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest("run the stage", role: role),
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        stored.Stage.ShouldBe(expected);
        stored.FollowUpOfTaskId.ShouldBeNull();
    }

    [Test]
    public async Task a_code_task_has_no_stage_by_default()
    {
        using var workspace = new TempWorkspace();
        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest("write it", role: AgentTaskRole.Code),
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        stored.Stage.ShouldBeNull();
    }

    [Test]
    public async Task OnAgent_defaults_stage_to_FollowUp_and_sets_FollowUpOfTaskId()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded);
        await PinTaskAgentAsync(prior.Id, agentId);

        await using var db = CreateContext();
        var created = await CreateService(db).CreateAsync(
            NewRequest("now add the edge cases", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);

        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        stored.Stage.ShouldBe(OrchestrationStage.FollowUp);
        stored.FollowUpOfTaskId.ShouldBe(prior.Id);
    }

    [Test]
    public async Task an_explicit_Stage_wins_over_the_role_and_follow_up_defaults()
    {
        using var workspace = new TempWorkspace();
        var agentId = await SeedPoolAgentAsync(workspace.Path, AgentModelLevel.Low);
        var prior = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Succeeded);
        await PinTaskAgentAsync(prior.Id, agentId);

        await using var db = CreateContext();
        var debug = await CreateService(db).CreateAsync(
            NewRequest("verify the diagnosis", role: AgentTaskRole.Debug) with
            {
                Stage = OrchestrationStage.Verify,
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == debug.Id))
            .Stage.ShouldBe(OrchestrationStage.Verify);

        var followUp = await CreateService(db).CreateAsync(
            NewRequest("ask again", role: AgentTaskRole.Code) with
            {
                FollowUpOnTask = DelegationReportFormatter.Short(prior.Id),
                Stage = OrchestrationStage.Review,
            },
            ManualCaller(workspace.Path),
            CancellationToken.None);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == followUp.Id);
        stored.Stage.ShouldBe(OrchestrationStage.Review, "explicit -Stage wins over -OnAgent → FollowUp");
        stored.FollowUpOfTaskId.ShouldBe(prior.Id);
    }

    // ---- short ids: the id the caller actually has -------------------------------------------

    [Test]
    public async Task a_short_id_resolves_to_its_task()
    {
        // The completion note says "[task 7f3a2b91 done]" — that 8-char short id is the ONLY id
        // the calling agent ever sees, so -Reply and -OnAgent must accept it.
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path);

        await using var db = CreateContext();
        var resolved = await CreateService(db).ResolveTaskIdAsync(
            DelegationReportFormatter.Short(task.Id), CancellationToken.None);

        resolved.ShouldBe(task.Id);
    }

    [Test]
    public async Task an_unknown_short_id_is_a_clean_not_found()
    {
        await using var db = CreateContext();
        await Should.ThrowAsync<NotFoundException>(
            () => CreateService(db).ResolveTaskIdAsync("ffffffff", CancellationToken.None));
    }

    [Test]
    public async Task garbage_is_rejected_as_neither_kind_of_id()
    {
        await using var db = CreateContext();
        await Should.ThrowAsync<ValidationException>(
            () => CreateService(db).ResolveTaskIdAsync("not-an-id", CancellationToken.None));
    }

    private static async Task<Guid> SeedPoolAgentAsync(
        string directory, AgentModelLevel level, string? connectionString = null)
    {
        var agent = new Agent
        {
            Id = Guid.NewGuid(),
            Name = $"task-{Guid.NewGuid():N}"[..13],
            Slug = $"pool-{Guid.NewGuid():N}"[..13],
            WorkingDirectory = directory,
            Details = "Warm pool delegate.",
            Status = AgentStatus.Idle,
            ModelLevel = level,
            IsPoolDelegate = true,
            PoolIdleSince = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext(connectionString);
        db.Agents.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task PinTaskAgentAsync(Guid taskId, Guid agentId, string? connectionString = null)
    {
        await using var db = CreateContext(connectionString);
        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.AgentId = agentId;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedLiveSessionAsync(
        string directory, SessionStatus status, string? connectionString = null)
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext(connectionString);
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = status,
            Cwd = directory,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return sessionId;
    }

    // ---- retry and escalation --------------------------------------------------------------

    [Test]
    public async Task retrying_a_failed_task_requeues_it_at_the_same_tier()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, level: AgentModelLevel.Medium);

        await using var db = CreateContext();
        var prior = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        prior.RecoveredAt = DateTime.UtcNow;
        prior.RepliedAt = DateTime.UtcNow;
        prior.RepliedAtSequence = 3;
        prior.ReportNudgedAt = DateTime.UtcNow;
        prior.ReportNudgedSequence = 3;
        prior.ReportNudgeMessageId = Guid.NewGuid();
        await db.SaveChangesAsync();
        var summary = await CreateService(db).RetryAsync(task.Id, CancellationToken.None);

        summary.Status.ShouldBe(AgentTaskStatus.Queued);
        summary.ModelLevel.ShouldBe(AgentModelLevel.Medium, "a retry is the same work, not a bigger model");
        summary.Attempt.ShouldBe(2);
        summary.RecoveredAt.ShouldBeNull("a new attempt cannot inherit the prior settlement's provenance");
        summary.RepliedAt.ShouldBeNull();
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        stored.RepliedAt.ShouldBeNull();
        stored.RepliedAtSequence.ShouldBeNull();
        stored.ReportNudgedAt.ShouldBeNull();
        stored.ReportNudgedSequence.ShouldBeNull();
        stored.ReportNudgeMessageId.ShouldBeNull();
    }

    [Test]
    public async Task a_requeued_task_gets_a_fresh_token()
    {
        // The raw token is consumed by the dispatch that injects it into the delegate's env, so a
        // requeued task without a new one launches a delegate that cannot call back at all — and a
        // sub-orchestrator that cannot call back cannot delegate.
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Orchestrator, workspace.Path, status: AgentTaskStatus.Failed);

        await using var db = CreateContext();
        var service = CreateService(db);
        await service.RetryAsync(task.Id, CancellationToken.None);

        AgentTaskService.RawTokens.TryGetValue(task.Id, out var raw).ShouldBeTrue();
        var stored = await db.AgentTasks.AsNoTracking().FirstAsync(t => t.Id == task.Id);
        stored.TokenHash.ShouldBe(AgentTaskService.HashToken(raw!));

        // And it authenticates as this task, which is what the delegate's callback depends on.
        var caller = await service.AuthenticateAsync(raw, CancellationToken.None);
        caller.Task!.Id.ShouldBe(task.Id);
    }

    [Test]
    public async Task a_queued_task_cannot_be_retried()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(AgentTaskKind.Worker, workspace.Path);

        await using var db = CreateContext();

        var ex = await Should.ThrowAsync<ConflictException>(
            () => CreateService(db).RetryAsync(task.Id, CancellationToken.None));
        ex.Message.ShouldContain("has not run yet");
    }

    [Test]
    public async Task retrying_a_running_task_stops_the_delegate_first()
    {
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Working, sessionId: sessionId);

        await using var db = CreateContext();
        var stopper = new RecordingSessionStopper();
        var summary = await CreateService(db, stopper: stopper).RetryAsync(task.Id, CancellationToken.None);

        stopper.Killed.ShouldBe([sessionId], "two delegates on one task would both report back");
        summary.AgentSessionId.ShouldBeNull("the next dispatch assigns a fresh session");
    }

    [Test]
    [Arguments(AgentModelLevel.Low, AgentModelLevel.Medium)]
    [Arguments(AgentModelLevel.Medium, AgentModelLevel.High)]
    [Arguments(AgentModelLevel.High, AgentModelLevel.Frontier)]
    public async Task escalating_moves_one_rung_up_the_ladder(AgentModelLevel from, AgentModelLevel to)
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, level: from);

        await using var db = CreateContext();
        var summary = await CreateService(db).EscalateAsync(task.Id, null, CancellationToken.None);

        summary.ModelLevel.ShouldBe(to);
        summary.EscalatedFrom.ShouldBe(from, "the chip shows the ladder, not just where it ended up");
        summary.Status.ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task escalating_from_the_top_of_the_ladder_is_refused()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path,
            status: AgentTaskStatus.Failed, level: AgentModelLevel.Frontier);

        await using var db = CreateContext();

        var ex = await Should.ThrowAsync<ConflictException>(
            () => CreateService(db).EscalateAsync(task.Id, null, CancellationToken.None));
        ex.Message.ShouldContain("top of the ladder");
    }

    [Test]
    public async Task escalating_a_queued_task_changes_its_tier_without_spending_an_attempt()
    {
        // Bumping a task before it starts is not a second try — it is the first one, at a
        // different tier.
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, level: AgentModelLevel.Medium);

        await using var db = CreateContext();
        var summary = await CreateService(db).EscalateAsync(task.Id, null, CancellationToken.None);

        summary.ModelLevel.ShouldBe(AgentModelLevel.High);
        summary.Attempt.ShouldBe(1);
        summary.Status.ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task an_explicit_escalation_target_must_be_a_higher_tier()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, level: AgentModelLevel.High);

        await using var db = CreateContext();

        // Downgrading through "escalate" would silently make work cheaper than the caller asked for.
        await Should.ThrowAsync<ConflictException>(
            () => CreateService(db).EscalateAsync(task.Id, AgentModelLevel.Low, CancellationToken.None));
    }

    [Test]
    public async Task the_next_attempt_carries_what_the_last_one_found()
    {
        // Escalation that restarts cold just pays a higher tier to rediscover the same dead end.
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path,
            status: AgentTaskStatus.Failed, level: AgentModelLevel.High,
            result: "Could not reproduce; the failure only appears under load.");

        await using var db = CreateContext();
        await CreateService(db).EscalateAsync(task.Id, null, CancellationToken.None);

        var requeued = await db.AgentTasks.AsNoTracking().FirstAsync(t => t.Id == task.Id);
        var brief = DelegationReportFormatter.BuildBrief(requeued, new DelegationSettings());

        brief.ShouldContain("previous attempt");
        brief.ShouldContain("only appears under load");
        brief.ShouldContain("opus", Case.Insensitive);
        brief.ShouldContain("fable", Case.Insensitive);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static async Task<AgentTask> SeedFailedEmptyStopAsync(
        string workingDirectory,
        string goal,
        AgentKind agentKind,
        Guid? parentSessionId = null,
        AgentTaskFailureCode failureCode = AgentTaskFailureCode.StoppedBeforeFirstPrompt)
    {
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker,
            workingDirectory,
            status: AgentTaskStatus.Failed,
            role: AgentTaskRole.Code,
            parentSessionId: parentSessionId);
        await using var db = CreateContext();
        var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        row.Goal = goal;
        row.AgentKind = agentKind;
        row.FailureCode = failureCode;
        row.FailureReason = $"{failureCode}: prior launch or completion failed";
        row.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task SeedParentSessionAsync(AppDbContext db, Guid sessionId, string cwd)
    {
        var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "repeat-guard-parent",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = cwd,
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
    }

    // ---- CARD-0547 D-4: the requeue guard ---------------------------------------------------------

    private static async Task<(Guid Id, string Digest, DateTime At)> SeedObligationAsync(Guid taskId, int minutesAgo)
    {
        var id = Guid.NewGuid();
        var digest = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
        await using var db = CreateContext();
        db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = id, AgentTaskId = taskId, Type = AgentTaskEventType.CommitRecoveryStarted, Detail = digest, At = at,
        });
        await db.SaveChangesAsync();
        return (id, digest, at);
    }

    [Test]
    public async Task retrying_a_task_with_a_pending_commit_recovery_obligation_is_refused_before_the_delegate_is_stopped()
    {
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Dispatched, sessionId: sessionId);
        try
        {
            var (eventId, digest, at) = await SeedObligationAsync(task.Id, minutesAgo: 5);
            var stopper = new RecordingSessionStopper();

            await using (var db = CreateContext())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => CreateService(db, stopper: stopper).RetryAsync(task.Id, CancellationToken.None));
                ex.Code.ShouldBe("commit_recovery_pending");
                ex.Message.ShouldContain("abandonCommitRecovery=true");
                ex.Extensions!["obligationEventId"].ShouldBe(eventId);
                ex.Extensions["settlement"].ShouldBe(digest);
                ((DateTime)ex.Extensions["startedAt"]!).ShouldBe(at, TimeSpan.FromSeconds(1));
                ((DateTime)ex.Extensions["holdExpiresAt"]!).ShouldBe(at.AddMinutes(720), TimeSpan.FromSeconds(1));
            }

            stopper.Killed.ShouldBeEmpty("the refusal precedes StopDelegateAsync");
            await using var verify = CreateContext();
            var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
            stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
            stored.Attempt.ShouldBe(1);
            stored.AgentSessionId.ShouldBe(sessionId);
            (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.CommitRecoveryAbandoned))
                .ShouldBeFalse();
        }
        finally
        {
            await DeleteTaskTreeAsync(task.Id);
        }
    }

    [Test]
    public async Task retrying_with_abandonCommitRecovery_requeues_and_records_the_abandonment()
    {
        using var workspace = new TempWorkspace();
        var sessionId = Guid.NewGuid();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Dispatched, sessionId: sessionId);
        try
        {
            var (eventId, _, _) = await SeedObligationAsync(task.Id, minutesAgo: 5);
            var stopper = new RecordingSessionStopper();

            await using (var db = CreateContext())
                await CreateService(db, stopper: stopper).RetryAsync(task.Id, CancellationToken.None, abandonCommitRecovery: true);

            await using var verify = CreateContext();
            var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
            stored.Status.ShouldBe(AgentTaskStatus.Queued);
            stored.Attempt.ShouldBe(2);
            stopper.Killed.ShouldBe([sessionId]);
            var abandoned = await verify.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.CommitRecoveryAbandoned);
            abandoned.Detail.ShouldStartWith($"{eventId:D} requeue:Retried: ");
            abandoned.Detail.ShouldContain("Retried at");
            (await verify.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == task.Id && e.Type == AgentTaskEventType.Retried)).ShouldBeTrue();
            (await CommitRecoveryObligations.LoadUnresolvedAsync(new CommitRecoveryObligationsStore(verify), task.Id, CancellationToken.None)).ShouldBeEmpty();
        }
        finally
        {
            await DeleteTaskTreeAsync(task.Id);
        }
    }

    [Test]
    public async Task escalating_a_task_with_a_pending_commit_recovery_obligation_is_refused_the_same_way()
    {
        using var workspace = new TempWorkspace();
        var task = await SeedTaskAsync(
            AgentTaskKind.Worker, workspace.Path, status: AgentTaskStatus.Failed, level: AgentModelLevel.Medium);
        try
        {
            await SeedObligationAsync(task.Id, minutesAgo: 5);

            await using (var db = CreateContext())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => CreateService(db).EscalateAsync(task.Id, null, CancellationToken.None));
                ex.Code.ShouldBe("commit_recovery_pending");
            }

            await using var verify = CreateContext();
            var stored = await verify.AgentTasks.SingleAsync(t => t.Id == task.Id);
            stored.ModelLevel.ShouldBe(AgentModelLevel.Medium);
            stored.Attempt.ShouldBe(1);
        }
        finally
        {
            await DeleteTaskTreeAsync(task.Id);
        }
    }

    private static async Task DeleteTaskTreeAsync(params Guid[] ids)
    {
        var taskIds = ids.Where(id => id != Guid.Empty).Distinct().ToArray();
        await using var db = CreateContext();
        await db.AgentTaskEvents.Where(e => taskIds.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
        await db.SessionQueuedMessages.Where(m => m.SourceTaskId != null && taskIds.Contains(m.SourceTaskId.Value))
            .ExecuteDeleteAsync();
        await db.AgentTasks.Where(t => taskIds.Contains(t.Id)).ExecuteDeleteAsync();
        await db.AgentSessions.Where(s => taskIds.Contains(s.Id)).ExecuteDeleteAsync();
    }

    private static CreateAgentTaskRequest NewRequest(
        string goal,
        AgentTaskKind kind = AgentTaskKind.Worker,
        AgentTaskRole role = AgentTaskRole.Custom,
        AgentModelLevel? level = null) =>
        new(Goal: goal, Kind: kind, Role: role, ModelLevel: level);

    private static AgentTaskService.Caller ManualCaller(string directory) => new(null, null, directory);

    private static async Task<AgentTask> SeedTaskAsync(
        AgentTaskKind kind,
        string workingDirectory,
        int depth = 0,
        decimal costUsd = 0m,
        AgentTaskStatus status = AgentTaskStatus.Queued,
        AgentTask? parent = null,
        AgentModelLevel level = AgentModelLevel.High,
        AgentTaskRole role = AgentTaskRole.Custom,
        Guid? sessionId = null,
        string? result = null,
        Guid? parentSessionId = null,
        string? failureReason = null,
        string? connectionString = null)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = parent?.RootTaskId ?? id,
            ParentTaskId = parent?.Id,
            Depth = parent is null ? depth : parent.Depth + 1,
            Title = $"Seeded {kind}",
            Goal = "Seeded goal.",
            Kind = kind,
            Role = role,
            ModelLevel = level,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = workingDirectory,
            Status = status,
            CostUsd = costUsd,
            AgentSessionId = sessionId,
            ParentSessionId = parentSessionId,
            Result = result,
            FailureReason = failureReason,
            CreatedAt = DateTime.UtcNow,
        };

        await using var db = CreateContext(connectionString);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    // Most of this class only needs a checkout to exist. Workspaces have unique paths, so tests share one fake.
    private static readonly FakeRepoToplevel Git = new();

    /// <summary>The production resolver, for the tests whose outcome is git's own answer about the directory.</summary>
    private static DelegationWorkspaceResolver RealGit() => new(NullLogger<DelegationWorkspaceResolver>.Instance);

    private static AgentTaskService CreateService(
        AppDbContext db,
        IReadOnlyList<string>? allowedRoots = null,
        RecordingSessionStopper? stopper = null,
        MockEventBus? eventBus = null,
        DelegationWorkspaceResolver? workspace = null)
    {
        var settings = new DelegationSettings
        {
            MaxDepth = 5,
            MaxTasksPerRoot = 40,
            MaxCostUsdPerRoot = 5.00m,
            AllowedRoots = allowedRoots?.ToList() ?? [],
        };
        return new AgentTaskService(
            new AgentTaskStore(db),
            workspace ?? Git.CreateResolver(),
            Options.Create(settings),
            eventBus ?? new MockEventBus(),
            // CARD-0691 D-3: the default stopper ends the session like the real one, so a pool row
            // whose kill took is removed; pass a bare RecordingSessionStopper for "did not take".
            stopper ?? new RecordingSessionStopper { StopsSessionsIn = db.Database.GetConnectionString() },
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);
    }

    private static AppDbContext CreateContext(string? connectionString = null) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    /// <summary>
    /// A real directory. By default <see cref="Git"/> reports it as a checkout so an omitted workspace,
    /// which has been Worktree since CARD-0644, has a toplevel to branch. Pass gitRepository: false
    /// only when the test is about a directory that is not a repository.
    /// </summary>
    private sealed class TempWorkspace : IDisposable
    {
        private readonly FakeRepoToplevel.Checkout? _checkout;

        public string Path { get; }

        public TempWorkspace(bool gitRepository = true)
        {
            if (gitRepository)
            {
                _checkout = Git.CreateCheckout("antiphon-task-test");
                Path = _checkout.Path;
            }
            else
            {
                Path = Directory.CreateTempSubdirectory("antiphon-task-test").FullName;
            }
        }

        public void Dispose()
        {
            if (_checkout is not null)
            {
                _checkout.Dispose();
                return;
            }

            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a delegate's stray file lock must not fail the test */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}
