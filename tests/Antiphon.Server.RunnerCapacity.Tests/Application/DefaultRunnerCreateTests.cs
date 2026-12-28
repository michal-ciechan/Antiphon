using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0659 V-1. <c>Delegation:DefaultRunnerId</c> is decided once, inside
/// <see cref="AgentTaskService.CreateAsync"/>, from the RESOLVED shape: an omitted runner on a
/// fresh runner-compatible Worktree task selects the configured runner when it is
/// dispatch-eligible, otherwise the desktop with a durable reason. <c>local</c> is an explicit
/// desktop request persisted as null. The oracle is the saved row and its Created/Warning events
/// read back through a fresh context, never stdout.
/// </summary>
[Category("Integration")]
public sealed class DefaultRunnerCreateTests
{
    [Test]
    public async Task Eligible_worktree_uses_default()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
        await using var db = kit.Context();
        var service = kit.Service(db);

        foreach (var (row, request, expectedKind) in new (string, CreateAgentTaskRequest, AgentKind)[]
                 {
                     ("grok worker, omitted workspace",
                         new CreateAgentTaskRequest("c659 grok worker", Role: AgentTaskRole.Code, AgentKind: AgentKind.Grok),
                         AgentKind.Grok),
                     ("claude worker, explicit worktree",
                         new CreateAgentTaskRequest("c659 claude worker", Role: AgentTaskRole.Code,
                             AgentKind: AgentKind.ClaudeCode, Workspace: WorkspaceMode.Worktree),
                         AgentKind.ClaudeCode),
                     ("claude orchestrator, omitted workspace",
                         new CreateAgentTaskRequest("c659 claude orchestrator", Kind: AgentTaskKind.Orchestrator,
                             Role: AgentTaskRole.Plan, AgentKind: AgentKind.ClaudeCode),
                         AgentKind.ClaudeCode),
                     ("whitespace runner is omission",
                         new CreateAgentTaskRequest("c659 blank runner", Role: AgentTaskRole.Code,
                             AgentKind: AgentKind.ClaudeCode, RunnerId: "   "),
                         AgentKind.ClaudeCode),
                 })
        {
            var created = await service.CreateAsync(request, kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.RunnerId.ShouldBe("server2", row);
            saved.Task.AgentKind.ShouldBe(expectedKind, row);
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, row);
            saved.Task.Status.ShouldBe(AgentTaskStatus.Queued, row);
            saved.Created.ShouldContain(
                "runner source=default requested=unset default=server2 selected=server2 reason=eligible", Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
            saved.Warnings.ShouldBeEmpty(row + ": a successful selection is not a warning");
            created.Warning.ShouldBeNull(row);
        }

        kit.Directory.ResolveCalls.ShouldBe(["server2", "server2", "server2", "server2"]);
    }

    [Test]
    public async Task Unset_default_preserves_behavior()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        foreach (var configured in new string?[] { null, "", "   ", "local", "LOCAL" })
        {
            var row = $"default '{configured ?? "<null>"}'";
            var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: configured);
            await using var db = kit.Context();
            var service = kit.Service(db);

