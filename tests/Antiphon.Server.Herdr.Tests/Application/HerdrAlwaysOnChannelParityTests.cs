using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0186 S4 + CARD-0187 S2: one integration smoke through
/// <see cref="DirectSessionRunnerClient"/> + <see cref="FakeHerdrServer"/> covering AlwaysOn herdr
/// + runner restart adopt (R1) + emptied pane (no false adopt) + supervisor resume into a new
/// pane + channel inbound/reply. The PtyHost arm is the control: the same AlwaysOn + death +
/// supervisor resume + channel story on the shared server path, so a regression there cannot hide
/// behind a herdr-only test. CARD-0187 S2 adds a launch-definition arm parametrised over
/// ClaudeCode / Grok / Codex.
///
/// Ungrouped <see cref="NotInParallelAttribute"/>: the supervisor sweep is global on the shared
/// test database (same lesson as <c>AgentSupervisionTests</c>).
/// </summary>
[Category("Integration")]
[NotInParallel]
[ParallelLimiter<ProcessSpawnLimit>]
public partial class HerdrAlwaysOnChannelParityTests
{
    private static string Cmd => TestShell.ShellPath;

    private static string FakeClaudeExe =>
        TestHelperOutput.AppHost("Antiphon.FakeClaude");

    private static string FakeGrokExe =>
        TestHelperOutput.AppHost("Antiphon.FakeGrok");

