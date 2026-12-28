using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0213 S2: <c>POST /api/agents/{id}/attach-herdr</c> success, restamp, R1–R3, R12,
/// runner-refusal passthrough, and Stop-on-attached leaves the fake pane's process alive.
/// </summary>
[Category("Integration")]
[NotInParallel]
public class AgentAttachHerdrTests
{
    [Test]
    [Arguments(false)] [Arguments(true)]
    public async Task Attach_binds_the_native_id_running_with_origin_attached(bool held)
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);

            if (held)
            {
                await using var seed = CreateContext();
                seed.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = agent.Id,
                    HerdrFailureHeldAt = DateTime.UtcNow, HerdrConsecutiveFailures = 3,
                    LastHerdrFailureKind = HerdrSupervisionFailureKind.DetectTimeout,
                    Suspended = true, LivenessLatchedAt = DateTime.UtcNow });
                await seed.SaveChangesAsync();
            }

            var detail = await harness.Control.AttachPaneAsync(
                agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            detail.Status.ShouldBe(AgentStatus.Running);
            detail.PersistentSessionId.ShouldBe(nativeId.ToString("D"));
            detail.LiveSession.ShouldNotBeNull();
            detail.LiveSession!.Id.ShouldBe(nativeId);
            detail.LiveSession.Status.ShouldBe(SessionStatus.Running);
            detail.LiveSession.HerdrOrigin.ShouldBe(HerdrPaneOrigins.Attached);

            await using (var db = CreateContext())
            {
                var row = await db.AgentSessions.SingleAsync(s => s.Id == nativeId);
                row.Status.ShouldBe(SessionStatus.Running);
                row.StandingAgentId.ShouldBe(agent.Id);
                row.ComposedBundleStamp.ShouldBeNull();
                row.CardId.ShouldBeNull();
                var queued = await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == nativeId);
                queued.ShouldBe(0);
                if (held)
                {
                    var state = await db.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                    state.HerdrFailureHeldAt.ShouldNotBeNull();
                    state.Suspended.ShouldBeFalse();
                    state.LivenessLatchedAt.ShouldBeNull();
                }
            }

            fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.send_text")
                .ShouldBeFalse("attach types nothing — no remote-control, no launch note");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    [Arguments("owned")] [Arguments("foreign-stamp")] [Arguments("conflicting-legacy")] [Arguments("pool")] [Arguments("worktree")]
    public async Task Restamps_the_agents_own_stopped_row_with_the_same_id(string shape)
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);

            await using (var db = CreateContext())
            {
                var now = DateTime.UtcNow.AddHours(-1);
                db.AgentSessions.Add(new AgentSession
                {
                    Id = nativeId,
                    DefinitionName = "grok",
                    AgentKind = AgentKind.Grok,
                    SessionBackend = SessionBackend.Herdr,
                    Status = SessionStatus.Stopped,
                    Cwd = cwd,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = now,
                    StartedAt = now,
                    LastSeenAt = now,
                    EndedAt = now,
                    ExitCode = 0,
                    RestartFailureKind = RestartFailureKind.Infrastructure,
                    InteractiveLaunchCompletedAt = now,
                });
                var row = await db.Agents.SingleAsync(a => a.Id == agent.Id);
                row.PersistentSessionId = nativeId.ToString("D");
                if (shape == "pool") row.IsPoolDelegate = true;
                if (shape == "foreign-stamp") db.AgentSessions.Local.Single(s => s.Id == nativeId).StandingAgentId = Guid.NewGuid();
                if (shape == "conflicting-legacy")
                {
                    var foreign = new Agent { Id = Guid.NewGuid(), Name = "Foreign", Slug = $"foreign-{Guid.NewGuid():N}",
                        WorkingDirectory = cwd, CreatedAt = now, UpdatedAt = now };
                    db.Agents.Add(foreign);
                    db.AgentIncidents.Add(new AgentIncident { Id = Guid.NewGuid(), AgentId = foreign.Id, SessionId = nativeId,
                        Kind = AgentIncidentKind.Crash, Message = "Historical foreign owner", CreatedAt = now });
                }
                if (shape == "worktree")
                {
                    var card = StandingSessionSelectionTests.SeedCard(db, tempRoot);
                    var tree = new Worktree { Id = Guid.NewGuid(), CardId = card.Id, Path = cwd, RepoPath = cwd,
                        Branch = "synthetic", CreatedAt = now, LastTouchedAt = now };
                    db.Worktrees.Add(tree); db.AgentSessions.Local.Single(s => s.Id == nativeId).WorktreeId = tree.Id;
                }
                await db.SaveChangesAsync();
            }

            if (shape is "foreign-stamp" or "conflicting-legacy" or "worktree" or "pool")
            {
                (await Should.ThrowAsync<ConflictException>(() => harness.Control.AttachPaneAsync(
                    agent.Id, new AttachHerdrPaneRequest(pane.PaneId), default))).Code.ShouldBe(HerdrProblemTypes.SessionIdTaken);
                await using var verify = CreateContext();
                (await verify.AgentSessions.FindAsync(nativeId))!.Status.ShouldBe(SessionStatus.Stopped);
                fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.send_text").ShouldBeFalse();
                return;
            }
            var detail = await harness.Control.AttachPaneAsync(
                agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);
            detail.LiveSession!.Id.ShouldBe(nativeId);

            await using (var db = CreateContext())
            {
                (await db.AgentSessions.CountAsync(s => s.Cwd == cwd)).ShouldBe(1);
                var row = await db.AgentSessions.SingleAsync(s => s.Id == nativeId);
                row.Status.ShouldBe(SessionStatus.Running);
                row.RestartFailureKind.ShouldBeNull();
                row.InteractiveLaunchCompletedAt.ShouldBeNull();
                row.StandingAgentId.ShouldBe(shape == "pool" ? null : agent.Id);
                row.EndedAt.ShouldBeNull();
            }
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C0167_attaching_a_pool_delegate_marks_its_provider_projection_unknown()
    {
        // CARD-0167 S3 repair 2 (Review 6c08cd4b R1): an adopted pane's process was launched by
        // someone else with an environment Antiphon never saw. Keeping the row's old stamp would
        // let the warm pool match a process whose routing nobody knows, so the stamp becomes the
        // unknown marker, which no task's projection equals (not even "none").
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            // Through the harness scope's own context: it already tracks this row (see
            // CreateGrokHerdrAgentAsync), and the service's FOR UPDATE read resolves to that instance.
            var scoped = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await scoped.Agents.SingleAsync(a => a.Id == agent.Id);
            row.IsPoolDelegate = true;
            row.PoolProviderProjectionJson = null;
            await scoped.SaveChangesAsync();

            await harness.Control.AttachPaneAsync(agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            await using var verify = CreateContext();
            var stored = await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.Id);
            stored.PoolProviderProjectionJson.ShouldBe(ProviderEndpointLayers.UnknownPoolProjection);
            var unscoped = new AgentTask { AgentKind = AgentKind.Grok, InheritedLaunchEnvJson = "{}" };
            AgentTaskDispatcher.InheritedEnvMatchesPool(
                    stored, unscoped, ProviderEndpoint.NoEndpoints, new LlmEnvInheritanceSettings().Names)
                .ShouldBeFalse("an adopted process's routing is unknown, so it matches no task");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C1491_adoption_clears_stale_claude_effort()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake, connectionString: schema.ConnectionString);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            // Through the harness scope's own context: it already tracks this row (see
            // CreateGrokHerdrAgentAsync), and the service's FOR UPDATE read resolves to that instance.
            var scoped = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await scoped.Agents.SingleAsync(a => a.Id == agent.Id);
            row.IsPoolDelegate = true;
            row.PoolClaudeEffort = "xhigh";
            await scoped.SaveChangesAsync();

            await harness.Control.AttachPaneAsync(agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            await using var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var stored = await verify.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.Id);
            stored.PoolClaudeEffort.ShouldBeNull();
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Test]
    public async Task Refuses_non_herdr_agent_and_unmapped_kinds()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            var pty = await harness.Agents.CreateAsync(
                new CreateAgentRequest($"CARD0213-pty-{Guid.NewGuid():N}"[..40], cwd, SessionBackend: SessionBackend.PtyHost),
                CancellationToken.None);

            var ptyEx = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(pty.Id, new AttachHerdrPaneRequest("w2:p3"), CancellationToken.None));
            ptyEx.Code.ShouldBe(HerdrProblemTypes.Refused);

            var herdr = await CreateGrokHerdrAgentAsync(harness, cwd);
            var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Agents.SingleAsync(a => a.Id == herdr.Id);
            row.Kind = AgentKind.Raw;
            await db.SaveChangesAsync();

            var rawEx = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(herdr.Id, new AttachHerdrPaneRequest("w2:p3"), CancellationToken.None));
            rawEx.Code.ShouldBe("herdr_refused");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Refuses_when_a_live_session_exists()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            await harness.Control.AttachPaneAsync(
                agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(
                    agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None));
            ex.Code.ShouldBe(HerdrProblemTypes.SessionActive);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Refuses_when_runner_lacks_attach_capability()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake, advertiseAttach: false);
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(agent.Id, new AttachHerdrPaneRequest("w2:p3"), CancellationToken.None));
            ex.Code.ShouldBe(HerdrProblemTypes.Refused);
            ex.Message.ShouldContain("herdr-attach");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Native_id_owned_elsewhere_is_refused()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            var other = await CreateGrokHerdrAgentAsync(harness, cwd, nameSuffix: "other");

            await using (var db = CreateContext())
            {
                var now = DateTime.UtcNow;
                db.AgentSessions.Add(new AgentSession
                {
                    Id = nativeId,
                    DefinitionName = "grok",
                    AgentKind = AgentKind.Grok,
                    SessionBackend = SessionBackend.Herdr,
                    Status = SessionStatus.Stopped,
                    Cwd = cwd,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = now,
                    StartedAt = now,
                    LastSeenAt = now,
                    EndedAt = now,
                });
                var owner = await db.Agents.SingleAsync(a => a.Id == other.Id);
                owner.PersistentSessionId = nativeId.ToString("D");
                await db.SaveChangesAsync();
            }

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(
                    agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None));
            ex.Code.ShouldBe(HerdrProblemTypes.SessionIdTaken);
            ex.Message.ShouldContain(other.Name);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Runner_refusal_fails_the_row_with_the_code()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            var nativeId = Guid.NewGuid();
            using var grok = PinEmptyGrokHome(tempRoot);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(
                    agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None));
            ex.Code.ShouldBe(HerdrProblemTypes.TranscriptNotFound);

            await using var db = CreateContext();
            var row = await db.AgentSessions.SingleAsync(s => s.Id == nativeId);
            row.Status.ShouldBe(SessionStatus.Failed);
            row.FailureReason.ShouldBe(HerdrProblemTypes.TranscriptNotFound);
            row.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task Stop_on_an_attached_agent_leaves_the_pane_process_alive()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            await harness.Control.AttachPaneAsync(
                agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            await harness.Control.StopAsync(agent.Id, CancellationToken.None);

            fake.Workspaces.SelectMany(w => w.Tabs).SelectMany(t => t.Panes)
                .ShouldContain(p => p.PaneId == pane.PaneId);
            fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.close")
                .ShouldBeFalse();

            await using var db = CreateContext();
            var row = await db.AgentSessions.SingleAsync(s => s.Id == nativeId);
            row.Status.ShouldBe(SessionStatus.Stopped);
            var detached = await harness.Runner.GetAsync(nativeId, default);
            detached.AcceptedStartedAt.ShouldBe(row.StartedAt);
            detached.Status.ShouldBe("Exited");
            harness.Runner.KillCalls.ShouldBe(0);

            // The pane process has the same creation time on reattach. A delayed first
            // stop must still miss the replacement binding.
            var original = harness.Runner.LastStopRequest.ShouldNotBeNull();
            original.ExpectedAcceptedStartedAt.ShouldBe(row.StartedAt);
            original.DetachLegacyAttachment.ShouldBeTrue();
            await harness.Control.AttachPaneAsync(agent.Id, new AttachHerdrPaneRequest(pane.PaneId), default);
            var late = await harness.Runner.StopGenerationAsync(nativeId, original, default);
            late.Outcome.ShouldBe("mismatch");
            late.Killed.ShouldBeFalse();
            var current = await harness.Runner.GetAsync(nativeId, default);
            current.Status.ShouldBe("Running");
            current.AcceptedStartedAt.ShouldNotBeNull().ShouldBeGreaterThan(row.StartedAt);
            late.AcceptedStartedAt.ShouldBe(current.AcceptedStartedAt);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    [Arguments(HerdrPaneOrigins.Attached, false)]
    [Arguments(HerdrPaneOrigins.Launched, false)]
    [Arguments(HerdrPaneOrigins.Attached, true)]
    public async Task C2834_Stop_after_runner_restart_detaches_only_an_unbound_attachment(
        string origin, bool replacement)
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Directory.CreateDirectory(Path.Combine(tempRoot, "cwd")).FullName;
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            await harness.Control.AttachPaneAsync(agent.Id, new AttachHerdrPaneRequest(pane.PaneId), default);

            // Restore the legacy wire state through the runner's real adoption path.
            var path = HerdrPaneSidecar.PathFor(Path.Combine(tempRoot, "session-logs"), nativeId);
            var saved = HerdrPaneSidecar.TryLoad(path).ShouldNotBeNull();
            DateTime? generation = replacement ? saved.LaunchedAtUtc.Date.AddDays(1) : null;
            (saved with { Origin = origin, AcceptedStartedAt = generation }).SaveAtomic(path);
            await harness.Runner.SimulateRunnerRestartAsync();
            var adopted = await harness.Runner.GetAsync(nativeId, default);
            adopted.Status.ShouldBe("Running");
            adopted.HerdrOrigin.ShouldBe(origin);
            adopted.AcceptedStartedAt.ShouldBe(generation);

            var strict = await harness.Runner.KillGenerationAsync(nativeId, saved.LaunchedAtUtc, default);
            strict.Outcome.ShouldBe("mismatch");
            strict.Killed.ShouldBeFalse();
            await harness.Control.StopAsync(agent.Id, default);

            var detach = origin == HerdrPaneOrigins.Attached && !replacement;
            await using var db = CreateContext();
            var row = await db.AgentSessions.SingleAsync(s => s.Id == nativeId);
            row.Status.ShouldBe(detach ? SessionStatus.Stopped : SessionStatus.Stopping);
            (await harness.Runner.GetAsync(nativeId, default)).Status.ShouldBe(detach ? "Exited" : "Running");
            File.Exists(path).ShouldBe(!detach);
            harness.Runner.KillCalls.ShouldBe(0);
            fake.Requests.Any(r => r.GetProperty("method").GetString() == "pane.close").ShouldBeFalse();
            fake.Workspaces.SelectMany(w => w.Tabs).SelectMany(t => t.Panes)
                .ShouldContain(p => p.PaneId == pane.PaneId);
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public async Task C664_AttachAttributesLaunchReservationToAdoptedSession()
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);

            await harness.Control.AttachPaneAsync(
                agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None);

            var launches = await ActiveLaunchesAtAsync(cwd);
            launches.Count.ShouldBe(1, "the attach admits one Launch row for the adopted pane");
            launches[0].SessionId.ShouldBe(nativeId);
            launches[0].TaskId.ShouldBeNull();
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    [Arguments("runner-refusal")] [Arguments("session-id-taken")]
    public async Task C664_AttachRefusedAfterAdmissionLeavesNoActiveLaunch(string shape)
    {
        var tempRoot = NewTemp();
        await using var fake = StartFake();
        try
        {
            await using var harness = BuildHarness(tempRoot, fake);
            var nativeId = Guid.NewGuid();
            var cwd = Path.Combine(tempRoot, "cwd");
            Directory.CreateDirectory(cwd);
            using var grok = shape == "runner-refusal" ? PinEmptyGrokHome(tempRoot) : PinGrokHome(tempRoot, nativeId, cwd);
            var pane = SeedGrokPane(fake, nativeId, cwd);
            var agent = await CreateGrokHerdrAgentAsync(harness, cwd);
            if (shape == "session-id-taken")
            {
                var other = await CreateGrokHerdrAgentAsync(harness, cwd, nameSuffix: "c664-other");
                await using var db = CreateContext();
                var now = DateTime.UtcNow;
                db.AgentSessions.Add(new AgentSession
                {
                    Id = nativeId, DefinitionName = "grok", AgentKind = AgentKind.Grok,
                    SessionBackend = SessionBackend.Herdr, Status = SessionStatus.Stopped, Cwd = cwd,
                    Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now, EndedAt = now,
                });
                (await db.Agents.SingleAsync(a => a.Id == other.Id)).PersistentSessionId = nativeId.ToString("D");
                await db.SaveChangesAsync();
            }

            var ex = await Should.ThrowAsync<ConflictException>(() =>
                harness.Control.AttachPaneAsync(
                    agent.Id, new AttachHerdrPaneRequest(pane.PaneId), CancellationToken.None));

            ex.Code.ShouldBe(shape == "runner-refusal" ? HerdrProblemTypes.TranscriptNotFound : HerdrProblemTypes.SessionIdTaken);
            await using (var verify = CreateContext())
                (await verify.WorkspaceUseReservations.AsNoTracking().ToListAsync())
                    .Count(r => r.Kind == WorkspaceReservationKind.Launch && SameCanonicalPath(r.CanonicalPath, cwd))
                    .ShouldBe(1, "the attach admitted its Launch row before it was refused");
            (await ActiveLaunchesAtAsync(cwd)).ShouldBeEmpty("the refused attach releases its Launch row");
        }
        finally
        {
            await CleanupAsync(tempRoot);
        }
    }

    private static async Task<List<WorkspaceUseReservation>> ActiveLaunchesAtAsync(string cwd)
    {
        await using var db = CreateContext();
        return (await db.WorkspaceUseReservations.AsNoTracking()
                .Where(r => r.Active && r.Kind == WorkspaceReservationKind.Launch)
                .ToListAsync())
            .Where(r => SameCanonicalPath(r.CanonicalPath, cwd))
            .ToList();
    }

    private static bool SameCanonicalPath(string canonicalPath, string path) =>
        WorkspaceReservationKey.PathsEqual(canonicalPath, WorkspaceReservationKey.NormalizePath(path));

    private static async Task<AgentDetailDto> CreateGrokHerdrAgentAsync(
        Harness harness, string cwd, string? nameSuffix = null)
    {
        var agent = await harness.Agents.CreateAsync(
            new CreateAgentRequest(
                $"CARD0213-{nameSuffix ?? Guid.NewGuid().ToString("N")[..8]}",
                cwd,
                SessionBackend: SessionBackend.Herdr,
                RemoteControlEnabled: false),
            CancellationToken.None);
        var db = harness.Scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.Agents.SingleAsync(a => a.Id == agent.Id);
        row.Kind = AgentKind.Grok;
        await db.SaveChangesAsync();
        return await harness.Agents.GetByIdAsync(agent.Id, CancellationToken.None);
    }

    private static (string PaneId, int Pid) SeedGrokPane(FakeHerdrServer fake, Guid nativeId, string cwd)
    {
        const string paneId = "w2:p3";
        fake.SeedDetectedAgent(paneId, HerdrAgentKinds.Grok);
        fake.SetPaneProcessInfo(
            paneId, shellPid: 1,
            [(4243, "grok.exe", new[] { "grok", "--session-id", nativeId.ToString("D") }, cwd)]);
        return (paneId, 4243);
    }

    private static GrokHomePin PinGrokHome(string tempRoot, Guid nativeId, string cwd)
    {
        var home = Path.Combine(tempRoot, "grok-home");
        var dir = Path.Combine(home, "sessions", Uri.EscapeDataString(Path.GetFullPath(cwd)), nativeId.ToString("D"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "updates.jsonl"), "");
        var previous = Environment.GetEnvironmentVariable("GROK_HOME");
        Environment.SetEnvironmentVariable("GROK_HOME", home);
        return new GrokHomePin(previous);
    }

    private static GrokHomePin PinEmptyGrokHome(string tempRoot)
    {
        var home = Path.Combine(tempRoot, "empty-grok");
        Directory.CreateDirectory(Path.Combine(home, "sessions"));
        var previous = Environment.GetEnvironmentVariable("GROK_HOME");
        Environment.SetEnvironmentVariable("GROK_HOME", home);
        return new GrokHomePin(previous);
    }

    private static FakeHerdrServer StartFake()
    {
        var fake = new FakeHerdrServer();
        fake.Start();
        fake.WaitUntilListeningAsync().GetAwaiter().GetResult();
        return fake;
    }

    private static string NewTemp() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-card0213-{Guid.NewGuid():N}");

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static Harness BuildHarness(string tempRoot, FakeHerdrServer fake, bool advertiseAttach = true, string? connectionString = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(connectionString ?? TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SessionLogPath = Path.Combine(tempRoot, "session-logs"),
        }));
        services.AddSingleton(Options.Create(new OrchestratorSettings()));
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings()));
        var registrySettings = new AgentRegistrySettings
        {
            DefaultDefinition = "grok",
            Definitions =
            {
                ["grok"] = new AgentDefinition { Kind = "Grok", Exe = "grok.exe" },
                ["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude.exe" },
            },
        };
        services.AddSingleton<IOptions<AgentRegistrySettings>>(Options.Create(registrySettings));
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new OptionsMonitorStub<AgentRegistrySettings>(registrySettings));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IWorktreeManager>(new BridgeQueueHarness.NoWorktreeManager());
        services.AddSingleton<IWorkspaceHookRunner>(
            new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddLogging();

        var runner = new DirectSessionRunnerClient(
            Path.Combine(tempRoot, "session-logs"),
            herdrClient: new HerdrClient(Options.Create(new HerdrSettings
            {
                Enabled = true,
                Session = fake.Session, SocketPath = fake.EndpointPath,
            })),
            processLiveness: new FakeHerdrPowershellProbe())
        {
            AdvertiseHerdrAttach = advertiseAttach,
        };
        services.AddSingleton<ISessionRunnerClient>(new RoutingSessionRunnerClient(new LocalRunnerDirectory(runner)));
        services.AddSingleton<IAgentProtocolAdapterFactory>(sp =>
            new AgentProtocolAdapterFactory(
                sp.GetRequiredService<IOptions<AgentRegistrySettings>>(),
                sp.GetRequiredService<ISessionRunnerClient>(),
                sp.GetRequiredService<IOptions<SupervisionSettings>>()));
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddScoped<IChannelReplyStore, ChannelReplyStore>();
        services.AddSingleton<ChannelReplyDispatcher>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IChatChannelStore, Antiphon.Server.Infrastructure.Data.ChatChannelStore>(); services.AddScoped<ChatChannelService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddScoped<CardWorkflowRunFactory>();
        services.TryAddScoped<IAgentStore, AgentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.AddScoped<AgentService>();
        // CARD-1729 Phase 9: AgentControlService reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentControlStore, AgentControlStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingSessionOwnershipStore, StandingSessionOwnershipStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddScoped<AgentControlService>();
        services.AddScoped<IAlertStore, AlertStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddScoped<IAlertRouter, NullAlertRouter>();
        services.AddGitWorkspaceService();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<CardService>();
        services.TryAddScoped<ICardStore, CardStore>();
        services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        services.AddScoped<IBoardStore, BoardStore>();
        services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
        services.AddScoped<BoardService>();
        services.AddScoped<IHerdrLaunchContextStore, HerdrLaunchContextStore>();
        services.AddScoped<HerdrLaunchContextResolver>();
        // The attach workspace-key resolver now lives in the lane (Herdr boundary slice 5); this
        // harness keeps resolving it, as it did when AgentControlService took the resolver itself.
        services.AddScoped<IHerdrLane>(sp => HerdrLane.Create(
            new HerdrLaneStore(sp.GetRequiredService<AppDbContext>()),
            new HerdrSupervisionStateStore(sp.GetRequiredService<AppDbContext>()),
            sp.GetRequiredService<IUnitOfWork>(),
            sp.GetRequiredService<IRowLocks>(),
            sp.GetRequiredService<IOptions<SupervisionSettings>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<AgentSessionLaunchQueue>(),
            sp.GetRequiredService<IEventBus>(),
            attachContext: sp.GetRequiredService<HerdrLaunchContextResolver>()));
        // CARD-1729 Phase 9: the supervisor reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentSupervisorStore, AgentSupervisorStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IStandingBootAttentionStore, StandingBootAttentionStore>();
        services.TryAddScoped<IBootReplyStore, BootReplyStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped<AgentSupervisorService>();
        // CARD-0664 A8: admission is live in this harness; CleanupAsync removes its temp-root rows.
        services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
        services.AddScoped<WorkspaceUseAdmission>();
        services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        return new Harness(
            provider,
            scope,
            scope.ServiceProvider.GetRequiredService<AgentService>(),
            scope.ServiceProvider.GetRequiredService<AgentControlService>(),
            runner);
    }

    private static async Task CleanupAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var agentIds = await db.Agents
            .Where(a => a.WorkingDirectory.StartsWith(tempRoot))
            .Select(a => a.Id)
            .ToListAsync();
        var sessionIds = await db.AgentSessions
            .Where(s => s.Cwd.StartsWith(tempRoot))
            .Select(s => s.Id)
            .ToListAsync();
        await db.WorkspaceUseReservations.Where(r => r.CanonicalPath.StartsWith(tempRoot)).ExecuteDeleteAsync();
        await db.SessionQueuedMessages.Where(m => sessionIds.Contains(m.AgentSessionId)).ExecuteDeleteAsync();
        await db.TranscriptEntries.Where(t => sessionIds.Contains(t.AgentSessionId)).ExecuteDeleteAsync();
        await db.AgentIncidents.Where(i => i.AgentId != null && agentIds.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
        await db.AgentSupervisionStates.Where(s => agentIds.Contains(s.AgentId)).ExecuteDeleteAsync();
        await db.Agents.Where(a => agentIds.Contains(a.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.PersistentSessionId, (string?)null));
        await db.AgentSessions.Where(s => sessionIds.Contains(s.Id)).ExecuteDeleteAsync();
        await db.Agents.Where(a => agentIds.Contains(a.Id)).ExecuteDeleteAsync();
        try
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort.
        }
    }

    private sealed record Harness(
        ServiceProvider Provider,
        IServiceScope Scope,
        AgentService Agents,
        AgentControlService Control,
        DirectSessionRunnerClient Runner) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Runner.DisposeAsync();
            Scope.Dispose();
            await Provider.DisposeAsync();
        }
    }

    private sealed class FakeHerdrPowershellProbe : IProcessLivenessProbe
    {
        private readonly DateTime _started = DateTime.UtcNow.AddMinutes(-1);
        public bool IsAlive(int pid, DateTime startedAt) => true;
        public string? TryGetProcessName(int pid) => "powershell";
        public DateTime? TryGetStartTimeUtc(int pid) => _started;
    }

    private sealed class OptionsMonitorStub<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable OnChange(Action<T, string?> listener) => new Noop();
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class GrokHomePin(string? previous) : IDisposable
    {
        public void Dispose() => Environment.SetEnvironmentVariable("GROK_HOME", previous);
    }

    private sealed class NullAlertRouter : IAlertRouter
    {
        public Task RouteAsync(Guid alertId, CancellationToken ct) => Task.CompletedTask;
    }
}