            var created = await service.CreateAsync(
                new CreateAgentTaskRequest("c659 unset " + Guid.NewGuid().ToString("N"), Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode),
                kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.RunnerId.ShouldBeNull(row);
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, row);
            saved.Created.ShouldNotContain("runner source=", Case.Sensitive, row + ": no placement noise when no default is configured");
            saved.Warnings.ShouldBeEmpty(row);
            created.Warning.ShouldBeNull(row);
            kit.Directory.ResolveCalls.ShouldBeEmpty(row + ": an unset default never consults the runner directory");
        }
    }

    [Test]
    public async Task Explicit_local_is_persisted_as_null()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        foreach (var (configured, token) in new (string?, string)[]
                 {
                     ("server2", "local"), ("server2", " Local "), (null, "LOCAL"),
                 })
        {
            var row = $"default '{configured ?? "<null>"}', runnerId '{token}'";
            var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: configured);
            await using var db = kit.Context();
            var service = kit.Service(db);

            var created = await service.CreateAsync(
                new CreateAgentTaskRequest("c659 local " + Guid.NewGuid().ToString("N"), Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode, RunnerId: token),
                kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.RunnerId.ShouldBeNull(row + ": the desktop is stored as null, never the literal sentinel");
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, row);
            saved.Created.ShouldContain(
                $"runner source=explicit-local requested=local default={configured ?? "unset"} selected=local reason=local_requested",
                Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
            saved.Warnings.ShouldBeEmpty(row);
            kit.Directory.ResolveCalls.ShouldBeEmpty(row + ": an explicit desktop request never asks the runner");
        }

        // A Shared Codex desktop request keeps explicit local placement.
        var sharedKit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
        await using var sharedDb = sharedKit.Context();
        var beforeShared = await sharedKit.TaskCountAsync();
        var shared = await sharedKit.Service(sharedDb).CreateAsync(
            new CreateAgentTaskRequest("c659 local shared codex", Role: AgentTaskRole.Code, AgentKind: AgentKind.Codex,
                Workspace: WorkspaceMode.Shared, RunnerId: "local"),
            sharedKit.Caller, CancellationToken.None);
        (await sharedKit.TaskCountAsync()).ShouldBe(beforeShared + 1);
        var sharedSaved = await sharedKit.ReadAsync(shared.Id);
        sharedSaved.Task.Status.ShouldBe(AgentTaskStatus.Queued);
        sharedSaved.Task.AgentKind.ShouldBe(AgentKind.Codex);
        sharedSaved.Task.RunnerId.ShouldBeNull();
        sharedSaved.Task.Workspace.ShouldBe(WorkspaceMode.Shared);
    }

    [Test]
    public async Task Explicit_remote_is_not_replaced_or_fallen_back()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        // The runner is known DOWN: an automatic request would fall back, an explicit one must not.
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2", eligible: false);
        await using var db = kit.Context();
        var service = kit.Service(db);

        var created = await service.CreateAsync(
            new CreateAgentTaskRequest("c659 explicit remote", Role: AgentTaskRole.Code,
                AgentKind: AgentKind.ClaudeCode, RunnerId: " server2 "),
            kit.Caller, CancellationToken.None);

        var saved = await kit.ReadAsync(created.Id);
        saved.Task.RunnerId.ShouldBe("server2", "an explicit runner is operator intent and is admitted while offline");
        saved.Created.ShouldContain(
            "runner source=explicit requested=server2 default=server2 selected=server2 reason=requested", Case.Sensitive);
        DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1);
        saved.Warnings.ShouldBeEmpty();
        kit.Directory.ResolveCalls.ShouldBeEmpty("explicit placement does not ask the readiness gate");

        // A typo is never a fallback, and never replaced by the default.
        var before = await kit.TaskCountAsync();
        foreach (var typo in new[] { "server3", "Server2" })
        {
            var refused = await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(
                new CreateAgentTaskRequest("c659 typo " + typo, Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode, RunnerId: typo),
                kit.Caller, CancellationToken.None));
            refused.Errors.Keys.ShouldContain(nameof(CreateAgentTaskRequest.RunnerId), typo);
        }

        // Out-of-contract identifiers refuse before anything else.
        foreach (var bad in new[] { new string('r', 65), "server\u00072" })
        {
            var refused = await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(
                new CreateAgentTaskRequest("c659 bad id", Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode, RunnerId: bad),
                kit.Caller, CancellationToken.None));
            refused.Errors.Keys.ShouldContain(nameof(CreateAgentTaskRequest.RunnerId));
        }

        (await kit.TaskCountAsync()).ShouldBe(before, "a refused explicit runner inserts nothing");
    }

    [Test]
    public async Task Excluded_shapes_keep_existing_placement()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, defaultRunnerId: "server2");
        var standing = await kit.SeedStandingAgentAsync();
        await using var db = kit.Context();
        var service = kit.Service(db);

        // A prior task on the standing agent (a live process to follow up on), and a prior
        // Shared task whose agent is gone (a retired follow-up that degrades to a fresh Worktree).
        var livePrior = await service.CreateAsync(
            new CreateAgentTaskRequest("c659 live prior", Role: AgentTaskRole.Code, AgentId: standing.Id),
            kit.Caller, CancellationToken.None);
        var retiredPrior = await service.CreateAsync(
            new CreateAgentTaskRequest("c659 retired prior", Role: AgentTaskRole.Code,
                AgentKind: AgentKind.ClaudeCode, Workspace: WorkspaceMode.Shared),
            kit.Caller, CancellationToken.None);

        foreach (var (row, request, reason) in new (string, CreateAgentTaskRequest, string)[]
                 {
                     ("shared", new CreateAgentTaskRequest("c659 shared", Role: AgentTaskRole.Code,
                         AgentKind: AgentKind.ClaudeCode, Workspace: WorkspaceMode.Shared), "workspace_not_worktree"),
                     ("readonly", new CreateAgentTaskRequest("c659 readonly", Role: AgentTaskRole.Review,
                         AgentKind: AgentKind.ClaudeCode, Workspace: WorkspaceMode.ReadOnly), "workspace_not_worktree"),
                     ("agentId", new CreateAgentTaskRequest("c659 agent id", Role: AgentTaskRole.Code,
                         AgentId: standing.Id), "existing_process"),
                     ("agent name", new CreateAgentTaskRequest("c659 agent name", Role: AgentTaskRole.Code)
                         { Agent = standing.Name }, "existing_process"),
                     ("live follow-up", new CreateAgentTaskRequest("c659 live follow", Role: AgentTaskRole.Code,
                         FollowUpOnTask: livePrior.Id.ToString("D")), "existing_process"),
                     ("retired follow-up", new CreateAgentTaskRequest("c659 retired follow", Role: AgentTaskRole.Code,
                         FollowUpOnTask: retiredPrior.Id.ToString("D")), "existing_process"),
                 })
        {
            var created = await service.CreateAsync(request, kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.RunnerId.ShouldBeNull(row);
            // A retired follow-up is a fresh task. Its shape is still existing-process,
            // recorded on the default decision. A live seat overwrites the source token.
            var source = row is "agentId" or "agent name" or "live follow-up" ? "existing-process" : "default";
            saved.Created.ShouldContain(
                $"runner source={source} requested=unset default=server2 selected=local reason={reason}", Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
            saved.Warnings.ShouldNotContain(w => w.Contains("runner", StringComparison.OrdinalIgnoreCase),
                row + ": an excluded shape is not a warning");
            if (row == "retired follow-up")
                saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, "the retired follow-up really did degrade to a fresh Worktree");
        }

        kit.Directory.ResolveCalls.ShouldBeEmpty("an excluded shape is decided before the readiness gate");

        // CARD-0710 D-10: a Codex worker is no longer excluded from the default runner.
        var codex = await service.CreateAsync(
            new CreateAgentTaskRequest("c710 codex worker", Role: AgentTaskRole.Code, AgentKind: AgentKind.Codex),
            kit.Caller, CancellationToken.None);
        var codexSaved = await kit.ReadAsync(codex.Id);
        codexSaved.Task.RunnerId.ShouldBe("server2");
        codexSaved.Task.AgentKind.ShouldBe(AgentKind.Codex);
        codexSaved.Created.ShouldContain(
            "runner source=default requested=unset default=server2 selected=server2 reason=eligible", Case.Sensitive);
    }

    [Test]
    public async Task Fallback_is_durable_and_explained()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        foreach (var (row, kit, reason) in new (string, DefaultRunnerKit, string)[]
                 {
                     ("runner not dispatch-eligible",
                         DefaultRunnerKit.Create(schema.ConnectionString, "server2", eligible: false), "runner_not_dispatch_eligible"),
                     ("unknown configured runner",
                         DefaultRunnerKit.Create(schema.ConnectionString, "server9"), "default_runner_not_enabled"),
                     ("phone-home disabled",
                         DefaultRunnerKit.Create(schema.ConnectionString, "server2", phoneHomeEnabled: false), "default_runner_not_enabled"),
                     ("delegated tasks disabled",
                         DefaultRunnerKit.Create(schema.ConnectionString, "server2", delegatedTasks: false), "runner_tasks_disabled"),
                     ("no runner directory",
                         DefaultRunnerKit.Create(schema.ConnectionString, "server2", withDirectory: false), "runner_directory_unavailable"),
                 })
        {
            await using var db = kit.Context();
            var created = await kit.Service(db).CreateAsync(
                new CreateAgentTaskRequest("c659 fallback " + Guid.NewGuid().ToString("N"), Role: AgentTaskRole.Code,
                    AgentKind: AgentKind.ClaudeCode),
                kit.Caller, CancellationToken.None);

            var saved = await kit.ReadAsync(created.Id);
            saved.Task.RunnerId.ShouldBeNull(row);
            saved.Task.Workspace.ShouldBe(WorkspaceMode.Worktree, row);
            saved.Task.Status.ShouldBe(AgentTaskStatus.Queued, row);
            var expected = $"runner source=default requested=unset default={(row == "unknown configured runner" ? "server9" : "server2")} selected=local reason={reason}";
            saved.Created.ShouldContain(expected, Case.Sensitive, row);
            DefaultRunnerKit.Occurrences(saved.Created, "runner source=").ShouldBe(1, row);
            saved.Warnings.Count(w => w.Contains(reason, StringComparison.Ordinal)).ShouldBe(1, row + ": exactly one Warning event");
            created.Warning.ShouldNotBeNull(row).ShouldContain(reason, Case.Sensitive, row);
        }

        // Only the directory's typed unavailable refusal is a fallback: an arbitrary fault is not
        // permission to run the work on the desktop, and it inserts nothing.
        var faulty = DefaultRunnerKit.Create(schema.ConnectionString, "server2", fault: new InvalidOperationException("boom"));
        await using var faultyDb = faulty.Context();
        var before = await faulty.TaskCountAsync();
        await Should.ThrowAsync<InvalidOperationException>(() => faulty.Service(faultyDb).CreateAsync(
            new CreateAgentTaskRequest("c659 faulty directory", Role: AgentTaskRole.Code, AgentKind: AgentKind.ClaudeCode),
            faulty.Caller, CancellationToken.None));
        (await faulty.TaskCountAsync()).ShouldBe(before);
    }

    [Test]
    public async Task Provider_refusal_does_not_fallback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var kit = DefaultRunnerKit.Create(schema.ConnectionString, "server2", grokProbe: true,
            grokAuth: new RunnerProviderAuthDto("grok", false, null, null, DateTimeOffset.UtcNow, null));
        await using var db = kit.Context();
        var before = await kit.TaskCountAsync();

        var ex = await Should.ThrowAsync<ProviderSignInRequiredException>(() => kit.Service(db).CreateAsync(
            new CreateAgentTaskRequest("c659 logged-out runner", Role: AgentTaskRole.Code, AgentKind: AgentKind.Grok),
            kit.Caller, CancellationToken.None));

        ex.RunnerId.ShouldBe("server2", "the SELECTED runner's store was asked, and its refusal stands");
        kit.Directory.Client.Providers.ShouldBe(["grok"]);
        (await kit.TaskCountAsync()).ShouldBe(before, "a refusal after selection inserts nothing and never re-routes to the desktop");
    }
}