    [Test]
    [Arguments(SessionBackend.Herdr, AgentKind.ClaudeCode)]
    [Arguments(SessionBackend.PtyHost, AgentKind.ClaudeCode)]
    [Arguments(SessionBackend.Herdr, AgentKind.Grok)]
    public async Task AlwaysOn_channel_bound_survives_child_death_and_replies(SessionBackend backend, AgentKind kind)
    {
        // Claude rows stay on the CARD-0865 Linux skip. Grok runs: the fixture below
        // supplies the session directory FakeHerdr does not write.
        if (OperatingSystem.IsLinux() && kind != AgentKind.Grok)
            Skip.Test("CARD-0865: Linux standing/always-on channel parity awaits native recovery fixes.");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-card0186-s4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        FakeHerdrServer? fake = null;
        try
        {
            if (backend == SessionBackend.Herdr)
            {
                fake = new FakeHerdrServer
                {
                    EchoSendTextToScreen = true,
                    LaunchScriptAgentKind = kind == AgentKind.Grok ? HerdrAgentKinds.Grok : HerdrAgentKinds.Claude,
                    GrokStartupScreen = kind == AgentKind.Grok ? GrokLinuxStartupFixture.Screen("1.0.41") : null,
                };
                fake.Start();
                await fake.WaitUntilListeningAsync();
            }

            var ptyAdapters = backend == SessionBackend.PtyHost
                ? new[]
                {
                    new FakeAgentProtocolAdapter().WithClaudeDialogObservation(),
                    new FakeAgentProtocolAdapter().WithClaudeDialogObservation(),
                }
                : Array.Empty<FakeAgentProtocolAdapter>();

            await using var harness = BuildHarness(tempRoot, backend, fake, ptyAdapters,
                launchKind: kind, unifiedRecovery: true);
            foreach (var adapter in ptyAdapters)
                adapter.RegisterOnStart = harness.Runtime;

            var workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);
            var agent = await harness.Agents.CreateAsync(
                new CreateAgentRequest(
                    $"CARD0186-{backend}",
                    workspace,
                    SessionBackend: backend,
                    AlwaysOn: true,
                    RemoteControlEnabled: false),
                CancellationToken.None);
            agent.SessionBackend.ShouldBe(backend);
            agent.AlwaysOn.ShouldBeTrue();

            string? grokHome = null;
            if (kind == AgentKind.Grok)
            {
                // Isolated home so the runner probe does not consult the operator's ~/.grok.
                grokHome = Path.Combine(tempRoot, "grok-home");
                Directory.CreateDirectory(grokHome);
                agent = await harness.Agents.UpdateAsync(agent.Id,
                    new UpdateAgentRequest(agent.Name, agent.WorkingDirectory, agent.Details,
                        agent.DefaultWorkflowTemplateId, agent.AssignmentPolicy,
                        Kind: AgentKind.Grok,
                        LaunchEnv: new Dictionary<string, string> { ["GROK_HOME"] = grokHome }),
                    CancellationToken.None);
            }

            await harness.Control.StartAsync(
                agent.Id, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            if (backend == SessionBackend.Herdr && kind == AgentKind.ClaudeCode)
            {
                await RequireClaudeHerdrInputRefusedAsync(harness, await PersistedSessionId(agent.Id));
                return;
            }

            var firstSessionId = await WaitForPersistentSessionAsync(harness, agent.Id);
            await using (var verify = CreateContext())
            {
                var row = await verify.AgentSessions.SingleAsync(s => s.Id == firstSessionId);
                row.Status.ShouldBe(SessionStatus.Running);
                row.SessionBackend.ShouldBe(backend);
            }

            if (grokHome is not null)
            {
                // FakeHerdr paints a ready screen and does not run fakegrok. A real grok
                // writes sessions/<encoded-cwd>/<id>/ at launch (CARD-0383). Standing
                // resume keeps --resume, and the runner refuses when that directory is absent.
                Directory.CreateDirectory(Path.Combine(
                    grokHome,
                    "sessions",
                    Uri.EscapeDataString(Path.GetFullPath(workspace)),
                    firstSessionId.ToString("D")));
            }

            string? firstPane = null;
            var panesBeforeDeath = 0;
            if (backend == SessionBackend.Herdr)
            {
                fake.ShouldNotBeNull();
                harness.Runner.ShouldNotBeNull();
                firstPane = fake.RequireAgentPaneId();
                panesBeforeDeath = CountAgentPanes(fake);
                var trace = new HerdrRestartTrace(harness.Runner, fake, Path.Combine(tempRoot, "session-logs"), firstSessionId);

                await trace.RestartAsync("restart with live pane");
                var adopted = await trace.GetAsync();
                adopted.Status.ShouldBe("Running", "R1: pane still lists the child");
                adopted.Adopted.ShouldBeTrue();
                adopted.Backend.ShouldBe(SessionBackends.Herdr);

                // P7 / R2: herdr "restart" restores the pane with a bare shell — child not listed.
                fake.SetPaneProcessInfo(firstPane, shellPid: 1);
                fake.ClearDetectedAgent(firstPane);
                await trace.RestartAsync("restart with empty pane");
                var afterEmpty = await trace.GetAsync();
                afterEmpty.Status.ShouldBe("Exited", "emptied pane must not stay Running");
                afterEmpty.ExitReason.ShouldBe(AgentExitReason.HerdrRestartPresumedDead);
                File.Exists(HerdrPaneSidecar.PathFor(
                    Path.Combine(tempRoot, "session-logs"), firstSessionId))
                    .ShouldBeFalse("R2 deletes the sidecar; nothing to false-adopt next restart");

                await SessionExitObservation.ObserveMatchingAsync(
                    harness.Runtime, firstSessionId, afterEmpty.ExitCode, afterEmpty.ExitReason, CreateContext);
            }
            else
            {
                await SessionExitObservation.ObserveMatchingAsync(
                    harness.Runtime, firstSessionId, 1, AgentExitReason.ProcessExited, CreateContext);
                harness.Runtime.TryRemove(firstSessionId, out _);
            }

            await using (var verify = CreateContext())
            {
                (await verify.AgentSessions.SingleAsync(s => s.Id == firstSessionId)).Status
                    .ShouldBe(SessionStatus.Failed);
            }

            // Tick 1: Crash + RestartScheduled. Tick 2 (past backoff): resume into the same pane.
            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            var resumedSessionId = await WaitForPersistentSessionAsync(harness, agent.Id);
            resumedSessionId.ShouldBe(firstSessionId, "supervisor resume reuses the Failed row");
            await using (var verify = CreateContext())
            {
                var row = await verify.AgentSessions.SingleAsync(s => s.Id == resumedSessionId);
                row.Status.ShouldBe(SessionStatus.Running);
                row.SessionBackend.ShouldBe(backend);
            }

            if (backend == SessionBackend.Herdr)
            {
                fake.ShouldNotBeNull();
                var resumedPane = fake.RequireAgentPaneId();
                resumedPane.ShouldBe(firstPane, "CARD-0224: resume reuses the standing pane");
                CountAgentPanes(fake).ShouldBe(
                    panesBeforeDeath, "resume reuses the pane; no new tab is allocated");
            }

            var chatId = await BindChannelAsync(harness, agent.Id);
            var nonce = $"CARD0186-{Guid.NewGuid():N}"[..20];
            var inbound = new ChannelMessage
            {
                Id = Guid.NewGuid().ToString("n"),
                Channel = "telegram",
                ChannelMessageId = Guid.NewGuid().ToString("n")[..12],
                Conversation = new Conversation { Id = chatId, Kind = ConversationKind.Group, Title = "Family" },
                Author = new Participant { Id = "1001", DisplayName = "Mike" },
                Timestamp = DateTimeOffset.UtcNow,
                Text = $"What's for dinner {nonce}?",
                ReplyHandle = chatId,
                Raw = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
            };

            if (backend == SessionBackend.Herdr)
            {
                fake.ShouldNotBeNull();
                var confirm = ConfirmHerdrDeliveryAsync(fake, resumedSessionId, nonce, harness.Clock);
                await harness.Bridge.HandleInboundAsync(inbound, CancellationToken.None);
                await confirm;
            }
            else
            {
                var resumeAdapter = ptyAdapters[1];
                resumeAdapter.OnSubmitted = async submitted =>
                {
                    await InsertEntryAsync(resumedSessionId, TranscriptKinds.UserPrompt, submitted,
                        timestamp: harness.Clock.GetUtcNow().UtcDateTime);
                };
                await harness.Bridge.HandleInboundAsync(inbound, CancellationToken.None);
            }

            await using (var db = CreateContext())
            {
                var queued = await db.SessionQueuedMessages.SingleAsync(
                    m => m.AgentSessionId == resumedSessionId && m.Origin == QueuedMessageOrigin.Channel);
                queued.Status.ShouldBe(QueuedMessageStatus.Sent);
                queued.ConversationKey.ShouldBe($"telegram:{chatId}");
                queued.Body.ShouldContain(nonce);
                var receipt = (await db.TranscriptEntries.Where(t =>
                    t.AgentSessionId == resumedSessionId && t.Kind == TranscriptKinds.UserPrompt
                    && t.Text == queued.Body).ToListAsync()).ShouldHaveSingleItem();
                receipt.Sequence.ShouldBeGreaterThan(queued.LastDeliveryBaselineSequence ?? 0);
                receipt.Timestamp.ShouldNotBeNull();
                queued.LastDeliveryStartedAt.ShouldNotBeNull();
                receipt.Timestamp.Value.ShouldBeGreaterThanOrEqualTo(queued.LastDeliveryStartedAt.Value);
            }

            await InsertEntryAsync(resumedSessionId, TranscriptKinds.AssistantText,
                $"Pasta tonight — {nonce}.");
            await InsertEntryAsync(resumedSessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn");

            await harness.Dispatcher.OnTurnEndAsync(resumedSessionId, CancellationToken.None);
            await ChannelOutboundTestDriver.AssertCapturedAsync(harness.Provider, resumedSessionId,
                "main", memberCount: 1);
            harness.Messaging.SentReplies.ShouldBeEmpty("capture owns the reply before producer entry");
            await ChannelOutboundTestDriver.DrainAsync(harness.Provider, resumedSessionId);
            var reply = harness.Messaging.SentReplies.ShouldHaveSingleItem();
            reply.Channel.ShouldBe("telegram");
            reply.ConversationId.ShouldBe(chatId);
            reply.ReplyHandle.ShouldBe(chatId);
            reply.Text.ShouldBe($"Pasta tonight — {nonce}.");
            await using (var db = CreateContext())
            {
                var delivery = await db.ChannelOutboundDeliveries.SingleAsync(
                    d => d.SourceSessionId == resumedSessionId);
                delivery.State.ShouldBe(ChannelOutboundDeliveryState.Published);
                delivery.PublicationAttempts.ShouldBe(1);
                delivery.PublishedAt.ShouldNotBeNull();
                delivery.MetadataAppliedAt.ShouldNotBeNull();
                var source = await db.SessionQueuedMessages.SingleAsync(
                    m => m.AgentSessionId == resumedSessionId && m.Origin == QueuedMessageOrigin.Channel);
                source.ChannelOutboundDeliveryId.ShouldBe(delivery.Id);
                source.ChannelReplySettledAt.ShouldBe(delivery.PublishedAt);
            }
            (await harness.Dispatcher.PendingCountAsync(resumedSessionId)).ShouldBe(0);
        }
        finally
        {
            if (fake is not null)
                await fake.DisposeAsync();
            await CleanupAsync(tempRoot);
        }
    }

    [Test]
    public Task Named_AlwaysOn_agent_lands_on_its_labelled_tab_across_repeated_resume() =>
        NamedAlwaysOnPlacementAsync(AgentKind.ClaudeCode);

    [Test]
    public Task Named_Grok_AlwaysOn_agent_lands_on_its_labelled_tab_across_repeated_resume() =>
        NamedAlwaysOnPlacementAsync(AgentKind.Grok);

    private async Task NamedAlwaysOnPlacementAsync(AgentKind kind)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-c384-alwayson-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        FakeHerdrServer? fake = null;
        try
        {
            fake = new FakeHerdrServer
            {
                EchoSendTextToScreen = true,
                LaunchScriptAgentKind = kind == AgentKind.Grok ? HerdrAgentKinds.Grok : HerdrAgentKinds.Claude,
                GrokStartupScreen = kind == AgentKind.Grok ? GrokLinuxStartupFixture.Screen("1.0.41") : null,
            };
            fake.Start();
            await fake.WaitUntilListeningAsync();

            await using var harness = BuildHarness(tempRoot, SessionBackend.Herdr, fake, [], launchKind: kind);
            var workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);
            var agent = await harness.Agents.CreateAsync(
                new CreateAgentRequest(
                    "CARD0384-Named",
                    workspace,
                    SessionBackend: SessionBackend.Herdr,
                    AlwaysOn: true,
                    RemoteControlEnabled: false,
                    HerdrWorkspaceLabel: "PredictionMarkets",
                    HerdrTabLabel: "Orch"),
                CancellationToken.None);

            var logs = Path.Combine(tempRoot, "session-logs");
            if (kind == AgentKind.Grok)
                agent = await harness.Agents.UpdateAsync(agent.Id,
                    new UpdateAgentRequest(agent.Name, agent.WorkingDirectory, agent.Details,
                        agent.DefaultWorkflowTemplateId, agent.AssignmentPolicy, Kind: kind,
                        LaunchEnv: new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(tempRoot, "grok-home") }), CancellationToken.None);

