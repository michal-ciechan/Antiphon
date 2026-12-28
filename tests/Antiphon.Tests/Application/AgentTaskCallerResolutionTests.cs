using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// What a request with NO delegation token is allowed to do (CARD-0020 S1). It used to inherit
/// <c>Directory.GetCurrentDirectory()</c> — the SERVER PROCESS's own cwd — which produced two
/// failures that were both silent to the caller: the server's own folder was authorised as a
/// working directory without anyone naming it, and that folder's PARENT (the repo root) was refused
/// as "outside the allowed roots" with advice to edit config the caller did not need to edit. Both
/// were reproduced live against the running server on 2026-08-20.
///
/// <para>The fix is a refusal, not a wider boundary: <c>Delegation:AllowedRoots</c> is a security
/// control, and widening it to cure an ergonomics bug trades a silent failure for a silent
/// authorisation.</para>
/// </summary>
[Category("Integration")]
public class AgentTaskCallerResolutionTests
{
    [Test]
    public async Task C2851_only_a_standing_orchestrator_can_grant_landing_and_attempts_keep_it()
    {
        var ct = CancellationToken.None;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var checkout = new FakeRepoToplevel().CreateCheckout("c2851");
        var service = CreateService(db, checkout);
        var (token, hash) = AgentTaskService.NewToken();
        var sessionId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        db.Agents.Add(new Agent { Id = agentId, Name = "caller", Slug = "caller", PersistentSessionId = sessionId.ToString() });
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId, StandingAgentId = agentId, DelegationTokenHash = hash, Cwd = checkout.Path,
            DefinitionName = "caller", Status = SessionStatus.Running, StartedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        var request = new CreateAgentTaskRequest("publish tested work", MayPushMaster: true);
        var ordinary = await service.AuthenticateAsync(token, ct);
        foreach (var caller in new[] { ordinary, new AgentTaskService.Caller(null, null, checkout.Path),
            new AgentTaskService.Caller(null, null, checkout.Path, CapabilityId: Guid.NewGuid()) })
            await Should.ThrowAsync<ForbiddenException>(() => service.CreateAsync(request, caller, ct));
        (await db.AgentTasks.AnyAsync(ct)).ShouldBeFalse();

        db.AgentBundleAttachments.Add(new AgentBundleAttachment { AgentId = agentId, BundleKey = InstructionBundles.Orchestrator });
        await db.SaveChangesAsync(ct);
        var orchestrator = await service.AuthenticateAsync(token, ct);
        foreach (var incompatible in new[]
        {
            request with { Workspace = WorkspaceMode.ReadOnly }, request with { Workspace = WorkspaceMode.Shared },
            request with { CommitOnSettle = "Never" }, request with { Role = AgentTaskRole.Review },
            request with { MergeTargetRef = "release" },
        })
            (await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(incompatible, orchestrator, ct)))
                .Code.ShouldBe("master_push_mode");
        var created = await service.CreateAsync(request, orchestrator, ct);
        db.ChangeTracker.Clear();
        (await service.GetAsync(created.Id, ct)).MayPushMaster.ShouldBeTrue();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == created.Id, ct);
        task.MayPushMaster.ShouldBe(true);
        task.AgentSessionId = sessionId;
        task.Status = AgentTaskStatus.Working;
        await db.SaveChangesAsync(ct);
        await Should.ThrowAsync<ForbiddenException>(() => service.CreateAsync(request, orchestrator, ct));
        task.AgentSessionId = null;
        task.Status = AgentTaskStatus.Failed;
        await db.SaveChangesAsync(ct);
        await service.RetryAsync(task.Id, ct);
        db.ChangeTracker.Clear();
        (await service.GetAsync(task.Id, ct)).MayPushMaster.ShouldBeTrue();
        await service.RerouteAsync(task.Id, AgentKind.Codex, AgentModelLevel.High, ct);
        db.ChangeTracker.Clear();
        var rerouted = await service.GetAsync(task.Id, ct);
        rerouted.Summary.AgentKind.ShouldBe(AgentKind.Codex);
        rerouted.MayPushMaster.ShouldBeTrue();
    }

    [Test]
    public async Task C2851_a_delegated_orchestrator_may_create_children_but_cannot_pass_on_landing()
    {
        var ct = CancellationToken.None;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var checkout = new FakeRepoToplevel().CreateCheckout("c2851");
        var service = CreateService(db, checkout);
        var (token, hash) = AgentTaskService.NewToken();
        var id = Guid.NewGuid();
        var parent = new AgentTask
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Orchestrator, MayPushMaster = true,
            WorkingDirectory = checkout.Path, TokenHash = hash, Status = AgentTaskStatus.Working,
        };
        db.AgentTasks.Add(parent);
        await db.SaveChangesAsync(ct);
        var caller = await service.AuthenticateAsync(token, ct);
        var request = new CreateAgentTaskRequest("child");
        var child = await service.CreateAsync(request, caller, ct);
        (await service.GetAsync(child.Id, ct)).MayPushMaster.ShouldBeFalse();
        var grant = request with { MayPushMaster = true };
        await Should.ThrowAsync<ForbiddenException>(() => service.CreateAsync(grant, caller, ct));
        parent.Kind = AgentTaskKind.Worker;
        await db.SaveChangesAsync(ct);
        await Should.ThrowAsync<ForbiddenException>(() => service.CreateAsync(grant, caller, ct));
        (await db.AgentTasks.CountAsync(t => t.ParentTaskId == id, ct)).ShouldBe(1);
    }

    [Test]
    public async Task a_request_with_no_token_inherits_no_directory()
    {
        // The no-token branch returns before it ever touches the service, which is why it can be
        // asserted without one — and is exactly the branch that used to reach for the process cwd.
        var caller = await AgentTaskEndpoints.ResolveCallerAsync(
            new DefaultHttpContext(), service: null!, CancellationToken.None);

        caller.WorkingDirectory.ShouldBe(
            string.Empty, "a token-less caller has no directory to inherit — least of all the server's");
        caller.Task.ShouldBeNull();
        caller.SessionId.ShouldBeNull("no session means no reply routing, which is the other half of S1");
        caller.MayDelegate.ShouldBeTrue("the manual/UI path still creates tasks");
    }

    [Test]
    public async Task a_status_poll_with_an_unknown_token_stays_unattributed()
    {
        var (service, _) = CreateService();
        var http = new DefaultHttpContext();
        http.Request.Headers[AgentTaskEndpoints.TokenHeader] = "stale-token";

        var caller = await AgentTaskEndpoints.ResolvePollingCallerAsync(http, service, CancellationToken.None);

        caller.ShouldBeNull("GET /{id} remains a public status read when a stale token is present");
    }

    [Test]
    public async Task a_capability_caller_is_the_stored_grantor()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-c407-cap");
        try
        {
            var (service, _) = CreateService(allowedRoots: [root.FullName]);
            var capabilityId = Guid.NewGuid();
            var created = await service.CreateAsync(
                new CreateAgentTaskRequest(
                    Goal: "capability policy",
                    Role: AgentTaskRole.Deploy,
                    WorkingDirectory: root.FullName,
                    InternalDecisionPolicy: InternalDecisionFixtures.Sample(), Workspace: WorkspaceMode.Shared),
                new AgentTaskService.Caller(null, null, root.FullName, capabilityId, "gym-stat"),
                CancellationToken.None);

            try
            {
                await using var verify = CreateContext();
                var stored = InternalDecisionPolicy.ReadStored(
                    (await verify.AgentTasks.SingleAsync(t => t.Id == created.Id)).InternalDecisionPolicyJson!);
                stored.GrantedBy.Kind.ShouldBe("capability");
                stored.GrantedBy.CapabilityId.ShouldBe(capabilityId);
                stored.GrantedBy.CapabilityName.ShouldBe("gym-stat");
            }
            finally
            {
                await DeleteTaskAsync(created.Id);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    public async Task a_token_less_request_with_no_directory_is_refused_and_told_why()
    {
        var (service, _) = CreateService();

        var ex = await Should.ThrowAsync<ValidationException>(
            () => service.CreateAsync(Request(directory: null), NoTokenCaller, CancellationToken.None));

        // The old behaviour authorised the server's own folder here and returned 201. The reason a
        // caller reads is the FIELD error, not the exception's generic "validation errors occurred".
        var detail = Detail(ex);
        detail.ShouldContain("none to inherit");
        detail.ShouldContain(
            "X-Antiphon-Task-Token",
            customMessage: "the refusal must name the thing the caller is missing");
    }

    [Test]
    public async Task a_token_less_request_into_an_allowed_root_succeeds_and_says_no_reply_is_routed()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-c20-root");
        try
        {
            var (service, _) = CreateService(allowedRoots: [root.FullName]);

            var created = await service.CreateAsync(
                Request(directory: root.FullName), NoTokenCaller, CancellationToken.None);

            try
            {
                created.NoReplyRouting.ShouldBeTrue(
                    "no token means no parent task and no parent session, so nothing is routed back");

                await using var verify = CreateContext();
                var task = await verify.AgentTasks.SingleAsync(t => t.Id == created.Id);
                task.ReplyTo.ShouldBe(AgentTaskReplyTo.None);
                task.WorkingDirectory.ShouldBe(root.FullName, "the caller's explicit directory, not the server's");
            }
            finally
            {
                await DeleteTaskAsync(created.Id);
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    public async Task a_token_less_request_outside_the_roots_is_told_it_inherits_nothing()
    {
        // The live 422 said only "Add it to Delegation:AllowedRoots to permit it", which reads as
        // "your path is wrong" and sends an agent to edit a security boundary.
        var stranger = Directory.CreateTempSubdirectory("antiphon-c20-stranger");
        try
        {
            var (service, _) = CreateService();

            var ex = await Should.ThrowAsync<ValidationException>(
                () => service.CreateAsync(
                    Request(directory: stranger.FullName), NoTokenCaller, CancellationToken.None));

            var detail = Detail(ex);
            detail.ShouldContain("outside the allowed roots");
            detail.ShouldContain("Delegation:AllowedRoots");
            detail.ShouldContain(
                "inherits NOTHING",
                customMessage: "say WHY the caller has no root of its own, not just which rule it broke");
        }
        finally
        {
            stranger.Delete(true);
        }
    }

    [Test]
    public async Task the_token_path_is_unchanged_it_inherits_and_routes_a_reply()
    {
        var callerDirectory = Directory.CreateTempSubdirectory("antiphon-c20-caller");
        try
        {
            var (service, sessionId) = CreateService(withSession: true);
            // What AuthenticateAsync builds for a session-scoped token: no parent task, a parent
            // session, and the caller's own directory as the implicit root.
            var caller = new AgentTaskService.Caller(null, sessionId, callerDirectory.FullName);

            var created = await service.CreateAsync(
                Request(directory: null), caller, CancellationToken.None);

            try
            {
                created.NoReplyRouting.ShouldBeFalse("a session-scoped caller gets its report back");

                await using var verify = CreateContext();
                var task = await verify.AgentTasks.SingleAsync(t => t.Id == created.Id);
                task.ReplyTo.ShouldBe(AgentTaskReplyTo.Session);
                task.ParentSessionId.ShouldBe(sessionId);
                task.WorkingDirectory.ShouldBe(
                    callerDirectory.FullName,
                    "inheriting from a REAL caller is the case that must keep working with no roots configured");
            }
            finally
            {
                await DeleteTaskAsync(created.Id);
            }
        }
        finally
        {
            callerDirectory.Delete(true);
        }
    }

    /// <summary>
    /// What the caller actually reads. <c>ValidationException.Message</c> is the generic envelope
    /// ("One or more validation errors occurred."); the sentence that explains the refusal is the
    /// per-field error, which is what reaches the problem-details response.
    /// </summary>
    private static string Detail(ValidationException ex) =>
        string.Join(" ", ex.Errors.SelectMany(e => e.Value));

    private static readonly AgentTaskService.Caller NoTokenCaller = new(null, null, string.Empty);

    private static CreateAgentTaskRequest Request(string? directory) => new(
        Goal: "Do the thing.",
        Kind: AgentTaskKind.Worker,
        Role: AgentTaskRole.Docs,
        Workspace: WorkspaceMode.Shared,
        WorkingDirectory: directory);

    private static AgentTaskService CreateService(AppDbContext db, FakeRepoToplevel.Checkout checkout) =>
        new(new AgentTaskStore(db), checkout.CreateResolver(), Options.Create(new DelegationSettings()),
            new MockEventBus(), new RecordingSessionStopper(), TimeProvider.System, NullLogger<AgentTaskService>.Instance);

    private static (AgentTaskService Service, Guid SessionId) CreateService(
        IReadOnlyList<string>? allowedRoots = null, bool withSession = false)
    {
        var settings = new DelegationSettings();
        if (allowedRoots is not null)
            settings.AllowedRoots = [.. allowedRoots];

        var sessionId = withSession ? SeedSessionAsync().GetAwaiter().GetResult() : Guid.Empty;
        var service = new AgentTaskService(
            new AgentTaskStore(CreateContext()),
            new FakeRepoToplevel().CreateResolver(),
            Options.Create(settings),
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);
        return (service, sessionId);
    }

    private static async Task<Guid> SeedSessionAsync()
    {
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = CreateContext();
        db.AgentSessions.Add(new AgentSession
        {
            Id = sessionId,
            DefinitionName = "fake",
            AgentKind = AgentKind.ClaudeCode,
            Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(),
            Cols = 120,
            Rows = 30,
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now,
        });
        await db.SaveChangesAsync();
        return sessionId;
    }

    /// <summary>
    /// Every row this file creates is deleted again: the delegation sweeps are GLOBAL scans of the
    /// shared test database, and a Queued task left behind is a task somebody else's tick dispatches.
    /// </summary>
    private static async Task DeleteTaskAsync(Guid taskId)
    {
        await using var db = CreateContext();
        await db.AgentTaskEvents.Where(e => e.AgentTaskId == taskId).ExecuteDeleteAsync();
        await db.AgentTasks.Where(t => t.Id == taskId).ExecuteDeleteAsync();
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());
}