            // Failed startup closes its pane. Capture the real placement before that cleanup;
            // the Grok control below retains the full successful repeated-resume story.
            HerdrPaneSidecar? refusedPlacement = null;
            var refusedTabCount = 0;
            var refusedPaneCount = 0;
            fake.BeforeRequest = method =>
            {
                if (kind != AgentKind.ClaudeCode || method != "pane.close") return;
                var id = harness.Runner!.StartRequests.ShouldHaveSingleItem().SessionId;
                refusedPlacement = HerdrPaneSidecar.TryLoad(HerdrPaneSidecar.PathFor(logs, id));
                refusedTabCount = fake.Workspaces[0].Tabs.Count(t => t.Label == "Orch");
                refusedPaneCount = fake.Workspaces[0].Tabs.Single(t => t.Label == "Orch").Panes.Count;
            };

            await harness.Control.StartAsync(
                agent.Id, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None);
            try
            {
                await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            catch (Exception ex)
            {
                var failed = await harness.Agents.GetByIdAsync(agent.Id, CancellationToken.None);
                throw new InvalidOperationException(
                    $"named AlwaysOn start did not idle: status={failed.Status} session={failed.PersistentSessionId} {ex.Message}",
                    ex);
            }

            if (kind == AgentKind.ClaudeCode)
            {
                var refusedId = await PersistedSessionId(agent.Id);
                await RequireClaudeHerdrInputRefusedAsync(harness, refusedId);
                refusedPlacement.ShouldNotBeNull("placement must precede guarded startup and cleanup");
                refusedPlacement.TabLabel.ShouldBe("Orch");
                refusedPlacement.WorkspaceLabel.ShouldBe("PredictionMarkets");
                refusedTabCount.ShouldBe(1);
                refusedPaneCount.ShouldBe(1);
                CountAgentPanes(fake).ShouldBe(0, "failed startup cleans up its child");
                return;
            }

            await using (var db = CreateContext())
            {
                var rows = await db.AgentSessions.Where(s => s.Cwd.StartsWith(tempRoot)).ToListAsync();
                var detail = await harness.Agents.GetByIdAsync(agent.Id, CancellationToken.None);
                (detail.Status == AgentStatus.Running).ShouldBeTrue(
                    $"named AlwaysOn start status={detail.Status} live={detail.LiveSession?.Status} rows={rows.Count} fail={rows.FirstOrDefault()?.FailureReason}");
            }

            var firstSessionId = await WaitForPersistentSessionAsync(harness, agent.Id);
            var firstSidecar = HerdrPaneSidecar.TryLoad(HerdrPaneSidecar.PathFor(logs, firstSessionId))
                ?? throw new InvalidOperationException("named start wrote no sidecar");
            // FakeHerdr models the screen, not Grok's native store. Resume needs an existing store.
            Directory.CreateDirectory(Path.Combine(tempRoot, "grok-home", "sessions",
                Uri.EscapeDataString(Path.GetFullPath(workspace)), firstSessionId.ToString("D")));
            var specialist = fake.SeedTab(firstSidecar.WorkspaceId, "MavRef-DL");
            var specialistCount = specialist.Panes.Count;
            AssertNamedOrch(fake, specialistCount, logs, firstSessionId);

            var firstPane = fake.RequireAgentPaneId();
            var trace = new HerdrRestartTrace(harness.Runner!, fake, logs, firstSessionId);
            await trace.RestartAsync("restart with live pane");
            fake.SetPaneProcessInfo(firstPane, shellPid: 1);
            fake.ClearDetectedAgent(firstPane);
            await trace.RestartAsync("restart with first empty pane");
            var afterEmpty = await trace.GetAsync();
            afterEmpty.Status.ShouldBe("Exited");
            await SessionExitObservation.ObserveMatchingAsync(
                harness.Runtime, firstSessionId, afterEmpty.ExitCode, afterEmpty.ExitReason, CreateContext);

            await harness.Supervisor().TickAsync(CancellationToken.None);
            harness.Clock.Advance(TimeSpan.FromSeconds(10));
            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            var resumedId = await WaitForPersistentSessionAsync(harness, agent.Id);
            resumedId.ShouldBe(firstSessionId);
            AssertNamedOrch(fake, specialistCount, logs, resumedId);

            var resumedPane = fake.RequireAgentPaneId();
            fake.SetPaneProcessInfo(resumedPane, shellPid: 1);
            fake.ClearDetectedAgent(resumedPane);
            await trace.RestartAsync("restart with resumed empty pane");
            var afterSecond = await trace.GetAsync();
            await SessionExitObservation.ObserveMatchingAsync(
                harness.Runtime, resumedId, afterSecond.ExitCode, afterSecond.ExitReason, CreateContext);

            await using (var db = CreateContext())
            {
                var state = await db.AgentSupervisionStates.SingleAsync(s => s.AgentId == agent.Id);
                state.ConsecutiveFailures = 2;
                state.NextRestartAt = harness.Clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
                await db.SaveChangesAsync();
            }

            await harness.Supervisor().TickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            var freshId = await WaitForPersistentSessionAsync(harness, agent.Id);
            freshId.ShouldBe(resumedId);
            AssertNamedOrch(fake, specialistCount, logs, freshId);
        }
        finally
        {
            if (fake is not null)
                await fake.DisposeAsync();
            await CleanupAsync(tempRoot);
        }
    }

    private static void AssertNamedOrch(
        FakeHerdrServer fake, int specialistCount, string logs, Guid sessionId)
    {
        fake.Workspaces[0].Tabs.Count(t => t.Label == "Orch").ShouldBe(1);
        fake.Workspaces[0].Tabs.Single(t => t.Label == "Orch").Panes.Count.ShouldBe(1);
        fake.Workspaces[0].Tabs.Single(t => t.Label == "MavRef-DL").Panes.Count.ShouldBe(specialistCount);
        var sidecar = HerdrPaneSidecar.TryLoad(HerdrPaneSidecar.PathFor(logs, sessionId));
        sidecar.ShouldNotBeNull();
        sidecar!.TabLabel.ShouldBe("Orch");
        sidecar.WorkspaceLabel.ShouldBe("PredictionMarkets");
    }

    [Test]
    public void Generic_herdr_codex_banner_is_not_startup_ready()
    {
        Antiphon.Agents.Pty.CodexStartupScreen.Classify("agent:codex env=none")
            .IsReady.ShouldBeFalse("V-5: generic agent:codex refuses");
    }

    /// <summary>
    /// CARD-0187 S2: the herdr launch definition is parametrised over ClaudeCode / Grok / Codex.
    /// Claude/Grok use the fake CLIs; Codex has none so it uses the same <c>cmd.exe</c> stub as
    /// the CARD-0186 S4 test and asserts only launch / adopt / exit — not transcript content.
    /// </summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode)]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.Codex)]
    public async Task Herdr_launch_definition_starts_adopts_and_exits(AgentKind kind)
    {
        if (kind == AgentKind.ClaudeCode) _ = FakeClaudeExe;
        if (kind == AgentKind.Grok) _ = FakeGrokExe;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-card0187-s2-{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        FakeHerdrServer? fake = null;
        try
        {
            fake = new FakeHerdrServer
            {
                EchoSendTextToScreen = true,
                LaunchScriptAgentKind = kind switch
                {
                    AgentKind.Grok => HerdrAgentKinds.Grok,
                    AgentKind.Codex => HerdrAgentKinds.Codex,
                    _ => HerdrAgentKinds.Claude,
                },
                CodexStartupScreen = kind == AgentKind.Codex ? Antiphon.Agents.Pty.Tests.CodexStartupFixtures.P3 : null,
                // CARD-1252: Grok readiness needs its captured dashboard, as Codex needs P3.
                GrokStartupScreen = kind == AgentKind.Grok ? GrokLinuxStartupFixture.Screen("1.0.41") : null,
            };
            fake.Start();
            await fake.WaitUntilListeningAsync();

            string? refusedPane = null;
            fake.BeforeRequest = method =>
            {
                if (kind == AgentKind.ClaudeCode && method == "pane.close")
                    refusedPane = fake.RequireAgentPaneId();
            };
            await using var harness = BuildHarness(
                tempRoot, SessionBackend.Herdr, fake, [], launchKind: kind);

            var workspace = Path.Combine(tempRoot, "workspace");
            Directory.CreateDirectory(workspace);
            var agent = await harness.Agents.CreateAsync(
                new CreateAgentRequest(
                    $"CARD0187-{kind}",
                    workspace,
                    SessionBackend: SessionBackend.Herdr,
                    AlwaysOn: true,
                    RemoteControlEnabled: false),
                CancellationToken.None);

            if (kind != AgentKind.ClaudeCode)
            {
                agent = await harness.Agents.UpdateAsync(
                    agent.Id,
                    new UpdateAgentRequest(
                        agent.Name,
                        agent.WorkingDirectory,
                        agent.Details,
                        agent.DefaultWorkflowTemplateId,
                        agent.AssignmentPolicy,
                        BoardId: agent.BoardId,
                        Kind: kind),
                    CancellationToken.None);
            }

            agent.Kind.ShouldBe(kind);
            agent.SessionBackend.ShouldBe(SessionBackend.Herdr);

            await harness.Control.StartAsync(
                agent.Id, new StartAgentRequest(RemoteControl: false, Fresh: true), CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            var firstSessionId = kind == AgentKind.ClaudeCode
                ? await PersistedSessionId(agent.Id)
                : await WaitForPersistentSessionAsync(harness, agent.Id);
            await using (var verify = CreateContext())
            {
                var row = await verify.AgentSessions.SingleAsync(s => s.Id == firstSessionId);
                if (kind == AgentKind.ClaudeCode)
                    await RequireClaudeHerdrInputRefusedAsync(harness, firstSessionId);
                else
                    row.Status.ShouldBe(SessionStatus.Running);
                row.SessionBackend.ShouldBe(SessionBackend.Herdr);
                row.AgentKind.ShouldBe(kind);
            }

            fake.ShouldNotBeNull();
            harness.Runner.ShouldNotBeNull();
            var firstPane = kind == AgentKind.ClaudeCode ? refusedPane : fake.RequireAgentPaneId();
            firstPane.ShouldNotBeNull();

            string? definitionName;
            await using (var titleVerify = CreateContext())
            {
                var row = await titleVerify.AgentSessions.SingleAsync(s => s.Id == firstSessionId);
                definitionName = row.DefinitionName;
            }

            definitionName.ShouldNotBe(agent.Name);
            fake.Requests.Any(r => r.GetProperty("method").GetString() == "tab.create")
                .ShouldBeFalse("CARD-0323: first launch uses workspace.create's root pane");
            var tabRename = fake.Requests.First(r => r.GetProperty("method").GetString() == "tab.rename");
            tabRename.GetProperty("params").GetProperty("label").GetString().ShouldBe(agent.Name);
            tabRename.GetProperty("params").GetProperty("label").GetString().ShouldNotBe(definitionName);
            var paneRename = fake.Requests.First(r => r.GetProperty("method").GetString() == "pane.rename");
            paneRename.GetProperty("params").GetProperty("label").GetString().ShouldBe(agent.Name);
            paneRename.GetProperty("params").GetProperty("label").GetString().ShouldNotBe(definitionName);

            var agentRename = fake.Requests
                .Where(r => r.GetProperty("method").GetString() == "agent.rename")
                .ShouldHaveSingleItem();
            agentRename.GetProperty("params").GetProperty("target").GetString().ShouldBe(firstPane);
            agentRename.GetProperty("params").GetProperty("name").GetString()
                .ShouldBe(agent.Slug, "CARD-0211: herdr agent name is the sanitised Agent.Slug");

            if (kind == AgentKind.ClaudeCode)
            {
                CountAgentPanes(fake).ShouldBe(0, "refused startup closes its child instead of adopting it");
                return;
            }

            var trace = new HerdrRestartTrace(harness.Runner, fake, Path.Combine(tempRoot, "session-logs"), firstSessionId);
            await trace.RestartAsync("restart with live pane");
            var adopted = await trace.GetAsync();
            adopted.Status.ShouldBe("Running", "R1: pane still lists the child");
            adopted.Adopted.ShouldBeTrue();
            adopted.Backend.ShouldBe(SessionBackends.Herdr);

            fake.SetPaneProcessInfo(firstPane, shellPid: 1);
            await trace.RestartAsync("restart with empty pane");
            var afterEmpty = await trace.GetAsync();
            afterEmpty.Status.ShouldBe("Exited", "emptied pane must not stay Running");
            afterEmpty.ExitReason.ShouldBe(AgentExitReason.HerdrRestartPresumedDead);
            File.Exists(HerdrPaneSidecar.PathFor(
                Path.Combine(tempRoot, "session-logs"), firstSessionId))
                .ShouldBeFalse("R2 deletes the sidecar; nothing to false-adopt next restart");
        }
        finally
        {
            if (fake is not null)
                await fake.DisposeAsync();
            await CleanupAsync(tempRoot);
        }
    }

    private static int CountAgentPanes(FakeHerdrServer fake) =>
        fake.Workspaces.SelectMany(w => w.Tabs.SelectMany(t => t.Panes)).Count(p => p.Agent is not null);

    /// <summary>
    /// GitHub #74: a resumed Herdr Claude pane skips the first-launch ready wait, and withheld startup input keeps
    /// it Running instead of killing the seat. Unknown custody still permits no automated input.
    /// </summary>
    private static async Task RequireClaudeHerdrResumeKeptAsync(Harness harness, Guid sessionId)
    {
        await using var db = CreateContext();
        var row = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        row.Status.ShouldBe(SessionStatus.Running, row.FailureReason);
        row.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        row.SessionBackend.ShouldBe(SessionBackend.Herdr);
        harness.Runner!.BackendWrites.ShouldBeEmpty("Unknown custody permits no automated provider input");
    }

    private static async Task RequireClaudeHerdrInputRefusedAsync(Harness harness, Guid sessionId)
    {
        await using var db = CreateContext();
        var row = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        row.Status.ShouldBe(SessionStatus.Failed);
        row.FailureReason.ShouldBe("Automated Claude input withheld: observation-unknown");
        row.InteractiveLaunchCompletedAt.ShouldBeNull();
        row.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        row.SessionBackend.ShouldBe(SessionBackend.Herdr);
        var agent = await db.Agents.SingleAsync(a => a.Id == row.StandingAgentId);
        agent.Status.ShouldBe(AgentStatus.Failed);
        agent.PersistentSessionId.ShouldBe(sessionId.ToString("D"));
        harness.Runner!.BackendWrites.ShouldBeEmpty("Unknown custody permits no automated provider input");
        (await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
            && t.Kind == TranscriptKinds.UserPrompt).ToListAsync()).ShouldBeEmpty("refusal is not delivery");
    }

    private static async Task ConfirmHerdrDeliveryAsync(FakeHerdrServer fake, Guid sessionId, string nonce,
        TimeProvider? clock = null)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var typed = fake.Requests.Any(r =>
                r.TryGetProperty("method", out var method)
                && method.GetString() == "pane.send_text"
                && r.TryGetProperty("params", out var parameters)
                && parameters.TryGetProperty("text", out var text)
                && (text.GetString() ?? "").Contains(nonce, StringComparison.Ordinal));
            if (typed)
            {
                await using var db = CreateContext();
                var row = await db.SessionQueuedMessages
                    .Where(m => m.AgentSessionId == sessionId && m.Body.Contains(nonce))
                    .OrderByDescending(m => m.Sequence)
                    .FirstAsync();
                await InsertEntryAsync(sessionId, TranscriptKinds.UserPrompt, row.Body,
                    timestamp: clock?.GetUtcNow().UtcDateTime ?? DateTime.UtcNow);
                return;
            }

            await Task.Delay(40);
        }

        throw new System.TimeoutException(
            $"FakeHerdrServer never saw pane.send_text containing '{nonce}'.");
    }

    private static async Task<long> InsertEntryAsync(
        Guid sessionId, string kind, string? text = null, string? stopReason = null, DateTime? timestamp = null)
    {
        await using var db = CreateContext();
        var seq = ((await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0) + 1;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = seq,
            Kind = kind,
            Text = text,
            StopReason = stopReason,
            Timestamp = timestamp,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return seq;
    }

    private static async Task<string> BindChannelAsync(Harness harness, Guid agentId)
    {
        var chatId = $"-100{Random.Shared.Next(100_000, 999_999)}";
        await harness.Bridge.HandleInboundAsync(
            new ChannelMessage
            {
                Id = Guid.NewGuid().ToString("n"),
                Channel = "telegram",
                ChannelMessageId = "seed",
                Conversation = new Conversation { Id = chatId, Kind = ConversationKind.Group, Title = "Family" },
                Author = new Participant { Id = "1001" },
                Timestamp = DateTimeOffset.UtcNow,
                Text = null,
                ReplyHandle = chatId,
                Raw = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
            },
            CancellationToken.None);

        await using var scope = harness.Provider.CreateAsyncScope();
        var channels = scope.ServiceProvider.GetRequiredService<ChatChannelService>();
        var channel = (await channels.GetAllAsync(CancellationToken.None))
            .Single(c => c.ExternalId == chatId);
        await channels.UpdateAsync(
            channel.Id, new UpdateChatChannelRequest(AgentId: agentId), CancellationToken.None);
        return chatId;
    }

    private static async Task<Guid> WaitForPersistentSessionAsync(Harness harness, Guid agentId)
    {
        var service = harness.Provider.CreateScope().ServiceProvider.GetRequiredService<AgentService>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        AgentDetailDto? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var detail = last = await service.GetByIdAsync(agentId, CancellationToken.None);
            if (Guid.TryParse(detail.PersistentSessionId, out var id)
                && detail.Status == AgentStatus.Running
                && detail.LiveSession is { Status: SessionStatus.Running })
                return id;

            await Task.Delay(100);
        }

        // CARD-1252: name what the agent and its sessions were doing, so a Linux-only red is
        // diagnosable from the TRX alone instead of rerun under a debugger.
        await using var db = CreateContext();
        var sessions = last is null
            ? []
            : await db.AgentSessions.Where(s => s.Cwd.StartsWith(last.WorkingDirectory))
                .OrderBy(s => s.CreatedAt)
                .Select(s => $"{s.Id}:{s.Status}:{s.FailureReason}:{s.GrokRulesState}:{s.GrokRulesFailure}:{s.HerdrSupervisionFailureKind}")
                .ToListAsync();
        throw new System.TimeoutException(
            $"Agent {agentId} never reached a Running persistent session. agent={last?.Status} "
            + $"persistent={last?.PersistentSessionId} live={last?.LiveSession?.Status} "
            + $"sessions=[{string.Join(" | ", sessions)}]");
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static Harness BuildHarness(
        string tempRoot,
        SessionBackend backend,
        FakeHerdrServer? fake,
        IReadOnlyList<FakeAgentProtocolAdapter> ptyAdapters,
        AgentKind launchKind = AgentKind.ClaudeCode,
        int launchDetectTimeoutMs = 60_000,
        IProcessLivenessProbe? processLiveness = null,
        bool nativePty = false,
        bool fixtureTranscriptPump = false,
        bool unifiedRecovery = false)
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        var messaging = new FakeAntiphonMessagingClient();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton<IAntiphonMessagingProducer>(messaging);
        services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(Options.Create(new ChannelBridgeSettings
        {
            Enabled = true,
            DebounceWindowMs = 0,
        }));
        services.AddSingleton<ChannelInboundDebouncer>();
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SessionLogPath = Path.Combine(tempRoot, "session-logs"),
            RemoteControlArmTimeoutMs = 200,
            RemoteControlSetupTimeoutMs = 500,
            // CARD-0312 S2 off in THIS harness, and the reason is the harness, not the probe:
            // FakeHerdrServer models the transcript round trip only for the one nonce body a test
            // drives through ConfirmHerdrDeliveryAsync. Any other typed body — the launch's own
            // one-line probe included — is never confirmed, so its delivery burns the whole
            // verification budget and fails, which is a fact about the fake rather than about a
            // Herdr pane. Every agent here is always-on with no preamble, i.e. exactly the probe's
            // population, so leaving it on would make this suite assert the fake's limits. The
            // probe's own scope and cost are pinned in BootLivenessProbeScopeTests.
            BootProbeEnabled = false,
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            InternalTrackerRepositoryPathPrefix = tempRoot,
        }));
        services.AddSingleton<IOptions<SupervisionSettings>>(Options.Create(new SupervisionSettings
        {
            TickSeconds = 1,
            BackoffBaseSeconds = 5,
            HealthyUptimeResetMinutes = 10,
            FreshAfterResumeFailures = 2,
            DeliveryVerification = new DeliveryVerificationSettings
            {
                Enabled = true,
                EvidenceTimeoutSeconds = 2,
                PollIntervalMs = 50,
                PostSubmitAdvanceTimeoutSeconds = 1,
                TranscriptConfirmTimeoutSeconds = 5,
                ReEnterIntervalSeconds = 1,
                PostFailureConfirmGraceSeconds = 2,
                BootPromptRetryDelaySeconds = 0,
            },
        }));
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
        var registrySettings = new AgentRegistrySettings
        {
            DefaultDefinition = launchKind switch
            {
                AgentKind.Grok => "grok",
                AgentKind.Codex => "codex",
                _ => "claude",
            },
            ClaudeReadyQuietPeriodMs = 150,
            ClaudeReadyMaxWaitMs = 5_000,
            ClaudeReadyMinTotalWaitMs = 0,
            ClaudeInputProbeTimeoutMs = 3_000,
            ClaudeInputProbePollIntervalMs = 50,
            ClaudeInputProbeClearTimeoutMs = 1_000,
            ClaudeInputProbeRetypeIntervalMs = 2_000,
            ClaudeTrustPromptSettleMs = 200,
            GrokReadyQuietPeriodMs = 150,
            GrokReadyMaxWaitMs = 5_000,
            GrokReadyMinTotalWaitMs = 0,
            CodexReadyQuietPeriodMs = 150,
            CodexReadyMaxWaitMs = 5_000,
            Definitions =
            {
                ["claude"] = new AgentDefinition
                {
                    Kind = "ClaudeCode",
                    Exe = launchKind == AgentKind.ClaudeCode && File.Exists(FakeClaudeExe)
                        ? FakeClaudeExe
                        : Cmd,
                },
                ["grok"] = new AgentDefinition
                {
                    Kind = "Grok",
                    Exe = File.Exists(FakeGrokExe) ? FakeGrokExe : Cmd,
                },
                ["codex"] = new AgentDefinition { Kind = "Codex", Exe = Cmd },
            },
        };
        services.AddSingleton<IOptions<AgentRegistrySettings>>(Options.Create(registrySettings));
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new OptionsMonitorStub<AgentRegistrySettings>(registrySettings));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
        services.AddSingleton<IWorkspaceHookRunner>(
            new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddLogging();

        DirectSessionRunnerClient? runner = null;
        if (backend == SessionBackend.Herdr || nativePty)
        {
            if (backend == SessionBackend.Herdr) fake.ShouldNotBeNull();
            var herdrClient = fake is null ? null : new HerdrClient(Options.Create(new HerdrSettings
            {
                Enabled = true,
                Session = fake!.Session,
                SocketPath = fake.EndpointPath,
                LaunchDetectTimeoutMs = launchDetectTimeoutMs,
            }));
            runner = new DirectSessionRunnerClient(
                Path.Combine(tempRoot, "session-logs"),
                ptyBackend: nativePty ? "inbox" : null,
                herdrClient: herdrClient,
                processLiveness: processLiveness ?? new FakeHerdrPowershellProbe(),
                grokTranscript: !fixtureTranscriptPump);
            services.AddSingleton<ISessionRunnerClient>(runner);
            services.AddSingleton<IAgentProtocolAdapterFactory>(sp =>
                new AgentProtocolAdapterFactory(
                    sp.GetRequiredService<IOptions<AgentRegistrySettings>>(),
                    sp.GetRequiredService<ISessionRunnerClient>(),
                    sp.GetRequiredService<IOptions<SupervisionSettings>>()));
        }
        else
        {
            services.AddSingleton<ISessionRunnerClient>(new EmptyRunnerClient());
            services.AddSingleton<IAgentProtocolAdapterFactory>(new QueueAdapterFactory(ptyAdapters));
        }

        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddScoped<IChannelReplyStore, ChannelReplyStore>();
        services.AddScoped<IChannelBridgeStore, ChannelBridgeStore>();
        services.AddSingleton<ChannelReplyDispatcher>();
        services.AddSingleton<IOptions<ChannelOutboundSettings>>(Options.Create(new ChannelOutboundSettings
        {
            // R-12 opts in locally; deployed configuration remains disabled.
            UnifiedRecoveryEnabled = unifiedRecovery,
        }));
        services.AddSingleton<IOptions<AntiphonMessagingOptions>>(Options.Create(new AntiphonMessagingOptions()));
        services.AddSingleton<IChannelOutboundFileStore>(new ChannelOutboundFileStore(Path.Combine(tempRoot, "outbound")));
        services.AddSingleton<IChannelReplyAttachmentReader, ChannelReplyAttachmentReader>();
        services.AddScoped<ChannelReplyPreparation>();
        services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
        services.AddScoped<ChannelOutboundService>();
        services.AddSingleton<ChannelOutboundWorkCursor>();
        services.AddScoped<ChannelOutboundDeliveryPump>(sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var tasks = new AgentTaskService(new AgentTaskStore(db),
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [tempRoot] }), eventBus,
                new RecordingSessionStopper(), clock, NullLogger<AgentTaskService>.Instance);
            return ChannelOutboundPumpTestFactory.Create(db, new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db), tasks),
                sp.GetRequiredService<IChannelOutboundFileStore>(), messaging,
                sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>(), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance,
                sp.GetRequiredService<IOptions<ChannelOutboundSettings>>(),
                sp.GetRequiredService<ChannelReplyPreparation>(),
                cursor: sp.GetRequiredService<ChannelOutboundWorkCursor>());
        });
        services.AddScoped<Antiphon.Server.Application.Interfaces.IChatChannelStore, Antiphon.Server.Infrastructure.Data.ChatChannelStore>(); services.AddScoped<ChatChannelService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        // OrchestratorService depends on AgentSessionLaunchComposer since 1b1b667 (2026-08-26);
        // this harness's copy of that registration was missed at the time.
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

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var bridge = new ChannelBridgeService(
            messaging,
            provider.GetRequiredService<SessionMessageQueueService>(),
            provider.GetRequiredService<ChannelInboundDebouncer>(),
            eventBus,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<ChannelBridgeSettings>>(),
            clock,
            NullLogger<ChannelBridgeService>.Instance);

        return new Harness(
            provider,
            scope,
            scope.ServiceProvider.GetRequiredService<AgentService>(),
            scope.ServiceProvider.GetRequiredService<AgentControlService>(),
            provider.GetRequiredService<AgentSessionLaunchQueue>(),
            provider.GetRequiredService<AgentSessionRuntime>(),
            provider.GetRequiredService<ChannelReplyDispatcher>(),
            bridge,
            messaging,
            clock,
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
        await db.SessionQueuedMessages.Where(m => sessionIds.Contains(m.AgentSessionId)).ExecuteDeleteAsync();
        await db.ChannelOutboundDeliveries.Where(d => sessionIds.Contains(d.SourceSessionId)
            && d.RootDeliveryId != null).ExecuteDeleteAsync();
        await db.ChannelOutboundDeliveries.Where(d => sessionIds.Contains(d.SourceSessionId)).ExecuteDeleteAsync();
        await db.TranscriptEntries.Where(t => sessionIds.Contains(t.AgentSessionId)).ExecuteDeleteAsync();
        await db.AgentIncidents.Where(i => i.AgentId != null && agentIds.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
        await db.Alerts.Where(a => a.AgentId != null && agentIds.Contains(a.AgentId.Value)).ExecuteDeleteAsync();
        await db.AgentSupervisionStates.Where(s => agentIds.Contains(s.AgentId)).ExecuteDeleteAsync();
        await db.ChatChannels.Where(c => c.AgentId != null && agentIds.Contains(c.AgentId.Value)).ExecuteDeleteAsync();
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
            // Best-effort temp cleanup.
        }
    }

    private sealed record Harness(
        ServiceProvider Provider,
        IServiceScope Scope,
        AgentService Agents,
        AgentControlService Control,
        AgentSessionLaunchQueue LaunchQueue,
        AgentSessionRuntime Runtime,
        ChannelReplyDispatcher Dispatcher,
        ChannelBridgeService Bridge,
        FakeAntiphonMessagingClient Messaging,
        MutableTimeProvider Clock,
        DirectSessionRunnerClient? Runner) : IAsyncDisposable
    {
        public AgentSupervisorService Supervisor()
        {
            var scope = Provider.CreateScope();
            return scope.ServiceProvider.GetRequiredService<AgentSupervisorService>();
        }

        public async ValueTask DisposeAsync()
        {
            if (Runner is not null)
                await Runner.DisposeAsync();
            Scope.Dispose();
            await Provider.DisposeAsync();
        }
    }

    private sealed class FakeHerdrPowershellProbe : IProcessLivenessProbe
    {
        public bool IsAlive(int pid, DateTime startedAt) => true;
        public string? TryGetProcessName(int pid) => "powershell";
        public DateTime? TryGetStartTimeUtc(int pid) => DateTime.UtcNow.AddMinutes(-1);
    }

    /// CARD-0222: an OFFSET over the real clock, not a frozen instant — this is the only
    /// TimeProvider in the harness, so it also feeds every `deadline = UtcNow() + N` poll loop in
    /// SessionMessageQueueService, whose Task.Delay(…, _timeProvider) runs in real time. A frozen
    /// GetUtcNow never reaches the deadline (dumpasync leaf: SettlePostEvidenceAsync → DelayPromise).
    /// Same lesson as AgentSupervisionTests' identical provider.
    private sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private TimeSpan _offset = start - DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _offset;

        public void Advance(TimeSpan by) => _offset += by;
    }

    private sealed class OptionsMonitorStub<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class QueueAdapterFactory(IEnumerable<IAgentProtocolAdapter> adapters)
        : IAgentProtocolAdapterFactory
    {
        private readonly Queue<IAgentProtocolAdapter> _adapters = new(adapters);

        public IAgentProtocolAdapter Create(AgentKind kind) =>
            _adapters.TryDequeue(out var adapter)
                ? adapter
                : throw new InvalidOperationException("No fake adapter was queued for dispatch.");
    }

    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException("CARD-0186 S4 never spawns card work.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class EmptyRunnerClient : ISessionRunnerClient
    {
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(
                sessionId, null, DateTime.UtcNow, "Exited", 0, AgentExitReason.KilledByRequest, 0));

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
            => throw new NotSupportedException();
    
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
}
}